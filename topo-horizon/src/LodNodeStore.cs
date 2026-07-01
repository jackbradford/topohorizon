using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using ProtoBuf;

namespace TopoHorizon
{
    /// <summary>
    /// M3/P2 disk-backed store for clipmap aggregation NODES — levels ≥ 1 of
    /// the voxel LOD pyramid (level 0 stays in <see cref="LodColumnStore"/>;
    /// <see cref="LodNodePyramid"/> routes between the two). A level-ℓ node is a
    /// <see cref="LodColumnGrid"/> with a fixed columns-per-edge (C=32 baseline,
    /// so node level == grid DetailLevel == BlockStep exponent) covering
    /// 2^ℓ × 2^ℓ chunks. See doc/planning.clipmap-horizon.md §8.2.
    ///
    /// **Storage layout.** Per-LEVEL region files — node levels live in
    /// different coordinate spaces, so unlike <see cref="LodCoarseStore"/>
    /// (which packs all per-chunk details of one footprint into one file) each
    /// level gets its own region grid. File path:
    /// <c>r.&lt;rx&gt;.&lt;rz&gt;.L&lt;level&gt;.lodnode</c>, holding a protobuf
    /// <see cref="LodRegionData"/> of the 16×16 nodes in that region at that
    /// level (LodColumnGridMsg.ChunkX/ChunkZ carry the node coordinate).
    ///
    /// **Presence.** Region-granularity (not per-node): a HashSet of
    /// (rx, rz, level) built from the directory listing at <see cref="Init"/>
    /// and extended on <see cref="Put"/>. ~12 k region keys for portland2 vs
    /// ~3 M nodes — far cheaper than a per-node index. <see cref="Has"/> is
    /// therefore conservative: a present region that doesn't contain a given
    /// node (an all-air node we never stored) reports present, and the load
    /// confirms it absent. Callers treat "region resident but node missing" as
    /// all-air.
    ///
    /// **Async + thread-safety.** Direct port of <see cref="LodCoarseStore"/>'s
    /// worker: <see cref="TryGetIfResident"/>+<see cref="ScheduleLoad"/> never
    /// block; a background thread drains load/save queues off-lock; dirty
    /// evictions are held in <c>evicting</c> until written (clone-on-re-promote
    /// keeps held copies immutable). Blocking <see cref="TryGet"/> is for
    /// one-shot/off-main-thread callers (the P3 build sweep + fold).
    /// </summary>
    public sealed class LodNodeStore
    {
        private const int RegionShift = 4;            // 16 nodes per region edge
        // M3: 64 (not 256) — node regions are large at C=32 too; keeps the
        // buildpyramid fold's resident memory bounded (see LodColumnStore note).
        // Settable: the client clipmap renderer sets it lower to cap memory.
        public int MaxResidentRegions = 64;

        // M4: see LodColumnStore.ReadOnly — a co-located/single-player client reads
        // the server's node store and must never write to it.
        public bool ReadOnly;

        private sealed class Region
        {
            public readonly Dictionary<(int NX, int NZ), LodColumnGrid> Nodes = new();
            public bool Dirty;
            public LinkedListNode<(int RX, int RZ, int Level)> LruNode;
        }

        private readonly object lockObj = new();
        private readonly Dictionary<(int RX, int RZ, int Level), Region> resident = new();
        private readonly LinkedList<(int RX, int RZ, int Level)> lru = new();
        private readonly HashSet<(int RX, int RZ, int Level)> presentRegions = new();
        private string baseDir;
        private bool initialized;

        private readonly ConcurrentQueue<(int RX, int RZ, int Level)> loadQueue = new();
        private readonly HashSet<(int RX, int RZ, int Level)> loadingOrPending = new();
        private readonly ConcurrentQueue<(int RX, int RZ, int Level)> saveQueue = new();
        private readonly Dictionary<(int RX, int RZ, int Level), Region> evicting = new();
        private Thread workerThread;
        private volatile bool workerStop;
        private readonly ManualResetEventSlim workerSignal = new(false);
        private long pendingLoads, completedLoads;

        private static readonly Regex FileRe =
            new(@"^r\.(-?\d+)\.(-?\d+)\.L(\d+)\.lodnode$", RegexOptions.Compiled);

