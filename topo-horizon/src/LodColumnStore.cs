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
        // M3: lowered 256 → 64. The 256 cap assumed ~22 MB/region (≈5.6 GB),
        // but Done-pass detail-0 is ~54 MB/region (211 KB/chunk), so 256 resident
        // was ~14 GB and OOM-killed the full-world fillbase during an autosave.
        // 64 ≈ 3.5 GB. Re-raise once doc §13's size-reduction shrinks detail-0
        // back to ~MB/region. Settable: the client clipmap renderer sets this much
        // lower (its active ring needs only a few regions; LRU 64 over-retained ~3.5 GB).
        public int MaxResidentRegions = 64;

        // M4: a co-located / single-player client points its store at the SERVER's
        // store dir (or shares the install's data dir). It must NEVER write there —
        // the server owns those files. ReadOnly drops dirty regions on eviction
        // instead of saving, and makes SaveAll a no-op. Deltas still apply in-memory
        // via Put (resident, marked dirty) so the renderer sees edits; they're just
        // never persisted by the client (the server persists). See
        // doc/planning.lod-distribution-sync.md §4.
        public bool ReadOnly;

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
        // True when `present` changed since the last persist, so FlushDirtyOffLock can
        // skip rewriting the ~19 MB present.idx when nothing was added/removed (pure
        // re-edits of existing chunks don't change presence).
        private bool presentDirty;
        private string baseDir;

        // Async work queue + worker. Shared between region loads (from
        // PushColumns misses) and region puts (from off-thread extract
        // writebacks). Both kinds carry a region key; puts also carry the
        // chunk grid to merge. Worker thread does all disk I/O and lock-
        // protected mutations off the main thread.
        private enum WorkKind : byte { Load, Put, Save }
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
        // M2.9: regions removed from `resident` whose dirty data hasn't been
        // written yet. EvictIfNeeded moves dirty victims here and queues a
        // WorkKind.Save so the 22 MB serialize+write runs on the worker
        // OUTSIDE lockObj. The previous in-lock SaveRegion (and the in-lock
        // GetRegion->LoadRegion in HandlePut) held lockObj across disk I/O,
        // stalling the main tick's TryGetIfResident/Has/ScheduleLoad calls
        // 20-80 ms each — the real cause of the walk-lag (doc/notes.lag-and-
        // close-lod.md issue 1). A held region is NEVER mutated again:
        // GetRegion/HandlePut/HandleLoad re-promote it by CLONING (grids are
        // immutable once stored), so the worker can serialize the held copy
        // off-lock with no data race, and concurrent reads/loads still find
        // the latest data via `evicting` instead of reading a stale file.
        private readonly Dictionary<(int RX, int RZ), Region> evicting = new();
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
                    switch (item.Kind)
                    {
                        case WorkKind.Load: HandleLoad((item.RX, item.RZ)); break;
                        case WorkKind.Put:  HandlePut(item); break;
                        case WorkKind.Save: HandleSave((item.RX, item.RZ)); break;
                    }
                }
            }
        }

        private void HandleLoad((int RX, int RZ) rk)
        {
            // Are we still wanting this region? It may have been brought
            // resident by a put or another scheduled load — or its latest
            // data may be sitting in `evicting` awaiting an off-lock save, in
            // which case re-promote a CLONE rather than reading a stale file.
            lock (lockObj)
            {
                if (resident.ContainsKey(rk))
                {
                    loadingOrPending.Remove(rk);
                    return;
                }
                if (evicting.TryGetValue(rk, out var held))
                {
                    PromoteClone(rk, held);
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
                if (evicting.ContainsKey(rk)) return;   // newer data pending save; discard stale load
                resident[rk] = r;
                r.LruNode = lru.AddFirst(rk);
                EvictIfNeeded();
                Interlocked.Increment(ref loadedCount);
            }
        }

        private void HandlePut(WorkItem item)
        {
            var rk = (item.RX, item.RZ);
            // Fast path: region resident (or its latest data is held in
            // `evicting`) -> apply under lock, no disk.
            lock (lockObj)
            {
                if (resident.TryGetValue(rk, out var region))
                {
                    Touch(rk, region);
                    region.Grids[(item.CX, item.CZ)] = item.Grid;
                    region.Dirty = true;
                    Interlocked.Increment(ref putCount);
                    return;
                }
                if (evicting.TryGetValue(rk, out var held))
                {
                    PromoteClone(rk, held);
                    var clone = resident[rk];
                    clone.Grids[(item.CX, item.CZ)] = item.Grid;
                    clone.Dirty = true;
                    Interlocked.Increment(ref putCount);
                    return;
                }
            }
            // Not resident: deserialize the region file OFF the lock (22 MB,
            // 20-80 ms) so the main tick's lock calls don't stall, then
            // install + apply under the lock. Mirrors HandleLoad. This is the
            // primary walk-lag fix: the old code held lockObj across this read
            // via GetRegion(create:true).
            Region loaded;
            try { loaded = LoadRegion(rk); }
            catch { loaded = null; }
            lock (lockObj)
            {
                if (!resident.TryGetValue(rk, out var region))
                {
                    // A concurrent op may have produced newer in-memory data
                    // while we read the (now-possibly-stale) file off-lock;
                    // prefer the held copy over what we just read from disk.
                    region = evicting.TryGetValue(rk, out var held)
                        ? CloneRegion(held)
                        : (loaded ?? new Region());
                    resident[rk] = region;
                    region.LruNode = lru.AddFirst(rk);
                    EvictIfNeeded();
                }
                else
                {
                    Touch(rk, region);
                }
                region.Grids[(item.CX, item.CZ)] = item.Grid;
                region.Dirty = true;
                // present is already populated synchronously by SchedulePut
                // so Has() reflects the put before the worker drains it.
                Interlocked.Increment(ref putCount);
            }
        }

        // Worker: persist a region evicted-but-not-yet-written. SaveRegion
        // runs OUTSIDE lockObj; the held region is immutable (never re-mutated
        // after eviction), so serializing it off-lock is race-free. On success
        // drop it from `evicting`; on failure leave it for SaveAll to retry.
        private void HandleSave((int RX, int RZ) rk)
        {
            Region r;
            lock (lockObj)
            {
                if (!evicting.TryGetValue(rk, out r)) return;  // promoted or already saved
            }
            try
            {
                SaveRegion(rk, r);
            }
            catch
            {
                return;  // keep it in `evicting`; SaveAll (game save/shutdown) retries
            }
            lock (lockObj)
            {
                if (evicting.TryGetValue(rk, out var cur) && ReferenceEquals(cur, r))
                    evicting.Remove(rk);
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
                if (present.Add((cx, cz))) presentDirty = true;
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
                if (present.Add((cx, cz))) presentDirty = true;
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
                presentDirty = true;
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
            // Region evicted but its data is still held pending an off-lock
            // save: re-promote a clone instead of reading a stale file.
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

        private void Touch((int RX, int RZ) rk, Region r)
        {
            lru.Remove(r.LruNode);
            r.LruNode = lru.AddFirst(rk);
        }

        // Install a fresh resident clone of a region currently held in
        // `evicting` (awaiting its off-lock save). The held copy stays in
        // `evicting` for the pending write and is never mutated; the clone
        // takes all future puts. Caller must hold lockObj.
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
            // so sharing the grid references via a shallow dict copy is safe.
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
                if (resident.Remove(rk, out var r) && r.Dirty && !ReadOnly)
                {
                    // Defer the 22 MB serialize+write to the worker thread
                    // instead of doing it here under lockObj. Hold the region
                    // in `evicting` so its data stays findable until written;
                    // it is never mutated again (re-promotion clones).
                    evicting[rk] = r;
                    workQueue.Enqueue(new WorkItem(WorkKind.Save, rk.RX, rk.RZ, 0, 0, null));
                    queuedSave = true;
                }
            }
            if (queuedSave) workerSignal.Set();
        }

        private Region LoadRegion((int RX, int RZ) rk)
        {
            string path = RegionPath(rk.RX, rk.RZ);
            if (!File.Exists(path)) return null;
            var data = LodRegionIo.Load<LodRegionData>(path);
            var r = new Region();
            if (data?.Grids != null)
                foreach (var m in data.Grids) r.Grids[(m.ChunkX, m.ChunkZ)] = m.ToGrid();
            return r;
        }

        private void SaveRegion((int RX, int RZ) rk, Region r)
        {
            var data = new LodRegionData();
            foreach (var kv in r.Grids)
                data.Grids.Add(LodColumnGridMsg.From(kv.Key.X, kv.Key.Z, kv.Value));
            LodRegionIo.Save(RegionPath(rk.RX, rk.RZ), data);
            r.Dirty = false;
        }

        /// <summary>
        /// Off-cache, lock-free read of one region file straight to a dict — the
        /// parallel build fold (<see cref="LodPyramidBuilder"/>) reads each child
        /// region exactly once without contending on the resident-set lock or
        /// going through the worker. Empty dict if the file is absent.
        /// </summary>
        public Dictionary<(int X, int Z), LodColumnGrid> LoadRegionFile(int rx, int rz)
        {
            var d = new Dictionary<(int X, int Z), LodColumnGrid>();
            string path = RegionPath(rx, rz);
            if (!File.Exists(path)) return d;
            var data = LodRegionIo.Load<LodRegionData>(path);
            if (data?.Grids != null)
                foreach (var m in data.Grids) d[(m.ChunkX, m.ChunkZ)] = m.ToGrid();
            return d;
        }

        /// <summary>
        /// One-time migration: rewrite every detail-0 region file through the
        /// current (Deflate-compressed) codec. <see cref="LodRegionIo.Load"/>
        /// auto-detects, so pre-compression files upgrade in place; already-
        /// compressed files are harmlessly re-written. Run with the store idle
        /// (no concurrent fill/fold). Parallel across files. Returns the count.
        /// </summary>
        public int RecompressAll(Action<int, int> onProgress = null)
        {
            string[] files;
            try { files = Directory.GetFiles(baseDir, "r.*.lodcol"); }
            catch { return 0; }
            int done = 0;
            int maxDoP = Math.Max(1, Environment.ProcessorCount - 1);
            System.Threading.Tasks.Parallel.ForEach(files,
                new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = maxDoP },
                f =>
                {
                    try
                    {
                        var data = LodRegionIo.Load<LodRegionData>(f);
                        LodRegionIo.Save(f, data);
                    }
                    catch { /* skip an unreadable region; leave it as-is */ }
                    onProgress?.Invoke(Interlocked.Increment(ref done), files.Length);
                });
            return files.Length;
        }

        /// <summary>Persist all dirty resident regions + the presence index.</summary>
        public void SaveAll()
        {
            if (ReadOnly) return;   // M4: co-located/single-player client never writes
            lock (lockObj)
            {
                foreach (var kv in resident)
                    if (kv.Value.Dirty) SaveRegion(kv.Key, kv.Value);
                // M2.9: regions evicted but not yet written by the worker.
                // Persist them here too so a game save / shutdown never drops
                // their data. SaveRegion is in-lock here, but SaveAll is a
                // save/shutdown path, not the per-tick hot path.
                foreach (var kv in evicting) SaveRegion(kv.Key, kv.Value);
                evicting.Clear();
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

        private void SavePresence() => WritePresence(present);

        // Write a presence set to present.idx (atomic tmp+rename). Pass `present`
        // (in-lock callers) or a snapshot (off-lock FlushDirtyOffLock).
        private void WritePresence(ICollection<(int X, int Z)> keys)
        {
            string path = PresencePath();
            string tmp = path + ".tmp";
            using (var bw = new BinaryWriter(File.Create(tmp)))
            {
                bw.Write(keys.Count);
                foreach (var k in keys) { bw.Write(k.X); bw.Write(k.Z); }
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        /// <summary>
        /// Persist dirty resident regions (and present.idx if changed) WITHOUT holding
        /// the lock across disk I/O: snapshot the dirty regions under the lock (a clone
        /// — grids are immutable, so this is a valid point-in-time copy) + mark them
        /// clean, then write the clones outside the lock. Lets the autosave flush run on
        /// a background thread without stalling the main tick OR the refold/delta pipeline.
        /// A concurrent Put just re-dirties the region for the next flush; a write failure
        /// re-marks it dirty. Evicting regions are left to the worker (already off-lock).
        /// No-op when ReadOnly. See doc/BACKLOG.md #1.
        /// </summary>
        public void FlushDirtyOffLock()
        {
            if (ReadOnly || baseDir == null) return;
            var pending = new List<((int RX, int RZ) Rk, Region Clone)>();
            (int X, int Z)[] presenceSnap = null;
            lock (lockObj)
            {
                foreach (var kv in resident)
                    if (kv.Value.Dirty)
                    {
                        pending.Add((kv.Key, CloneRegion(kv.Value)));
                        kv.Value.Dirty = false;
                    }
                if (presentDirty)
                {
                    presenceSnap = new (int, int)[present.Count];
                    present.CopyTo(presenceSnap);
                    presentDirty = false;
                }
            }
            foreach (var (rk, clone) in pending)
            {
                try { SaveRegion(rk, clone); }
                catch { lock (lockObj) { if (resident.TryGetValue(rk, out var r)) r.Dirty = true; } }
            }
            if (presenceSnap != null)
            {
                try { WritePresence(presenceSnap); }
                catch { lock (lockObj) presentDirty = true; }
            }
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
