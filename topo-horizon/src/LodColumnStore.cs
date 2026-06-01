using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using ProtoBuf;

namespace TopoHorizon
{
    /// <summary>
    /// M2.5a server store for detail-0 voxel column grids — the source of
    /// truth. Unlike M1's all-in-memory summary store, detail-0 columns are
    /// GB-scale across a full LOD ring, so this **pages by region**: chunks are
    /// grouped into 16×16-chunk regions, only an LRU set of regions is resident
    /// in RAM, and regions load/save from per-region files on demand. Coarse
    /// levels are never stored here (derived on send — see architecture §2).
    ///
    /// **Thread-safety:** all public methods take an internal lock, so they're
    /// safe to call from either the main tick thread or a background worker.
    /// Region disk I/O can happen inside the lock; callers that need to stay
    /// off the hot path should use <see cref="TryGetIfResident"/> +
    /// <see cref="ScheduleLoad"/> instead of the blocking <see cref="TryGet"/>.
    /// </summary>
    public class LodColumnStore
    {
        private const int RegionShift = 4;            // 16 chunks per region edge
        // Bumped 64 → 256 for M2.5b loose-end fix. The LOD ring spans ~547
        // regions for the 130k+ chunks in the test world; PushColumns drains
        // outward sweeping new regions every tick. 256 keeps the active
        // working set (player's near-front of the LOD ring) comfortably
        // resident; 22 MB/region × 256 ≈ 5.6 GB RAM ceiling.
        private const int MaxResidentRegions = 256;

        private sealed class Region
        {
            public readonly Dictionary<(int X, int Z), LodColumnGrid> Grids = new();
            public bool Dirty;
            public LinkedListNode<(int RX, int RZ)> LruNode;
        }

        private readonly object lockObj = new();
        private readonly Dictionary<(int RX, int RZ), Region> resident = new();
        private readonly LinkedList<(int RX, int RZ)> lru = new();  // front = most recent
        // In-memory presence index of every stored chunk key, independent of
        // what's resident — so Has() is O(1) without paging a region from disk.
        // The ring rescan calls Has() ~260k times/scan, which would thrash the
        // disk otherwise. Persisted to present.idx; drift self-heals (a missing
        // key just gets re-peeked).
        private readonly HashSet<(int X, int Z)> present = new();
        private string baseDir;

        // Async load queue + worker. PushColumns calls ScheduleLoad on miss
        // (returns immediately, region loads in the background). When the
        // load completes, the region is inserted under lock from the worker
        // thread, so a subsequent main-thread TryGetIfResident hits.
        private readonly ConcurrentQueue<(int RX, int RZ)> loadQueue = new();
        private readonly HashSet<(int RX, int RZ)> loadingOrPending = new();
        private Thread loaderThread;
        private volatile bool loaderStop;
        private readonly ManualResetEventSlim loaderSignal = new(false);
        private long loadedCount, scheduledCount;

        public void Init(string dir)
        {
            baseDir = dir;
            Directory.CreateDirectory(baseDir);
            LoadPresence();
            StartLoader();
        }

        private void StartLoader()
        {
            loaderStop = false;
            loaderThread = new Thread(LoaderLoop) { IsBackground = true, Name = "TopoHorizon-RegionLoader" };
            loaderThread.Start();
        }

        public void Shutdown()
        {
            loaderStop = true;
            loaderSignal.Set();
            loaderThread?.Join(1000);
        }

        private void LoaderLoop()
        {
            while (!loaderStop)
            {
                loaderSignal.Wait();
                loaderSignal.Reset();
                while (loadQueue.TryDequeue(out var rk))
                {
                    if (loaderStop) return;
                    // Are we still wanting this region? It may have been
                    // resident by the time we got here (a Put on the main
                    // thread or another scheduled load).
                    lock (lockObj)
                    {
                        if (resident.ContainsKey(rk))
                        {
                            loadingOrPending.Remove(rk);
                            continue;
                        }
                    }
                    Region r;
                    try { r = LoadRegion(rk); }
                    catch { r = null; }
                    lock (lockObj)
                    {
                        loadingOrPending.Remove(rk);
                        if (r == null)
                        {
                            // No file. Nothing to install.
                            continue;
                        }
                        if (resident.ContainsKey(rk)) continue;  // raced; discard
                        resident[rk] = r;
                        r.LruNode = lru.AddFirst(rk);
                        EvictIfNeeded();
                        Interlocked.Increment(ref loadedCount);
                    }
                }
            }
        }

        private static (int RX, int RZ) RegionOf(int cx, int cz)
            => (cx >> RegionShift, cz >> RegionShift);

        private string RegionPath(int rx, int rz)
            => Path.Combine(baseDir, $"r.{rx}.{rz}.lodcol");

        /// <summary>
        /// Blocking lookup: if the chunk's region is not resident, loads it
        /// from disk synchronously. Safe but can take 20-80 ms per call due
        /// to the 22 MB region file size — use <see cref="TryGetIfResident"/>
        /// + <see cref="ScheduleLoad"/> from the main tick path.
        /// </summary>
        public bool TryGet(int cx, int cz, out LodColumnGrid grid)
        {
            lock (lockObj)
            {
                var rk = RegionOf(cx, cz);
                var region = GetRegion(rk, create: false);
                if (region != null && region.Grids.TryGetValue((cx, cz), out grid)) return true;
                grid = null;
                return false;
            }
        }

