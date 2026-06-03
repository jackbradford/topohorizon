using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using ProtoBuf;

namespace TopoHorizon
{
    /// <summary>
    /// M2.7 disk-backed coarse-detail cache: persists downsampled column
    /// grids (detail levels 1..MaxDetail) per region so they survive
    /// restarts. Replaces <see cref="MemoryCoarseCache"/> when the user
    /// has paid the pre-gen cost — eliminates the post-restart recompute
    /// described in planning §2 (Pillar 2: lazy coarse cache).
    ///
    /// **Storage layout.** One region file per <see cref="RegionShift"/>
    /// chunks per axis (16 × 16 = 256 chunks). File path:
    /// <c>r.&lt;rx&gt;.&lt;rz&gt;.coarse.lodcol</c>. Each region file is a
    /// protobuf-serialized <see cref="LodRegionData"/> whose
    /// <c>LodColumnGridMsg.Detail</c> field carries the detail level —
    /// so a single file holds every cached coarse grid for the region's
    /// chunks (up to 256 chunks × MaxDetail levels = 1024 entries).
    ///
    /// **Presence index.** A separate <c>present.coarse.idx</c> records
    /// every (cx, cz, detail) tuple currently on disk, so
    /// <see cref="TryGet"/> can short-circuit on a miss without paging
    /// the region file. Mirrors the same pattern as
    /// <see cref="LodColumnStore"/>.
    ///
    /// **Thread-safety.** All public methods take an internal lock so the
    /// off-thread extract worker (which downsamples + Puts after each
    /// peek) and the main-thread PushColumns reader can share the cache.
    ///
    /// **Async load (M2.8).** PushColumns hot-paths through
    /// <see cref="TryGetIfResident"/> + <see cref="ScheduleLoad"/>: never
    /// blocks on disk. A background worker drains the load queue, runs
    /// the protobuf deserialize off-thread, then installs the resulting
    /// region under the lock. Replaces the synchronous TryGet path that
    /// was producing 100-300 ms drain spikes during initial sync (visible
    /// in server-main.log as `step: lookup=N ms` per 100-chunk batch).
    /// Blocking <see cref="TryGet"/> kept for one-shot callers like
    /// /topohorizon buildcoarse.
    /// </summary>
    public sealed class LodCoarseStore : ICoarseCache
    {
        private const int RegionShift = 4;  // 16 chunks per region edge
        // M2.8: bumped 64 -> 256 to give the now-async loader more room to
        // keep regions resident across player movement. With async loads,
        // resident misses no longer block the main thread; the cap still
        // matters for working-set retention (so we don't reload the same
        // region 3 ticks in a row).
        private const int MaxResidentRegions = 256;

        private sealed class Region
        {
            public readonly Dictionary<(int CX, int CZ, int Detail), LodColumnGrid> Grids = new();
            public bool Dirty;
            public LinkedListNode<(int RX, int RZ)> LruNode;
        }

        private readonly object lockObj = new();
        private readonly Dictionary<(int RX, int RZ), Region> resident = new();
        private readonly LinkedList<(int RX, int RZ)> lru = new();
        private readonly HashSet<(int X, int Z, int D)> present = new();
        private string baseDir;
        private bool initialized;

        // --- M2.8 async load worker ---
        private readonly ConcurrentQueue<(int RX, int RZ)> loadQueue = new();
        // Must be touched under lockObj: avoids races where two threads queue
        // the same region back-to-back (first sees not resident, queues;
        // second also sees not resident before worker installs, queues again).
        private readonly HashSet<(int RX, int RZ)> loadingOrPending = new();
        // M2.9: off-lock eviction save, mirroring LodColumnStore. EvictIfNeeded
        // moves dirty victims into `evicting` and queues the region key on
        // `saveQueue`; the worker serializes them OUTSIDE lockObj so the main
        // tick's coarse TryGetIfResident/Has/ScheduleLoad calls (the hottest
        // lock in the push loop — consulted first for every detail>0 entry)
        // don't stall on an in-lock SaveRegion. Held regions are immutable
        // (re-promotion clones), so off-lock serialize is race-free; reads and
        // loads find the latest data via `evicting`. Coarse grids are a
        // regenerable cache, so even a missed save just re-downsamples.
        private readonly ConcurrentQueue<(int RX, int RZ)> saveQueue = new();
        private readonly Dictionary<(int RX, int RZ), Region> evicting = new();
        private Thread workerThread;
        private volatile bool workerStop;
        private readonly ManualResetEventSlim workerSignal = new(false);
        private long pendingLoads, completedLoads;

