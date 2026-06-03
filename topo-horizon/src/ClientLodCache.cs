using System;
using System.Collections.Generic;
using System.IO;
using ProtoBuf;

namespace TopoHorizon
{
    /// <summary>
    /// M2.8 / Option 3: client-side LOD persistence. Buffers chunks received
    /// from the server and writes them to per-region disk files; loads
    /// existing region files on world-enter so re-joins instantly populate
    /// the LOD store without waiting for the server to re-stream.
    ///
    /// Disk layout mirrors the server's <see cref="LodColumnStore"/>:
    /// 16x16-chunk regions, one protobuf file per region named
    /// <c>r.X.Z.lodcache</c>, holding a <see cref="LodRegionData"/> envelope
    /// (the same format the server uses for its detail-0 region files,
    /// reused so we don't have to invent a new schema). Chunks carry their
    /// own detail level inside <see cref="LodColumnGridMsg.Detail"/>, so a
    /// single region file can hold mixed detail-0/2/3/4 entries.
    ///
    /// Cache directory is global (not per-saveGUID). That's fine for the
    /// dev-box single-world case; if multiple worlds were in play, the
    /// stale-data window would last only until the server pushes fresh
    /// versions of each visited chunk. Per-world isolation is a future
    /// refinement; see doc/notes.client-cache-tradeoffs.md.
    ///
    /// All public methods take an internal lock so they're safe to call
    /// from the network thread (chunk receive) and the main thread (flush)
    /// concurrently. Disk I/O happens inside the lock — acceptable since
    /// writes are batched per flush (every 30 s by default) and reads run
    /// once at world-enter.
    /// </summary>
    public class ClientLodCache
    {
        private const int RegionShift = 4;  // 16 chunks/region edge

        private string baseDir;
        private bool initialized;

        // Per-region write buffer keyed by chunk; on flush, each region's
        // entries are merged into the existing file. Holding the wire-format
        // LodColumnGridMsg avoids a Grid->msg round-trip on flush — we
        // already have the msg from the incoming batch.
        private readonly Dictionary<(int RX, int RZ), Dictionary<(int X, int Z), LodColumnGridMsg>>
            dirtyRegions = new();
        private readonly object lockObj = new();

        // Stats surfaced via vstat-like diagnostics.
        public long ChunksLoadedFromDisk { get; private set; }
        public long RegionsWritten { get; private set; }
        public int DirtyRegionCount { get { lock (lockObj) return dirtyRegions.Count; } }
        public string BaseDir => baseDir;

        public void Init(string dir)
        {
            baseDir = dir;
            Directory.CreateDirectory(baseDir);
            initialized = true;
        }

        /// <summary>
        /// Synchronously load every cached region from disk, invoking
        /// <paramref name="handler"/> once per chunk. Called from
        /// LevelFinalize so the player position is known and the renderer's
        /// dirty queue can prioritize nearest-first meshing. Skips files
        /// that fail to deserialize (corrupted or schema-incompatible).
        /// </summary>
        public int LoadAll(Action<int, int, LodColumnGrid> handler)
        {
            if (!initialized) return 0;
            int count = 0;
            string[] files;
            try
            {
                files = Directory.GetFiles(baseDir, "r.*.lodcache");
            }
            catch
            {
                return 0;
            }
            foreach (var file in files)
            {
                LodRegionData data;
                try
                {
                    using var fs = File.OpenRead(file);
                    data = Serializer.Deserialize<LodRegionData>(fs);
                }
                catch
                {
                    continue;  // skip broken file
                }
                if (data?.Grids == null) continue;
                foreach (var msg in data.Grids)
                {
                    handler(msg.ChunkX, msg.ChunkZ, msg.ToGrid());
                    count++;
                }
            }
            ChunksLoadedFromDisk = count;
            return count;
        }

        /// <summary>
        /// Buffer a chunk for eventual write. Subsequent writes for the
        /// same (cx, cz) overwrite the buffered version (so we always
        /// flush the latest server-provided detail level).
        /// </summary>
        public void EnqueueWrite(int cx, int cz, LodColumnGridMsg msg)
        {
            if (!initialized || msg == null) return;
            lock (lockObj)
            {
                var rk = (RX: cx >> RegionShift, RZ: cz >> RegionShift);
                if (!dirtyRegions.TryGetValue(rk, out var bucket))
                {
                    bucket = new Dictionary<(int X, int Z), LodColumnGridMsg>();
                    dirtyRegions[rk] = bucket;
                }
                bucket[(cx, cz)] = msg;
            }
        }