        public void Init(string dir)
        {
            lock (lockObj)
            {
                baseDir = dir;
                Directory.CreateDirectory(baseDir);
                ScanPresence();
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
                Name = "TopoHorizon-NodeLoader"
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
                    catch { /* install empty region below */ }
                    lock (lockObj)
                    {
                        loadingOrPending.Remove(rk);
                        if (resident.ContainsKey(rk)) { Interlocked.Increment(ref completedLoads); continue; }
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

        public int ResidentRegionCount { get { lock (lockObj) return resident.Count; } }
        public int PresentRegionCount { get { lock (lockObj) return presentRegions.Count; } }
        public int PendingLoadCount { get { lock (lockObj) return loadingOrPending.Count; } }
        public long CompletedLoadCount => Interlocked.Read(ref completedLoads);
        public long ScheduledLoadCount => Interlocked.Read(ref pendingLoads);

        /// <summary>True if the node's region exists (resident or on disk).
        /// Conservative — see class remarks on region-granularity presence.</summary>
        public bool Has(int nodeX, int nodeZ, int level)
        {
            lock (lockObj) return presentRegions.Contains(RegionOf(nodeX, nodeZ, level));
        }

        /// <summary>Non-blocking lookup — true only if the region is resident.
        /// On a miss pair with <see cref="ScheduleLoad"/> and retry next tick.</summary>
        public bool TryGetIfResident(int nodeX, int nodeZ, int level, out LodColumnGrid grid)
        {
            lock (lockObj)
            {
                grid = null;
                if (!initialized) return false;
                var rk = RegionOf(nodeX, nodeZ, level);
                if (!resident.TryGetValue(rk, out var region)) return false;
                lru.Remove(region.LruNode);
                region.LruNode = lru.AddFirst(rk);
                return region.Nodes.TryGetValue((nodeX, nodeZ), out grid);
            }
        }

        /// <summary>Queue a background load of the node's region. No-op if
        /// resident or already queued.</summary>
        public void ScheduleLoad(int nodeX, int nodeZ, int level)
        {
            var rk = RegionOf(nodeX, nodeZ, level);
            bool kick = false;
            lock (lockObj)
            {
                if (!initialized) return;
                if (resident.ContainsKey(rk)) return;
                if (!presentRegions.Contains(rk)) return;   // nothing on disk to load
                if (!loadingOrPending.Add(rk)) return;
                loadQueue.Enqueue(rk);
                Interlocked.Increment(ref pendingLoads);
                kick = true;
            }
            if (kick) workerSignal.Set();
        }

        /// <summary>Blocking lookup: loads the region synchronously on a miss.
        /// For one-shot / off-main-thread callers (the build sweep + fold).</summary>
        public bool TryGet(int nodeX, int nodeZ, int level, out LodColumnGrid grid)
        {
            lock (lockObj)
            {
                grid = null;
                if (!initialized) return false;
                var rk = RegionOf(nodeX, nodeZ, level);
                var region = GetRegion(rk, create: false);
                if (region == null) return false;
                return region.Nodes.TryGetValue((nodeX, nodeZ), out grid);
            }
        }

        public void Put(int nodeX, int nodeZ, int level, LodColumnGrid grid)
        {
            lock (lockObj)
            {
                if (!initialized) return;
                var rk = RegionOf(nodeX, nodeZ, level);
                var region = GetRegion(rk, create: true);
                region.Nodes[(nodeX, nodeZ)] = grid;
                region.Dirty = true;
                presentRegions.Add(rk);
            }
        }

        /// <summary>Drop a single node (edit re-fold replaces it via Put after).</summary>
        public void Invalidate(int nodeX, int nodeZ, int level)
        {
            lock (lockObj)
            {
                if (!initialized) return;
                var rk = RegionOf(nodeX, nodeZ, level);
                var region = GetRegion(rk, create: false);
                if (region != null && region.Nodes.Remove((nodeX, nodeZ)))
                    region.Dirty = true;
            }
        }

        public void SaveAll()
        {
            if (ReadOnly) return;   // M4: co-located/single-player client never writes
            lock (lockObj)
            {
                if (!initialized) return;
                foreach (var kv in resident)
                    if (kv.Value.Dirty) SaveRegion(kv.Key, kv.Value);
                foreach (var kv in evicting) SaveRegion(kv.Key, kv.Value);
                evicting.Clear();
            }
        }

        /// <summary>
        /// Persist dirty resident regions WITHOUT holding the lock across disk I/O:
        /// snapshot them under the lock (clone — grids are immutable) + mark clean, then
        /// write the clones outside the lock. Lets the autosave flush run off the main
        /// tick without stalling the refold/delta pipeline. A concurrent Put re-dirties
        /// the region for the next flush; a write failure re-marks it dirty. Evicting
        /// regions are left to the worker (already off-lock). No-op when ReadOnly.
        /// </summary>
        public void FlushDirtyOffLock()
        {
            if (ReadOnly) return;
            var pending = new List<((int RX, int RZ, int Level) Rk, Region Clone)>();
            lock (lockObj)
            {
                if (!initialized) return;
                foreach (var kv in resident)
                    if (kv.Value.Dirty)
                    {
                        pending.Add((kv.Key, CloneRegion(kv.Value)));
                        kv.Value.Dirty = false;
                    }
            }
            foreach (var (rk, clone) in pending)
            {
                try { SaveRegion(rk, clone); }
                catch { lock (lockObj) { if (resident.TryGetValue(rk, out var r)) r.Dirty = true; } }
            }
        }

        private (int RX, int RZ, int Level) RegionOf(int nx, int nz, int level)
            => (nx >> RegionShift, nz >> RegionShift, level);
        private string RegionPath(int rx, int rz, int level)
            => Path.Combine(baseDir, $"r.{rx}.{rz}.L{level}.lodnode");

        private Region GetRegion((int RX, int RZ, int Level) rk, bool create)
        {
            if (resident.TryGetValue(rk, out var r))
            {
                lru.Remove(r.LruNode);
                r.LruNode = lru.AddFirst(rk);
                return r;
            }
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

        private void PromoteClone((int RX, int RZ, int Level) rk, Region held)
        {
            var clone = CloneRegion(held);
            resident[rk] = clone;
            clone.LruNode = lru.AddFirst(rk);
            EvictIfNeeded();
        }

        private static Region CloneRegion(Region src)
        {
            var r = new Region();
            foreach (var kv in src.Nodes) r.Nodes[kv.Key] = kv.Value;  // grids are immutable once stored
            r.Dirty = false;
            return r;
        }

        private void EvictIfNeeded()
        {
            bool queuedSave = false;
            while (resident.Count > MaxResidentRegions)
            {
                var rk = lru.Last.Value;
                lru.RemoveLast();
                if (resident.Remove(rk, out var r) && r.Dirty && !ReadOnly)
                {
                    evicting[rk] = r;
                    saveQueue.Enqueue(rk);
                    queuedSave = true;
                }
            }
            if (queuedSave) workerSignal.Set();
        }

        private void HandleSave((int RX, int RZ, int Level) rk)
        {
            Region r;
            lock (lockObj) { if (!evicting.TryGetValue(rk, out r)) return; }
            try { SaveRegion(rk, r); } catch { return; }
            lock (lockObj)
            {
                if (evicting.TryGetValue(rk, out var cur) && ReferenceEquals(cur, r))
                    evicting.Remove(rk);
            }
        }

        private Region LoadRegion((int RX, int RZ, int Level) rk)
        {
            string path = RegionPath(rk.RX, rk.RZ, rk.Level);
            if (!File.Exists(path)) return null;
            var data = LodRegionIo.Load<LodRegionData>(path);
            var r = new Region();
            if (data?.Grids != null)
                foreach (var m in data.Grids)
                    r.Nodes[(m.ChunkX, m.ChunkZ)] = m.ToGrid();
            return r;
        }

        private void SaveRegion((int RX, int RZ, int Level) rk, Region r)
        {
            var data = new LodRegionData();
            foreach (var kv in r.Nodes)
                data.Grids.Add(LodColumnGridMsg.From(kv.Key.NX, kv.Key.NZ, kv.Value));
            LodRegionIo.Save(RegionPath(rk.RX, rk.RZ, rk.Level), data);
            r.Dirty = false;
        }

        /// <summary>Off-cache, lock-free read of one node region file (build path:
        /// the parallel fold reads each child region exactly once without lock
        /// contention). Empty dict if the file is absent.</summary>
        public Dictionary<(int X, int Z), LodColumnGrid> LoadRegionFile(int rx, int rz, int level)
        {
            var d = new Dictionary<(int X, int Z), LodColumnGrid>();
            string path = RegionPath(rx, rz, level);
            if (!File.Exists(path)) return d;
            var data = LodRegionIo.Load<LodRegionData>(path);
            if (data?.Grids != null)
                foreach (var m in data.Grids) d[(m.ChunkX, m.ChunkZ)] = m.ToGrid();
            return d;
        }

        /// <summary>Write one node region file directly (build path: each parent
        /// region is produced by exactly one fold thread, so this bypasses the
        /// resident-set/worker entirely — no eviction, no races). Marks the
        /// region present so later <see cref="Has"/>/<see cref="ScheduleLoad"/>
        /// (the client renderer) find it.</summary>
        public void SaveRegionFile(int rx, int rz, int level,
                                   IReadOnlyDictionary<(int X, int Z), LodColumnGrid> nodes)
        {
            var data = new LodRegionData();
            foreach (var kv in nodes)
                data.Grids.Add(LodColumnGridMsg.From(kv.Key.X, kv.Key.Z, kv.Value));
            LodRegionIo.Save(RegionPath(rx, rz, level), data);
            lock (lockObj) presentRegions.Add((rx, rz, level));
        }

        // Region presence from the directory listing — no separate index file.
        private void ScanPresence()
        {
            presentRegions.Clear();
            string[] files;
            try { files = Directory.GetFiles(baseDir, "r.*.lodnode"); }
            catch { return; }
            foreach (var f in files)
            {
                var m = FileRe.Match(Path.GetFileName(f));
                if (!m.Success) continue;
                presentRegions.Add((
                    int.Parse(m.Groups[1].Value),
                    int.Parse(m.Groups[2].Value),
                    int.Parse(m.Groups[3].Value)));
            }
        }
    }
}