        public void Init(string dir)
        {
            lock (lockObj)
            {
                baseDir = dir;
                Directory.CreateDirectory(baseDir);
                LoadPresence();
                initialized = true;
            }
            StartLoader();
        }

        public void Shutdown()
        {
            workerStop = true;
            workerSignal.Set();
            try { workerThread?.Join(2000); } catch { }
        }

        private void StartLoader()
        {
            workerStop = false;
            workerThread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "TopoHorizon-CoarseLoader"
            };
            workerThread.Start();
        }

        private void WorkerLoop()
        {
            while (!workerStop)
            {
                workerSignal.Wait();
                if (workerStop) return;
                workerSignal.Reset();

                while (loadQueue.TryDequeue(out var rk))
                {
                    if (workerStop) return;
                    Region loaded = null;
                    try { loaded = LoadRegion(rk); }
                    catch { /* swallow; install empty region below */ }
                    lock (lockObj)
                    {
                        loadingOrPending.Remove(rk);
                        // Someone else may have created/loaded the region under
                        // the lock while we were reading from disk. Prefer the
                        // existing resident copy (their LRU position is right).
                        if (resident.ContainsKey(rk))
                        {
                            Interlocked.Increment(ref completedLoads);
                            continue;
                        }
                        // Latest data may be held pending an off-lock save:
                        // re-promote a clone rather than installing the
                        // (possibly stale) file we just read.
                        if (evicting.TryGetValue(rk, out var held))
                        {
                            PromoteClone(rk, held);
                            Interlocked.Increment(ref completedLoads);
                            continue;
                        }
                        loaded ??= new Region();
                        resident[rk] = loaded;
                        loaded.LruNode = lru.AddFirst(rk);
                        EvictIfNeeded();
                    }
                    Interlocked.Increment(ref completedLoads);
                }
                while (saveQueue.TryDequeue(out var rk))
                {
                    if (workerStop) return;
                    HandleSave(rk);
                }
            }
        }

        public int Count
        {
            get { lock (lockObj) return present.Count; }
        }

        public int ResidentRegionCount
        {
            get { lock (lockObj) return resident.Count; }
        }

        public int PendingLoadCount
        {
            get { lock (lockObj) return loadingOrPending.Count; }
        }

        public long CompletedLoadCount => Interlocked.Read(ref completedLoads);
        public long PendingScheduledCount => Interlocked.Read(ref pendingLoads);

        public bool Has(int chunkX, int chunkZ, int detail)
        {
            lock (lockObj) return present.Contains((chunkX, chunkZ, detail));
        }

        /// <summary>
        /// M2.8 non-blocking lookup: returns true only if the chunk's region
        /// is already resident in memory. Never touches disk. PushColumns
        /// uses this on the hot path; on a miss it pairs with
        /// <see cref="ScheduleLoad"/> to queue an async load and retries
        /// the chunk on a future tick.
        /// </summary>
        public bool TryGetIfResident(int chunkX, int chunkZ, int detail, out LodColumnGrid grid)
        {
            lock (lockObj)
            {
                if (!initialized || !present.Contains((chunkX, chunkZ, detail)))
                {
                    grid = null;
                    return false;
                }
                var rk = RegionOf(chunkX, chunkZ);
                if (!resident.TryGetValue(rk, out var region))
                {
                    grid = null;
                    return false;
                }
                // Touch LRU so steady-state hits stay resident.
                lru.Remove(region.LruNode);
                region.LruNode = lru.AddFirst(rk);
                return region.Grids.TryGetValue((chunkX, chunkZ, detail), out grid);
            }
        }