        /// <summary>
        /// Persist every dirty region to disk. Merges with existing
        /// per-region file content (entries in the existing file that
        /// aren't in the buffer survive — chunks we visited in a previous
        /// session and haven't seen this session stay cached).
        /// Returns the number of region files written.
        /// </summary>
        public int Flush()
        {
            if (!initialized) return 0;
            // Snapshot under lock; do disk I/O outside so we don't pin
            // the network thread on file writes if a chunk arrives mid-flush.
            List<KeyValuePair<(int RX, int RZ), Dictionary<(int X, int Z), LodColumnGridMsg>>> snapshot;
            lock (lockObj)
            {
                if (dirtyRegions.Count == 0) return 0;
                snapshot = new List<KeyValuePair<(int RX, int RZ), Dictionary<(int X, int Z), LodColumnGridMsg>>>(dirtyRegions);
                dirtyRegions.Clear();
            }

            int written = 0;
            foreach (var kv in snapshot)
            {
                try
                {
                    SaveRegion(kv.Key.RX, kv.Key.RZ, kv.Value);
                    written++;
                }
                catch
                {
                    // Put the bucket back so we retry next flush.
                    lock (lockObj)
                    {
                        if (!dirtyRegions.TryGetValue(kv.Key, out var existing))
                            dirtyRegions[kv.Key] = kv.Value;
                        else
                            foreach (var e in kv.Value) existing[e.Key] = e.Value;
                    }
                }
            }
            RegionsWritten += written;
            return written;
        }

        private void SaveRegion(int rx, int rz, Dictionary<(int X, int Z), LodColumnGridMsg> bucket)
        {
            string path = RegionPath(rx, rz);

            // Read existing entries so we don't lose chunks not in this
            // flush's bucket.
            var byKey = new Dictionary<(int X, int Z), LodColumnGridMsg>();
            if (File.Exists(path))
            {
                try
                {
                    using var fs = File.OpenRead(path);
                    var existing = Serializer.Deserialize<LodRegionData>(fs);
                    if (existing?.Grids != null)
                        foreach (var g in existing.Grids)
                            byKey[(g.ChunkX, g.ChunkZ)] = g;
                }
                catch
                {
                    // Broken file -> treat as empty; we're about to overwrite.
                }
            }
            // Overlay buffered (latest) versions.
            foreach (var e in bucket) byKey[e.Key] = e.Value;

            var data = new LodRegionData();
            foreach (var g in byKey.Values) data.Grids.Add(g);

            string tmp = path + ".tmp";
            using (var fs = File.Create(tmp)) Serializer.Serialize(fs, data);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        /// <summary>
        /// M2.9: delete every cached region file from disk and drop all
        /// buffered (un-flushed) writes. Used by `.topohorizon cache clear`
        /// to purge stale cached LOD — e.g. inner-disc chunks left over from
        /// an `emitall` experiment — without manual file deletion. Returns
        /// the number of region files deleted. Takes the lock so it's safe
        /// against a concurrent EnqueueWrite from the network thread; a Flush
        /// already in progress operates on its own pre-cleared snapshot, so
        /// the worst case is it re-creates a region we just deleted with
        /// fresh post-clear data, which is correct.
        /// </summary>
        public int Clear()
        {
            if (!initialized) return 0;
            lock (lockObj)
            {
                dirtyRegions.Clear();
                string[] files;
                try { files = Directory.GetFiles(baseDir, "r.*.lodcache"); }
                catch { return 0; }
                int deleted = 0;
                foreach (var f in files)
                {
                    try { File.Delete(f); deleted++; }
                    catch { /* leave it; report what we managed to remove */ }
                }
                ChunksLoadedFromDisk = 0;
                return deleted;
            }
        }

        private string RegionPath(int rx, int rz)
            => Path.Combine(baseDir, $"r.{rx}.{rz}.lodcache");

        public string Stats()
        {
            int dirty;
            lock (lockObj) dirty = dirtyRegions.Count;
            return $"loaded {ChunksLoadedFromDisk} chunks from disk; " +
                   $"{dirty} dirty regions pending; " +
                   $"{RegionsWritten} regions written; " +
                   $"cache dir: {baseDir}";
        }
    }
}
