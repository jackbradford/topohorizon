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

        // Async work queue + worker. Shared between region loads (from
        // PushColumns misses) and region puts (from off-thread extract
        // writebacks). Both kinds carry a region key; puts also carry the
        // chunk grid to merge. Worker thread does all disk I/O and lock-
        // protected mutations off the main thread.
        private enum WorkKind : byte { Load, Put }
        private readonly struct WorkItem
        {
            public readonly WorkKind Kind;
            public readonly int RX, RZ;
            public readonly int CX, CZ;          // Put only
            public readonly LodColumnGrid Grid;  // Put only
            public WorkItem(WorkKind kind, int rx, int rz, int cx, int cz, LodColumnGrid grid)
            { Kind = kind; RX = rx; RZ = rz; CX = cx; CZ = cz; Grid = grid; }
        }
        private readonly ConcurrentQueue<WorkItem> workQueue = new();
        private readonly HashSet<(int RX, int RZ)> loadingOrPending = new();
        private Thread workerThread;
        private volatile bool workerStop;
        private readonly ManualResetEventSlim workerSignal = new(false);
        private long loadedCount, scheduledCount, putCount, scheduledPutCount;

        public void Init(string dir)
        {
            baseDir = dir;
            Directory.CreateDirectory(baseDir);
            LoadPresence();
            StartLoader();
        }

        private void StartLoader()
        {
            workerStop = false;
            workerThread = new Thread(WorkerLoop) { IsBackground = true, Name = "TopoHorizon-LodWorker" };
            workerThread.Start();
        }

        public void Shutdown()
        {
            workerStop = true;
            workerSignal.Set();
            workerThread?.Join(1000);
        }

        private void WorkerLoop()
        {
            while (!workerStop)
            {
                workerSignal.Wait();
                workerSignal.Reset();
                while (workQueue.TryDequeue(out var item))
                {
                    if (workerStop) return;
                    if (item.Kind == WorkKind.Load) HandleLoad((item.RX, item.RZ));
                    else HandlePut(item);
                }
            }
        }

        private void HandleLoad((int RX, int RZ) rk)
        {
            // Are we still wanting this region? It may have been brought
            // resident by a put or another scheduled load.
            lock (lockObj)
            {
                if (resident.ContainsKey(rk))
                {
                    loadingOrPending.Remove(rk);
                    return;
                }
            }
            Region r;
            try { r = LoadRegion(rk); }
            catch { r = null; }
            lock (lockObj)
            {
                loadingOrPending.Remove(rk);
                if (r == null) return;  // no file; nothing to install
                if (resident.ContainsKey(rk)) return;  // raced; discard
                resident[rk] = r;
                r.LruNode = lru.AddFirst(rk);
                EvictIfNeeded();
                Interlocked.Increment(ref loadedCount);
            }
        }

        private void HandlePut(WorkItem item)
        {
            var rk = (item.RX, item.RZ);
            // Ensure the region is resident; load if needed. All under lock
            // to keep the resident + LRU + present sets consistent. Disk I/O
            // happens inside the lock — acceptable because we're on the
            // worker thread, not the main tick.
            lock (lockObj)
            {
                var region = GetRegion(rk, create: true);
                region.Grids[(item.CX, item.CZ)] = item.Grid;
                region.Dirty = true;
                // present is already populated synchronously by SchedulePut
                // so Has() reflects the put before the worker drains it.
                Interlocked.Increment(ref putCount);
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
        /// No-op if already resident or already queued. The worker runs disk
        /// I/O off the main thread; the region is installed into the
        /// resident set when the load completes.
        /// </summary>
        public void ScheduleLoad(int cx, int cz)
        {
            var rk = RegionOf(cx, cz);
            bool kick = false;
            lock (lockObj)
            {
                if (resident.ContainsKey(rk)) return;
                if (!loadingOrPending.Add(rk)) return;
                workQueue.Enqueue(new WorkItem(WorkKind.Load, rk.RX, rk.RZ, 0, 0, null));
                Interlocked.Increment(ref scheduledCount);
                kick = true;
            }
            if (kick) workerSignal.Set();
        }

        /// <summary>
        /// Schedule a background put for (cx, cz) -> grid. Main-thread-safe:
        /// updates <c>present</c> synchronously so Has() reflects the put
        /// immediately (the rescan depends on it), then queues the actual
        /// region merge + dirty marking on the worker thread. Replaces the
        /// synchronous <see cref="Put"/> + <c>EnqueueMainThreadTask</c>
        /// pattern that put 60-200 ms of region load on the main thread per
        /// peek writeback.
        /// </summary>
        public void SchedulePut(int cx, int cz, LodColumnGrid grid)
        {
            lock (lockObj)
            {
                present.Add((cx, cz));
            }
            var rk = RegionOf(cx, cz);
            workQueue.Enqueue(new WorkItem(WorkKind.Put, rk.RX, rk.RZ, cx, cz, grid));
            Interlocked.Increment(ref scheduledPutCount);
            workerSignal.Set();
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

        /// <summary>
        /// Remove a chunk from the store (used by /topohorizon repeek to
        /// invalidate boundary chunks captured under an old peek policy so
        /// the rescan re-enqueues them for fresh peeking). Returns true
        /// if the chunk was present.
        /// </summary>
        public bool Remove(int cx, int cz)
        {
            lock (lockObj)
            {
                if (!present.Remove((cx, cz))) return false;
                var rk = RegionOf(cx, cz);
                var region = GetRegion(rk, create: false);
                if (region != null && region.Grids.Remove((cx, cz)))
                {
                    region.Dirty = true;
                }
                return true;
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
        public int PendingWorkCount => workQueue.Count;
        public long LoadedCount => Interlocked.Read(ref loadedCount);
        public long ScheduledCount => Interlocked.Read(ref scheduledCount);
        public long PutCount => Interlocked.Read(ref putCount);
        public long ScheduledPutCount => Interlocked.Read(ref scheduledPutCount);
    }
}
