using System.Collections.Generic;
using System.IO;
using ProtoBuf;

namespace TopoHorizon
{
    // === Network messages (M4 LOD distribution & delta sync) =================
    // Appended to the existing "topohorizon" channel AFTER LodSummaryBatch /
    // LodColumnBatch, in the SAME order on both sides (protobuf-net tags are
    // positional). See doc/planning.lod-distribution-sync.md §6.

    /// <summary>Server → client on join. Tells the client which world's pyramid
    /// to read, the base-pyramid epoch (so it can detect a server-side rebuild),
    /// the deepest node level, and the server's current edit watermark. The
    /// absolute <see cref="ServerStorePath"/> lets a SAME-MACHINE / single-player
    /// client read the server's store directly (remote clients ignore it and use
    /// their own dataPath). <see cref="WorldExtent"/> carries the server config's
    /// world box so the client's world-edge fade needs no per-world client config.</summary>
    [ProtoContract]
    public class LodClipmapHandshake
    {
        [ProtoMember(1)] public string SaveId;
        [ProtoMember(2)] public long BaseEpoch;
        [ProtoMember(3)] public int MaxNodeLevel;
        [ProtoMember(4)] public long ServerWatermark;
        [ProtoMember(5)] public string ServerStorePath;
        /// <summary>Generated-world box in absolute world blocks, [minX, minZ, maxX, maxZ],
        /// from the SERVER config's lodWorldExtent. null/empty when the admin didn't set it
        /// — the client then leaves the world-edge fade inert. See HorizonConfig.LodWorldExtent.</summary>
        [ProtoMember(6)] public double[] WorldExtent;
    }

    /// <summary>Client → server. "My base is BaseEpoch and I have everything up to
    /// HaveWatermark — send me what changed since." Sent on join (after the
    /// handshake) once the client has resolved its local store + manifest.</summary>
    [ProtoContract]
    public class LodClipmapSyncRequest
    {
        [ProtoMember(1)] public long BaseEpoch;
        [ProtoMember(2)] public long HaveWatermark;
    }

    /// <summary>Server → client. A batch of changed LOD grids (chunk = level 0,
    /// node = level ≥ 1; <see cref="LodColumnGridMsg.Detail"/> carries the level).
    /// Sent both for connect-time catch-up (in <see cref="Last"/>-terminated
    /// batches) and for real-time edits (a single batch, Last = true). The client
    /// advances its watermark to <see cref="ServerWatermark"/> on the Last
    /// batch.</summary>
    [ProtoContract]
    public class LodClipmapDelta
    {
        [ProtoMember(1)] public long ServerWatermark;
        [ProtoMember(2)] public bool Last;
        [ProtoMember(3)] public List<LodColumnGridMsg> Grids = new();
    }

    // === Persisted version manifest =========================================

    [ProtoContract]
    public class LodVersionManifestData
    {
        [ProtoMember(1)] public long BaseEpoch;
        [ProtoMember(2)] public long Watermark;
        // Edited-grid map as parallel arrays (protobuf packs these compactly).
        // Server-only payload; the client persists just BaseEpoch + Watermark.
        [ProtoMember(3)] public int[] Levels;
        [ProtoMember(4)] public int[] Xs;
        [ProtoMember(5)] public int[] Zs;
        [ProtoMember(6)] public long[] Versions;
    }

    /// <summary>
    /// Tracks, per edited LOD grid <c>(level, x, z)</c>, the version at which it
    /// last changed since the base pyramid build. Grids NOT listed are implicitly
    /// version 0 (baseline, shipped with the out-of-band base download), so the
    /// manifest only holds edited grids and stays small — player edits are sparse.
    /// See doc/planning.lod-distribution-sync.md §5.
    ///
    /// The server stamps edits and answers <see cref="Since"/> for catch-up. The
    /// client only uses <see cref="BaseEpoch"/> + <see cref="Watermark"/> (its
    /// edited map stays empty); it advances the watermark as it applies deltas.
    /// Thread-safe: edits are stamped from the off-thread refold task, reads from
    /// the network/tick thread.
    /// </summary>
    public sealed class LodVersionManifest
    {
        private readonly object sync = new();
        private readonly Dictionary<(int Level, int X, int Z), long> edited = new();
        private long baseEpoch;
        private long watermark;
        private string path;

        public long BaseEpoch { get { lock (sync) return baseEpoch; } }
        public long Watermark { get { lock (sync) return watermark; } }

        /// <summary>Load <c>dir/clipmap-manifest.bin</c>, or initialize fresh with
        /// <paramref name="defaultEpochIfNew"/> when absent/unreadable.</summary>
        public void Init(string dir, long defaultEpochIfNew)
        {
            lock (sync)
            {
                path = Path.Combine(dir, "clipmap-manifest.bin");
                edited.Clear();
                if (File.Exists(path))
                {
                    try
                    {
                        using var fs = File.OpenRead(path);
                        var d = Serializer.Deserialize<LodVersionManifestData>(fs);
                        baseEpoch = d.BaseEpoch;
                        watermark = d.Watermark;
                        int n = d.Levels?.Length ?? 0;
                        for (int i = 0; i < n; i++)
                            edited[(d.Levels[i], d.Xs[i], d.Zs[i])] = d.Versions[i];
                        return;
                    }
                    catch { /* fall through to fresh */ }
                }
                baseEpoch = defaultEpochIfNew;
                watermark = 0;
            }
        }

        /// <summary>Allocate the next monotonic version (one per edit event).</summary>
        public long NextVersion()
        {
            lock (sync) return ++watermark;
        }

        /// <summary>Record that grid (level, x, z) changed at <paramref name="version"/>.</summary>
        public void Stamp(int level, int x, int z, long version)
        {
            lock (sync)
            {
                edited[(level, x, z)] = version;
                if (version > watermark) watermark = version;
            }
        }

        /// <summary>All edited grids with version &gt; <paramref name="sinceWatermark"/>.</summary>
        public List<(int Level, int X, int Z, long Version)> Since(long sinceWatermark)
        {
            var list = new List<(int, int, int, long)>();
            lock (sync)
                foreach (var kv in edited)
                    if (kv.Value > sinceWatermark)
                        list.Add((kv.Key.Level, kv.Key.X, kv.Key.Z, kv.Value));
            return list;
        }

        /// <summary>Client side: advance the watermark after applying a Last delta.</summary>
        public void AdvanceWatermark(long w)
        {
            lock (sync) if (w > watermark) watermark = w;
        }

        /// <summary>Mark a brand-new base pyramid build: new epoch, watermark reset,
        /// no edits. Bump after a full <c>/topohorizon buildpyramid</c> so clients
        /// know to re-download the base.</summary>
        public void SetEpochAndReset(long epoch)
        {
            lock (sync)
            {
                baseEpoch = epoch;
                watermark = 0;
                edited.Clear();
            }
        }

        public void Save()
        {
            lock (sync)
            {
                if (path == null) return;
                var d = new LodVersionManifestData { BaseEpoch = baseEpoch, Watermark = watermark };
                int n = edited.Count;
                d.Levels = new int[n]; d.Xs = new int[n]; d.Zs = new int[n]; d.Versions = new long[n];
                int i = 0;
                foreach (var kv in edited)
                {
                    d.Levels[i] = kv.Key.Level; d.Xs[i] = kv.Key.X; d.Zs[i] = kv.Key.Z; d.Versions[i] = kv.Value;
                    i++;
                }
                string tmp = path + ".tmp";
                using (var fs = File.Create(tmp)) Serializer.Serialize(fs, d);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
        }
    }
}
