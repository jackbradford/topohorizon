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
        private const int DrainIntervalMs = 100;

        private ICoreServerAPI sapi;
        private LodSummaryStore store;
        private HashSet<(int X, int Z)> dirtyColumns;
        private string lodFilePath;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;
            store = new LodSummaryStore();
            dirtyColumns = new HashSet<(int, int)>();

            api.Event.SaveGameLoaded += OnSaveGameLoaded;
            api.Event.GameWorldSave += OnGameWorldSave;
            api.Event.ChunkDirty += OnChunkDirty;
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
            if (dirtyColumns.Count == 0) return;
            DrainDirty();
        }

        private void DrainDirty()
        {
            foreach (var key in dirtyColumns)
            {
                if (TryComputeSummary(key.X, key.Z, out var summary))
                {
                    store.Put(key.X, key.Z, summary);
                }
            }
            dirtyColumns.Clear();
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
            var pos = new BlockPos(0);  // dimension 0 = overworld

            for (int sz = 0; sz < LodSummary.SamplesPerAxis; sz++)
            {
                int inZ = LodSummary.SampleToInChunk(sz);
                for (int sx = 0; sx < LodSummary.SamplesPerAxis; sx++)
                {
                    int inX = LodSummary.SampleToInChunk(sx);
                    int idx = sz * LodSummary.SamplesPerAxis + sx;
                    ushort h = rain[inZ * 32 + inX];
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
    }
}