        /// <summary>
        /// Non-blocking lookup: returns true only if the chunk's region is
        /// already resident in memory. Never touches disk.
        /// </summary>
        public bool TryGetIfResident(int cx, int cz, out LodColumnGrid grid)
        {
            lock (lockObj)
            {
                var rk = RegionOf(cx, cz);
                if (resident.TryGetValue(rk, out var region))
                {
                    Touch(rk, region);
                    if (region.Grids.TryGetValue((cx, cz), out grid)) return true;
                }
                grid = null;
                return false;
            }
        }

        /// <summary>
        /// Schedule a background load for the region containing this chunk.
        /// No-op if already resident or already queued. The loader worker
        /// runs disk I/O off the main thread; the region is installed into
        /// the resident set when the load completes.
        /// </summary>
        public void ScheduleLoad(int cx, int cz)
        {
            var rk = RegionOf(cx, cz);
            bool kick;
            lock (lockObj)
            {
                if (resident.ContainsKey(rk)) return;
                if (!loadingOrPending.Add(rk)) return;
                loadQueue.Enqueue(rk);
                Interlocked.Increment(ref scheduledCount);
                kick = true;
            }
            if (kick) loaderSignal.Set();
        }

        /// <summary>O(1) presence check (in-memory index, no disk paging).</summary>
        public bool Has(int cx, int cz)
        {
            lock (lockObj) return present.Contains((cx, cz));
        }

        public void Put(int cx, int cz, LodColumnGrid grid)
        {
            lock (lockObj)
            {
                var rk = RegionOf(cx, cz);
                var region = GetRegion(rk, create: true);
                region.Grids[(cx, cz)] = grid;
                region.Dirty = true;
                present.Add((cx, cz));
            }
        }

        private Region GetRegion((int RX, int RZ) rk, bool create)
        {
            if (resident.TryGetValue(rk, out var r)) { Touch(rk, r); return r; }

            r = LoadRegion(rk);
            if (r == null)
            {
                if (!create) return null;
                r = new Region();
            }
            resident[rk] = r;
            r.LruNode = lru.AddFirst(rk);
            EvictIfNeeded();
            return r;
        }

        private void Touch((int RX, int RZ) rk, Region r)
        {
            lru.Remove(r.LruNode);
            r.LruNode = lru.AddFirst(rk);
        }

        private void EvictIfNeeded()
        {
            while (resident.Count > MaxResidentRegions)
            {
                var rk = lru.Last.Value;
                lru.RemoveLast();
                if (resident.Remove(rk, out var r) && r.Dirty) SaveRegion(rk, r);
            }
        }

        private Region LoadRegion((int RX, int RZ) rk)
        {
            string path = RegionPath(rk.RX, rk.RZ);
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            var data = Serializer.Deserialize<LodRegionData>(fs);
            var r = new Region();
            foreach (var m in data.Grids) r.Grids[(m.ChunkX, m.ChunkZ)] = m.ToGrid();
            return r;
        }

        private void SaveRegion((int RX, int RZ) rk, Region r)
        {
            var data = new LodRegionData();
            foreach (var kv in r.Grids)
                data.Grids.Add(LodColumnGridMsg.From(kv.Key.X, kv.Key.Z, kv.Value));

            string path = RegionPath(rk.RX, rk.RZ);
            string tmp = path + ".tmp";
            using (var fs = File.Create(tmp)) Serializer.Serialize(fs, data);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
            r.Dirty = false;
        }

        /// <summary>Persist all dirty resident regions + the presence index.</summary>
        public void SaveAll()
        {
            lock (lockObj)
            {
                foreach (var kv in resident)
                    if (kv.Value.Dirty) SaveRegion(kv.Key, kv.Value);
                SavePresence();
            }
        }

        private string PresencePath() => Path.Combine(baseDir, "present.idx");

        private void LoadPresence()
        {
            present.Clear();
            string path = PresencePath();
            if (!File.Exists(path)) return;
            using var br = new BinaryReader(File.OpenRead(path));
            int n = br.ReadInt32();
            for (int i = 0; i < n; i++)
                present.Add((br.ReadInt32(), br.ReadInt32()));
        }

        private void SavePresence()
        {
            string path = PresencePath();
            string tmp = path + ".tmp";
            using (var bw = new BinaryWriter(File.Create(tmp)))
            {
                bw.Write(present.Count);
                foreach (var k in present) { bw.Write(k.X); bw.Write(k.Z); }
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        /// <summary>Total stored chunks (across all regions, resident or not).</summary>
        public int PresentCount { get { lock (lockObj) return present.Count; } }

        /// <summary>Count of chunk grids currently resident (not the on-disk total).</summary>
        public int ResidentChunkCount
        {
            get
            {
                lock (lockObj)
                {
                    int n = 0;
                    foreach (var kv in resident) n += kv.Value.Grids.Count;
                    return n;
                }
            }
        }

        public int ResidentRegionCount { get { lock (lockObj) return resident.Count; } }
        public int PendingLoadCount { get { lock (lockObj) return loadingOrPending.Count; } }
        public long LoadedCount => Interlocked.Read(ref loadedCount);
        public long ScheduledCount => Interlocked.Read(ref scheduledCount);
    }
}
