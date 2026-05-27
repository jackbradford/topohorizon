using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace TopoHorizon
{
    /// <summary>
    /// Server-side entry point. Builds and maintains per-chunk LOD summaries
    /// for every loaded chunk column. Phase 1 of the chunk-summary LOD plan
    /// (see doc/planning.full-lod-horizon.md).
    /// </summary>
    public class HorizonServerMod : ModSystem
    {
        public const string ChannelName = "topohorizon";

        private const int DrainIntervalMs = 100;

        private ICoreServerAPI sapi;
        private LodSummaryStore store;
        private HashSet<(int X, int Z)> dirtyColumns;
        private HashSet<(int X, int Z)> dirtyForPush;  // updates needing to go out
        private IServerNetworkChannel channel;
        private string lodFilePath;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

        public override void Start(ICoreAPI api)
        {
            // Symmetric channel + message-type registration (both sides must
            // register in the same order — protobuf-net tags are positional).
            // HorizonClientStoreMod mirrors this on the client side.
            api.Network
                .RegisterChannel(ChannelName)
                .RegisterMessageType<LodSummaryBatch>();
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;
            store = new LodSummaryStore();
            dirtyColumns = new HashSet<(int, int)>();
            dirtyForPush = new HashSet<(int, int)>();
            channel = api.Network.GetChannel(ChannelName);

            api.Event.SaveGameLoaded += OnSaveGameLoaded;
            api.Event.GameWorldSave += OnGameWorldSave;
            api.Event.ChunkDirty += OnChunkDirty;
            api.Event.PlayerNowPlaying += OnPlayerNowPlaying;
            api.Event.RegisterGameTickListener(OnDrainTick, DrainIntervalMs);

            api.ChatCommands
                .GetOrCreate("topohorizon")
                .RequiresPrivilege(Privilege.controlserver)
                .BeginSubCommand("dumpsummary")
                .WithDescription("Dump LOD summary for the chunk column at (cx, cz)")
                .WithArgs(
                    api.ChatCommands.Parsers.Int("chunkX"),
                    api.ChatCommands.Parsers.Int("chunkZ"))
                .HandleWith(OnDumpSummaryCommand)
                .EndSubCommand()
                .BeginSubCommand("here")
                .WithDescription("Dump LOD summary for the chunk the caller is standing in")
                .HandleWith(OnHereCommand)
                .EndSubCommand()
                .BeginSubCommand("stats")
                .WithDescription("Print LOD summary store stats")
                .HandleWith(OnStatsCommand)
                .EndSubCommand()
                .BeginSubCommand("tallest")
                .WithDescription("List the 20 chunks with the highest sampled heights (find outliers)")
                .HandleWith(OnTallestCommand)
                .EndSubCommand()
                .BeginSubCommand("benchmark")
                .WithDescription("Time PeekChunkColumn(Terrain) on N never-loaded chunks 100 chunks NE of caller")
                .WithArgs(api.ChatCommands.Parsers.Int("count"))
                .HandleWith(OnBenchmarkCommand)
                .EndSubCommand();
        }

        private void OnSaveGameLoaded()
        {
            string baseDir = sapi.GetOrCreateDataPath(
                Path.Combine("topo-horizon", sapi.WorldManager.SaveGame.SavegameIdentifier));
            lodFilePath = Path.Combine(baseDir, "summary.lod");

            try
            {
                store.Load(lodFilePath);
                sapi.Logger.Notification(
                    "[TopoHorizon] Loaded {0} chunk summaries from {1}",
                    store.Count, lodFilePath);
            }
            catch (Exception ex)
            {
                sapi.Logger.Warning(
                    "[TopoHorizon] Failed to load LOD store at {0}: {1}. Starting fresh.",
                    lodFilePath, ex.Message);
            }
        }

        private void OnGameWorldSave()
        {
            if (lodFilePath == null) return;
            DrainDirty();
            try
            {
                store.Save(lodFilePath);
                sapi.Logger.Notification(
                    "[TopoHorizon] Saved {0} chunk summaries to {1}",
                    store.Count, lodFilePath);
            }
            catch (Exception ex)
            {
                sapi.Logger.Error(
                    "[TopoHorizon] Failed to save LOD store to {0}: {1}",
                    lodFilePath, ex.Message);
            }
        }

        private void OnChunkDirty(Vec3i chunkCoord, IWorldChunk chunk, EnumChunkDirtyReason reason)
        {
            dirtyColumns.Add((chunkCoord.X, chunkCoord.Z));
        }

        private void OnDrainTick(float dt)
        {
            if (dirtyColumns.Count > 0) DrainDirty();
            if (dirtyForPush.Count > 0) PushDirty();
        }

        private void DrainDirty()
        {
            foreach (var key in dirtyColumns)
            {
                if (TryComputeSummary(key.X, key.Z, out var summary))
                {
                    store.Put(key.X, key.Z, summary);
                    dirtyForPush.Add(key);
                }
            }
            dirtyColumns.Clear();
        }

        /// <summary>
        /// Broadcast everything in dirtyForPush as a single batch. v1: every
        /// playing client gets every update; no per-player radius filter.
        /// </summary>
        private void PushDirty()
        {
            if (channel == null || dirtyForPush.Count == 0) return;

            int n = dirtyForPush.Count;
            var entries = new List<KeyValuePair<(int X, int Z), LodSummary>>(n);
            foreach (var key in dirtyForPush)
            {
                if (store.TryGet(key.X, key.Z, out var summary))
                {
                    entries.Add(new KeyValuePair<(int X, int Z), LodSummary>(key, summary));
                }
            }
            dirtyForPush.Clear();

            if (entries.Count == 0) return;
            var batch = LodSummaryBatch.FromSummaries(entries, entries.Count);
            channel.BroadcastPacket(batch);
        }

        private void OnPlayerNowPlaying(IServerPlayer player)
        {
            if (channel == null || store.Count == 0) return;

            // Initial sync: dump the entire current store to the joining
            // client in one batch. For Portland-scale (~400k chunks max) this
            // is ~40 MB serialized. Fine for first cut; split into multiple
            // batches if memory or packet size becomes a problem.
            var entries = new List<KeyValuePair<(int X, int Z), LodSummary>>(store.Count);
            store.CopyTo(entries);
            var batch = LodSummaryBatch.FromSummaries(entries, entries.Count);
            channel.SendPacket(batch, player);
            sapi.Logger.Notification(
                "[TopoHorizon] Sent {0} initial summaries to player {1}",
                entries.Count, player.PlayerName);
        }

        private bool TryComputeSummary(int chunkX, int chunkZ, out LodSummary summary)
        {
            summary = default;
            IServerMapChunk mapChunk = sapi.WorldManager.GetMapChunk(chunkX, chunkZ);
            if (mapChunk?.RainHeightMap == null) return false;

            summary = LodSummary.Empty();
            var rain = mapChunk.RainHeightMap;
            var ba = sapi.World.BlockAccessor;
            int chunkWorldX = chunkX * 32;
            int chunkWorldZ = chunkZ * 32;
            int mapSizeY = ba.MapSizeY;
            var pos = new BlockPos(0);  // dimension 0 = overworld

            // First pass: collect raw heights and find median of valid ones.
            // RainHeightMap can hold sentinel-like values (e.g. 65533 from
            // an underflow inside BlockSchematicStructure.cs:270 when a
            // never-initialized column gets decremented). We clamp those to
            // the chunk's median valid height so they don't render as
            // sky-piercing spikes.
            var raw = new ushort[LodSummary.SampleCount];
            int validCount = 0;
            for (int sz = 0; sz < LodSummary.SamplesPerAxis; sz++)
            {
                int inZ = LodSummary.SampleToInChunk(sz);
                for (int sx = 0; sx < LodSummary.SamplesPerAxis; sx++)
                {
                    int inX = LodSummary.SampleToInChunk(sx);
                    ushort h = rain[inZ * 32 + inX];
                    raw[sz * LodSummary.SamplesPerAxis + sx] = h;
                    if (h < mapSizeY) validCount++;
                }
            }
            ushort medianH = (ushort)(mapSizeY / 2);
            if (validCount > 0)
            {
                var valid = new ushort[validCount];
                int vi = 0;
                foreach (var h in raw) if (h < mapSizeY) valid[vi++] = h;
                System.Array.Sort(valid);
                medianH = valid[validCount / 2];
            }

            bool warned = false;
            for (int sz = 0; sz < LodSummary.SamplesPerAxis; sz++)
            {
                int inZ = LodSummary.SampleToInChunk(sz);
                for (int sx = 0; sx < LodSummary.SamplesPerAxis; sx++)
                {
                    int inX = LodSummary.SampleToInChunk(sx);
                    int idx = sz * LodSummary.SamplesPerAxis + sx;
                    ushort h = raw[idx];
                    if (h >= mapSizeY)
                    {
                        if (!warned)
                        {
                            sapi.Logger.Warning(
                                "[TopoHorizon] Chunk ({0},{1}) has bogus RainHeightMap value {2} at sample ({3},{4}); clamping to median {5}",
                                chunkX, chunkZ, h, sx, sz, medianH);
                            warned = true;
                        }
                        h = medianH;
                    }
                    summary.Heights[idx] = h;
                    pos.Set(chunkWorldX + inX, h, chunkWorldZ + inZ);
                    summary.SurfaceBlockIds[idx] = ba.GetBlockId(pos);
                }
            }
            return true;
        }

        private TextCommandResult OnDumpSummaryCommand(TextCommandCallingArgs args)
        {
            int cx = (int)args[0];
            int cz = (int)args[1];
            return DumpSummary(cx, cz);
        }

        private TextCommandResult OnHereCommand(TextCommandCallingArgs args)
        {
            var pos = args.Caller?.Pos;
            if (pos == null)
            {
                return TextCommandResult.Error("This command requires a positioned caller (a player).");
            }
            int cx = (int)System.Math.Floor(pos.X / 32.0);
            int cz = (int)System.Math.Floor(pos.Z / 32.0);
            return DumpSummary(cx, cz, prefix: $"You are at block ({pos.X:F0}, {pos.Y:F0}, {pos.Z:F0}) = chunk ({cx}, {cz}).\n");
        }

        private TextCommandResult DumpSummary(int cx, int cz, string prefix = null)
        {
            if (!store.TryGet(cx, cz, out var summary))
            {
                return TextCommandResult.Success(
                    (prefix ?? "") + $"No summary cached for chunk ({cx}, {cz}). Loaded chunks only.");
            }

            var sb = new StringBuilder();
            if (prefix != null) sb.Append(prefix);
            sb.AppendLine($"LOD summary for chunk ({cx}, {cz}):");
            sb.AppendLine("Heights (4x4, row-major, sample-z increasing down):");
            for (int sz = 0; sz < LodSummary.SamplesPerAxis; sz++)
            {
                for (int sx = 0; sx < LodSummary.SamplesPerAxis; sx++)
                {
                    sb.Append($"{summary.Heights[sz * 4 + sx],5} ");
                }
                sb.AppendLine();
            }
            sb.AppendLine("Surface block ids (same layout):");
            for (int sz = 0; sz < LodSummary.SamplesPerAxis; sz++)
            {
                for (int sx = 0; sx < LodSummary.SamplesPerAxis; sx++)
                {
                    int id = summary.SurfaceBlockIds[sz * 4 + sx];
                    string code = sapi.World.GetBlock(id)?.Code?.ToShortString() ?? "?";
                    sb.Append($"{id}:{code} ");
                }
                sb.AppendLine();
            }
            return TextCommandResult.Success(sb.ToString());
        }

        private TextCommandResult OnStatsCommand(TextCommandCallingArgs args)
        {
            return TextCommandResult.Success(
                $"LOD store: {store.Count} chunk summaries, " +
                $"{dirtyColumns.Count} pending dirty. File: {lodFilePath ?? "<not loaded yet>"}");
        }

        private TextCommandResult OnBenchmarkCommand(TextCommandCallingArgs args)
        {
            int n = (int)args[0];
            if (n <= 0 || n > 1000)
            {
                return TextCommandResult.Error("count must be in 1..1000");
            }
            var pos = args.Caller?.Pos;
            if (pos == null)
            {
                return TextCommandResult.Error("Need a positioned caller (run as a player)");
            }
            var caller = args.Caller.Player as IServerPlayer;

            int startCx = (int)System.Math.Floor(pos.X / 32.0) + 100;
            int startCz = (int)System.Math.Floor(pos.Z / 32.0) + 100;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            int completed = 0;
            for (int i = 0; i < n; i++)
            {
                int cx = startCx + i;
                int cz = startCz;
                var options = new ChunkPeekOptions
                {
                    UntilPass = EnumWorldGenPass.Terrain,
                    OnGenerated = chunks =>
                    {
                        int done = System.Threading.Interlocked.Increment(ref completed);
                        if (done == n)
                        {
                            sw.Stop();
                            double total = sw.Elapsed.TotalMilliseconds;
                            double avg = total / n;
                            double rate = n * 1000.0 / total;
                            string msg = $"[TopoHorizon] benchmark: {n} chunks via PeekChunkColumn(Terrain) " +
                                         $"in {total:F0} ms = {avg:F1} ms/chunk avg ({rate:F1} chunks/sec, parallel-batched)";
                            sapi.Logger.Notification(msg);
                            caller?.SendMessage(0, msg, EnumChatType.CommandSuccess);
                        }
                    }
                };
                sapi.WorldManager.PeekChunkColumn(cx, cz, options);
            }

            return TextCommandResult.Success(
                $"Submitted {n} PeekChunkColumn(Terrain) requests at ({startCx},{startCz})..({startCx + n - 1},{startCz}). Result follows when complete.");
        }

        private TextCommandResult OnTallestCommand(TextCommandCallingArgs args)
        {
            var entries = new List<KeyValuePair<(int X, int Z), LodSummary>>(store.Count);
            store.CopyTo(entries);
            var scored = new List<((int X, int Z) Key, ushort MaxH, int Mode)>(entries.Count);
            foreach (var e in entries)
            {
                ushort max = 0;
                for (int s = 0; s < LodSummary.SampleCount; s++)
                {
                    if (e.Value.Heights[s] > max) max = e.Value.Heights[s];
                }
                scored.Add((e.Key, max, e.Value.SurfaceBlockIds[0]));
            }
            scored.Sort((a, b) => b.MaxH.CompareTo(a.MaxH));

            var sb = new StringBuilder();
            sb.AppendLine($"Top 20 chunks by max sampled height (of {scored.Count} total):");
            int n = System.Math.Min(20, scored.Count);
            for (int i = 0; i < n; i++)
            {
                var s = scored[i];
                sb.AppendLine($"  chunk ({s.Key.X}, {s.Key.Z})  maxH={s.MaxH}  sample0blk={s.Mode}");
            }
            return TextCommandResult.Success(sb.ToString());
        }
    }
}