        /// <summary>
        /// M2.8: queue a background load for the region containing the
        /// given chunk. No-op if already resident or already queued. The
        /// worker thread runs disk I/O off the main thread; once the
        /// region is installed, subsequent <see cref="TryGetIfResident"/>
        /// calls succeed.
        /// </summary>
        public void ScheduleLoad(int chunkX, int chunkZ)
        {
            var rk = RegionOf(chunkX, chunkZ);
            bool kick = false;
            lock (lockObj)
            {
                if (resident.ContainsKey(rk)) return;
                if (!loadingOrPending.Add(rk)) return;
                loadQueue.Enqueue(rk);
                Interlocked.Increment(ref pendingLoads);
                kick = true;
            }
            if (kick) workerSignal.Set();
        }

        /// <summary>
        /// Blocking lookup: if the chunk's region is not resident, loads it
        /// from disk synchronously. Use from one-shot callers like
        /// /topohorizon buildcoarse; for the per-tick PushColumns hot path
        /// prefer <see cref="TryGetIfResident"/> + <see cref="ScheduleLoad"/>.
        /// </summary>
        public bool TryGet(int chunkX, int chunkZ, int detail, out LodColumnGrid grid)
        {
            lock (lockObj)
            {
                if (!initialized || !present.Contains((chunkX, chunkZ, detail)))
                {
                    grid = null;
                    return false;
                }
                var rk = RegionOf(chunkX, chunkZ);
                var region = GetRegion(rk, create: false);
                if (region == null)
                {
                    grid = null;
                    return false;
                }
                return region.Grids.TryGetValue((chunkX, chunkZ, detail), out grid);
            }
        }

        public void Put(int chunkX, int chunkZ, int detail, LodColumnGrid grid)
        {
            lock (lockObj)
            {
                if (!initialized) return;
                var rk = RegionOf(chunkX, chunkZ);
                var region = GetRegion(rk, create: true);
                region.Grids[(chunkX, chunkZ, detail)] = grid;
                region.Dirty = true;
                present.Add((chunkX, chunkZ, detail));
            }
        }

        public void Invalidate(int chunkX, int chunkZ)
        {
            lock (lockObj)
            {
                if (!initialized) return;
                var rk = RegionOf(chunkX, chunkZ);
                var region = GetRegion(rk, create: false);
                if (region != null)
                {
                    var toRemove = new List<(int, int, int)>();
                    foreach (var k in region.Grids.Keys)
                        if (k.CX == chunkX && k.CZ == chunkZ) toRemove.Add((k.CX, k.CZ, k.Detail));
                    foreach (var k in toRemove)
                    {
                        region.Grids.Remove((k.Item1, k.Item2, k.Item3));
                        region.Dirty = true;
                    }
                }
                var toRemovePresence = new List<(int, int, int)>();
                foreach (var k in present)
                    if (k.X == chunkX && k.Z == chunkZ) toRemovePresence.Add((k.X, k.Z, k.D));
                foreach (var k in toRemovePresence) present.Remove((k.Item1, k.Item2, k.Item3));
            }
        }

        public void SaveAll()
        {
            lock (lockObj)
            {
                foreach (var kv in resident)
                    if (kv.Value.Dirty) SaveRegion(kv.Key, kv.Value);
                // M2.9: regions evicted but not yet written by the worker.
                foreach (var kv in evicting) SaveRegion(kv.Key, kv.Value);
                evicting.Clear();
                SavePresence();
            }
        }

        private (int RX, int RZ) RegionOf(int cx, int cz) => (cx >> RegionShift, cz >> RegionShift);
        private string RegionPath(int rx, int rz) => Path.Combine(baseDir, $"r.{rx}.{rz}.coarse.lodcol");
        private string PresencePath() => Path.Combine(baseDir, "present.coarse.idx");

