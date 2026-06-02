using System.Collections.Generic;
using System.IO;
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
    /// Region I/O happens inside the lock; for now the assumption is that
    /// regions are small enough that the blocking cost is acceptable
    /// (coarse files are ~5 MB worst case vs detail-0's ~22 MB).
    /// </summary>
    public sealed class LodCoarseStore : ICoarseCache
    {
        private const int RegionShift = 4;  // 16 chunks per region edge
        // M2.8: bumped 64 -> 256 to stop region-thrashing during initial sync.
        // After a fresh client join the rescan adds every chunk in the LOD
        // ring to Pending, and PushColumns iterates them in player-distance
        // order, touching dozens of regions per tick. With only 64 resident,
        // each tick spends 100-500 ms inside synchronous LoadRegion calls
        // (~5 MB protobuf reads on the main thread per miss) -- visible in
        // server-main.log as `step: lookup=300ms` per 100-chunk batch.
        // 256 regions × ~5 MB = ~1.3 GB resident; the column-store cap was
        // already 256 for the same reason.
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

        public void Init(string dir)
        {
            lock (lockObj)
            {
                baseDir = dir;
                Directory.CreateDirectory(baseDir);
                LoadPresence();
                initialized = true;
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

        public bool Has(int chunkX, int chunkZ, int detail)
        {
            lock (lockObj) return present.Contains((chunkX, chunkZ, detail));
        }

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