        private Region GetRegion((int RX, int RZ) rk, bool create)
        {
            if (resident.TryGetValue(rk, out var r))
            {
                lru.Remove(r.LruNode);
                r.LruNode = lru.AddFirst(rk);
                return r;
            }
            // Region evicted but its data is held pending an off-lock save:
            // re-promote a clone rather than reading a stale file.
            if (evicting.TryGetValue(rk, out var held)) { PromoteClone(rk, held); return resident[rk]; }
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

        // Install a fresh resident clone of a region held in `evicting`
        // (awaiting its off-lock save). The held copy stays in `evicting` for
        // the pending write and is never mutated; the clone takes future puts.
        // Caller must hold lockObj.
        private void PromoteClone((int RX, int RZ) rk, Region held)
        {
            var clone = CloneRegion(held);
            resident[rk] = clone;
            clone.LruNode = lru.AddFirst(rk);
            EvictIfNeeded();
        }

        private static Region CloneRegion(Region src)
        {
            var r = new Region();
            // Grids are never mutated in place (puts replace the dict entry),
            // so sharing grid references via a shallow dict copy is safe.
            foreach (var kv in src.Grids) r.Grids[kv.Key] = kv.Value;
            r.Dirty = false;  // matches what the pending save will write to disk
            return r;
        }

        private void EvictIfNeeded()
        {
            bool queuedSave = false;
            while (resident.Count > MaxResidentRegions)
            {
                var rk = lru.Last.Value;
                lru.RemoveLast();
                if (resident.Remove(rk, out var r) && r.Dirty)
                {
                    // Defer the serialize+write to the worker (off-lock).
                    // Hold the region in `evicting` so its data stays findable
                    // until written; it is never mutated again (clone-on-
                    // re-promote).
                    evicting[rk] = r;
                    saveQueue.Enqueue(rk);
                    queuedSave = true;
                }
            }
            if (queuedSave) workerSignal.Set();
        }

        // Worker: persist a region evicted-but-not-yet-written, OUTSIDE
        // lockObj. The held region is immutable, so off-lock serialize is
        // race-free. On success drop it from `evicting`; on failure leave it
        // for SaveAll to retry (coarse data also self-heals via re-downsample).
        private void HandleSave((int RX, int RZ) rk)
        {
            Region r;
            lock (lockObj)
            {
                if (!evicting.TryGetValue(rk, out r)) return;  // promoted or already saved
            }
            try { SaveRegion(rk, r); }
            catch { return; }
            lock (lockObj)
            {
                if (evicting.TryGetValue(rk, out var cur) && ReferenceEquals(cur, r))
                    evicting.Remove(rk);
            }
        }

        private Region LoadRegion((int RX, int RZ) rk)
        {
            string path = RegionPath(rk.RX, rk.RZ);
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            var data = Serializer.Deserialize<LodRegionData>(fs);
            var r = new Region();
            foreach (var m in data.Grids)
                r.Grids[(m.ChunkX, m.ChunkZ, m.Detail)] = m.ToGrid();
            return r;
        }

        private void SaveRegion((int RX, int RZ) rk, Region r)
        {
            var data = new LodRegionData();
            foreach (var kv in r.Grids)
                data.Grids.Add(LodColumnGridMsg.From(kv.Key.CX, kv.Key.CZ, kv.Value));
            string path = RegionPath(rk.RX, rk.RZ);
            string tmp = path + ".tmp";
            using (var fs = File.Create(tmp)) Serializer.Serialize(fs, data);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
            r.Dirty = false;
        }

        private void LoadPresence()
        {
            present.Clear();
            string path = PresencePath();
            if (!File.Exists(path)) return;
            using var br = new BinaryReader(File.OpenRead(path));
            int n = br.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                int x = br.ReadInt32();
                int z = br.ReadInt32();
                int d = br.ReadInt32();
                present.Add((x, z, d));
            }
        }

        private void SavePresence()
        {
            string path = PresencePath();
            string tmp = path + ".tmp";
            using (var bw = new BinaryWriter(File.Create(tmp)))
            {
                bw.Write(present.Count);
                foreach (var k in present)
                {
                    bw.Write(k.X);
                    bw.Write(k.Z);
                    bw.Write(k.D);
                }
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
    }
}
