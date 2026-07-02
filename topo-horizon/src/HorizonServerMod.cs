using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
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

        // LOD ring radius in chunks, from HorizonConfig and clamped against
        // VS's MaxChunkRadius at startup (see StartServerSide).
        private int lodChunkRadius;
        private const int LodGenTickIntervalMs = 100;

        // M2.9: hard cap on each player's Pending column-push set so
        // PushColumns's O(N) nearest-K scan stays cheap. From
        // HorizonConfig.LodMaxPendingPerPlayer; 0 disables the bound.
        // See doc/notes.lag-and-close-lod.md issue 1.
        private int maxPendingPerPlayer;
        // Count of Pending adds dropped because a player was at the cap since
        // the last rescan log; surfaced (and reset) in RescanRingForAllPlayers.
        private int pendingCapDrops;
        // M2.9: worldgen pass each LOD ring peek runs to, from
        // HorizonConfig.LodPeekPass. Default Terrain keeps surface colours
        // (GenBlockLayers is pass 1) but skips the Vegetation pass whose
        // tree/patch generators NRE in virgin-terrain peeks. See
        // doc/notes.vegetation-peek-nre.md.
        private EnumWorldGenPass lodPeekPass;

        // M2.11: seam-relative detail ramp widths (chunks past the real-chunk
        // edge), from HorizonConfig.LodDetailRingChunks. Index d = width of the
        // detail-d band; everything past the sum is MaxDetail. See
        // LodDetailLevels.DetailForDistance.
        private int[] detailRingChunks;

        // PeekChunkColumn occasionally never fires its OnGenerated callback
        // (seen when a ring chunk races with normal chunk-loading near the
        // player's sent-radius edge). Such chunks would otherwise sit in
        // lodInFlight forever — never stored, never re-queued — leaving
        // permanent voids (the NW/NE holes, 2026-05-28). Entries older than
        // this are swept so the next rescan re-queues and re-issues them.
        // Bumped 60s -> 300s (5 min). The Vegetation peek pass cascades
        // neighbor-chunk generation up to the same pass, and at saturated
        // load each chunk's effective completion time blows past a minute.
        // The 60s value caused 60-70% of peeks to time out and get
        // re-queued via rescan, doubling the work. 5 minutes lets the
        // cascade complete naturally and the chunk lands on disk first try.
        private const long InFlightTimeoutMs = 300_000;
        // Cap simultaneous peeks so VS's worldgen isn't drowning in
        // neighbor cascades. With the previous unbounded issue rate we hit
        // ~520 in-flight, and each one took longer because of the
        // contention. Capping near 64 keeps the queue depth manageable and
        // lets individual chunks complete at the rate the actual
        // worldgen can sustain.
        private const int MaxInFlightPeeks = 64;

        private ICoreServerAPI sapi;
        private HorizonConfig config;
        private LodSummaryStore store;
        private readonly LodColumnStore columnStore = new();  // M2.5a voxel source of truth
        // M2.5b: memory-LRU cache of downsampled (coarse) grids keyed by
        // (cx, cz, detail). Skips re-running the downsampler on repeat sends
        // (multi-player, detail-level transitions). 4096 entries ≈ ~800 chunks
        // × 5 detail levels of working set; initial 1024 cap was already
        // saturated during steady-state pushes. PushColumns now consults
        // this BEFORE columnStore.TryGet, so cache hits skip the disk-paging
        // path entirely.
        // M2.7: disk-persistent coarse cache. Initialized in OnSaveGameLoaded
        // with a per-world directory under columns/. Survives restart so the
        // pregen output is reusable across sessions — no recompute on join.
        private readonly LodCoarseStore coarseCache = new LodCoarseStore();
        // M3/P3: clipmap node pyramid (levels >= 1) + unified accessor over it
        // and the detail-0 columnStore (level 0). Folded by /buildpyramid and
        // by edits; read by the (P4) clipmap renderer. Initialized in
        // OnSaveGameLoaded (null until a world is loaded).
        private readonly LodNodeStore nodeStore = new LodNodeStore();
        private LodNodePyramid pyramid;
        private int maxNodeLevel;
        private HashSet<(int X, int Z)> dirtyColumns;
        private HashSet<(int X, int Z)> dirtyForPush;  // updates needing to go out
        // M2.10: columns whose blocks were EDITED in-session -> value is the last
        // edit time (ms); detail-0 is re-extracted from the live chunk once the
        // edits settle. Separate from dirtyColumns (which only refreshes the
        // coarse summary) because detail-0 must read the LIVE chunk, not a peek.
        private Dictionary<(int X, int Z), long> detailDirty;
        private IServerNetworkChannel channel;
        private string lodFilePath;

        // --- M4 clipmap distribution / delta sync ---------------------------
        // The server keeps its own pyramid fresh on edits (clipmap edit capture),
        // versions changed grids in a manifest, and ships only the changed grids to
        // clients (connect-time catch-up + real-time). Clients get the giant base
        // out-of-band. See doc/planning.lod-distribution-sync.md.
        private LodVersionManifest manifest;
        private string clipmapBaseDir;     // the world's topo-horizon/<saveId> dir
        private string savegameId;
        // Auto-derived generated-world box in absolute world blocks [minX,minZ,maxX,maxZ],
        // from the populated level-0 columns; pushed to clients in the handshake so their
        // world-edge fade needs no per-world config. null when the pyramid is empty.
        private double[] clipmapWorldExtent;
        private volatile bool clipmapSaveInProgress;   // an off-thread autosave flush is running
        private readonly HashSet<string> clipmapClients = new();   // synced player UIDs
        private sealed class ClipmapSyncJob
        {
            public IServerPlayer Player;
            public readonly System.Collections.Concurrent.ConcurrentQueue<LodClipmapDelta> Ready = new();
            public volatile bool Done;
        }
        private readonly List<ClipmapSyncJob> clipmapSyncJobs = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<LodClipmapDelta> clipmapRealtime = new();
        private const int ClipmapDeltaMaxBytes = 600_000;   // keep packets < VS's 1 MB cap
        private const int ClipmapTickMs = 250;
        private const int ClipmapSyncPacketsPerTick = 4;    // throttle the connect-time drain

        // Phase 5 state
        private HashSet<(int X, int Z)> lodCandidates;  // ring chunks awaiting gen
        private Dictionary<(int X, int Z), long> lodInFlight;  // PeekChunkColumn issued -> issue time (ms); timed out if stuck
        private readonly List<(int X, int Z)> staleInFlight = new();  // scratch for the timeout sweep
        private long lastRescanMs;
        private int genBudgetPerTick;
        private long rescanIntervalMs;

        // M3/P3 fillbase: load-path sweep that extends detail-0 (columnStore)
        // world-wide from the savegame so /buildpyramid has a complete base.
        // Uses LoadChunkColumnPriority — NOT peek (peek regenerates and ignores
        // the save; see doc Q1). All WorldManager/GetChunk calls run on the fill
        // tick (main thread); OnLoaded only hands the coord back via a
        // thread-safe queue. Run as the SOLE activity (no other players
        // exploring) — the tick extracts from freshly-loaded live chunks.
        private const int FillTickIntervalMs = 100;
        private const int FillMaxInFlight = 16;       // loads issued but not yet processed (M3: 32->16 to cap VS chunk-load memory churn)
        private const int FillProcessBudget = 16;     // chunks extracted per tick
        private readonly Queue<(int X, int Z)> fillQueue = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<(int X, int Z)> fillReady = new();
        private int fillInFlight;                      // touched only on the fill tick (main thread)
        private bool fillActive;
        private int fillTotal, fillDone, fillSkipped;
        private long fillLastLogMs;
        private IServerPlayer fillCaller;
        private bool fillForce;                        // re-extract chunks that already have detail-0

        // Initial-sync jobs: the full store can be tens of MB serialized,
        // which exceeds VS's non-creative 1 MB packet cap. Each joining player
        // gets a job that drains in <1 MB batches across drain ticks.
        private const int InitialSyncBatchChunks = 8000;  // ~700 KB/packet, safely under the cap
        private sealed class SyncJob
        {
            public IServerPlayer Player;
            public List<KeyValuePair<(int X, int Z), LodSummary>> Entries;
            public int Next;
        }
        private readonly List<SyncJob> syncJobs = new();

        // --- M2.5a-ii column streaming ---------------------------------------
        // Per-player state: which detail level (if any) the player has received
        // for each chunk, and a pending set populated by rescan + OnChunkPeeked.
        // Downsample-on-send: a single detail-0 grid in the store can be served
        // to different players at different coarseness based on each player's
        // distance, so we serialize the per-distance downsample on the push
        // path rather than storing per-level copies (architecture §2 lazy coarse).
        private sealed class PlayerColumnState
        {
            public IServerPlayer Player;
            public readonly Dictionary<(int X, int Z), byte> SentDetail = new();
            public readonly HashSet<(int X, int Z)> Pending = new();
        }
        private readonly Dictionary<string, PlayerColumnState> playerColumnStates = new();

        // M2.9: bounded Pending add. When the player's Pending set is at the
        // cap, drop NEW keys (re-adds of keys already pending are harmless
        // no-ops and don't grow the set). Dropped chunks aren't lost — the
        // periodic rescan re-adds them once the backlog drains below the cap,
        // so they stream eventually, just more slowly. Keeps PushColumns's
        // per-tick O(N) nearest-K scan bounded. See
        // doc/notes.lag-and-close-lod.md issue 1.
        private void TryAddPending(PlayerColumnState st, (int X, int Z) key)
        {
            if (maxPendingPerPlayer > 0 && st.Pending.Count >= maxPendingPerPlayer
                && !st.Pending.Contains(key))
            {
                pendingCapDrops++;
                return;
            }
            st.Pending.Add(key);
        }

        // VS non-creative packet cap is 1 MB. 700 KB matches the M1 batch cap;
        // we estimate bytes per grid (header + arrays) before adding to a batch.
        private const int MaxColumnBatchBytes = 700_000;
        // Hard cap on grids per batch. The byte cap alone is too lax: at detail
        // 4 a grid is ~230 B, so 700 KB ≈ 3 k grids/tick × 10 ticks/sec = 30 k
        // chunks/sec, each requiring a downsample-from-detail-0 (~3 k segment
        // copies) AND a columnStore.TryGet that often pages a region from disk.
        // That combo produced 2 s ticks (LRU thrashing + GC churn). 100/tick
        // = 1 k grids/sec ≈ 230 KB/s drain — still ~60 s for a 60 k backlog,
        // CPU-cheap.
        private const int MaxColumnBatchGrids = 100;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

        public override void Start(ICoreAPI api)
        {
            // Symmetric channel + message-type registration (both sides must
            // register in the same order — protobuf-net tags are positional).
            // HorizonClientStoreMod mirrors this on the client side.
            api.Network
                .RegisterChannel(ChannelName)
                .RegisterMessageType<LodSummaryBatch>()
                .RegisterMessageType<LodColumnBatch>()
                // M4 clipmap distribution/sync (must match HorizonClientStoreMod.Start order).
                .RegisterMessageType<LodClipmapHandshake>()
                .RegisterMessageType<LodClipmapSyncRequest>()
                .RegisterMessageType<LodClipmapDelta>();
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;
            config = LoadConfig();
            store = new LodSummaryStore();
            dirtyColumns = new HashSet<(int, int)>();
            dirtyForPush = new HashSet<(int, int)>();
            detailDirty = new Dictionary<(int, int), long>();
            channel = api.Network.GetChannel(ChannelName);

            // Phase 5 state
            lodCandidates = new HashSet<(int, int)>();
            lodInFlight = new Dictionary<(int, int), long>();
            lastRescanMs = -1;  // force a rescan as soon as a player is connected
            genBudgetPerTick = Math.Max(1, (config.LodGenChunksPerSec * LodGenTickIntervalMs + 999) / 1000);
            rescanIntervalMs = (long)config.LodGenRescanIntervalSec * 1000L;
            maxPendingPerPlayer = Math.Max(0, config.LodMaxPendingPerPlayer);
            detailRingChunks = (config.LodDetailRingChunks != null && config.LodDetailRingChunks.Length > 0)
                ? config.LodDetailRingChunks
                : new[] { 8, 16, 32, 64 };
            maxNodeLevel = Math.Max(1, config.LodMaxNodeLevel);
            api.Logger.Notification(
                "[TopoHorizon] LOD detail ramp (seam-relative, chunks/band): [{0}] + detail{1} tail",
                string.Join(", ", detailRingChunks), LodDetailLevels.MaxDetail);
            if (!Enum.TryParse(config.LodPeekPass, ignoreCase: true, out lodPeekPass)
                || lodPeekPass == EnumWorldGenPass.None)
            {
                api.Logger.Warning(
                    "[TopoHorizon] LodPeekPass '{0}' not recognized; falling back to Terrain. "
                    + "Valid: Terrain, TerrainFeatures, Vegetation.", config.LodPeekPass);
                lodPeekPass = EnumWorldGenPass.Terrain;
            }
            api.Logger.Notification("[TopoHorizon] LOD peek pass = {0}", lodPeekPass);

            // LodChunkRadius must exceed MaxChunkRadius — the ring generates
            // cheb in (sentRadius, LodChunkRadius], and sentRadius can be as
            // large as MaxChunkRadius, so anything <= MaxChunkRadius yields an
            // empty/degenerate ring. Clamp + warn.
            int maxChunkRadius = api.Server.Config.MaxChunkRadius;
            lodChunkRadius = config.LodChunkRadius;
            if (lodChunkRadius <= maxChunkRadius)
            {
                int clamped = maxChunkRadius + 1;
                api.Logger.Warning(
                    "[TopoHorizon] LodChunkRadius ({0}) <= MaxChunkRadius ({1}); clamping to {2}. "
                    + "LOD only covers ground beyond the real-chunk radius, so it must be larger.",
                    lodChunkRadius, maxChunkRadius, clamped);
                lodChunkRadius = clamped;
            }

            api.Event.SaveGameLoaded += OnSaveGameLoaded;
            api.Event.GameWorldSave += OnGameWorldSave;
            api.Event.ChunkDirty += OnChunkDirty;
            api.Event.ChunkColumnLoaded += OnChunkColumnLoaded;
            api.Event.PlayerDisconnect += OnPlayerDisconnect;
            api.Event.RegisterGameTickListener(OnFillTick, FillTickIntervalMs);  // M3/P3 fillbase driver (idle unless a fill is active)

            // R1: when this world uses the clipmap renderer, clients read the node
            // pyramid straight off disk — so the server must NOT do the old summary/
            // voxel streaming. That path did a full ~2.3M-summary join sync + a ring
            // peek/push that stalled ticks for seconds. Keep capture/fill/commands;
            // drop the join-sync + drain-push + ring-gen ticks.
            if (config.IsClipmap)
            {
                api.Logger.Notification(
                    "[TopoHorizon] DataSource=clipmap -> legacy summary/voxel streaming disabled. "
                    + "M4 delta sync active: handshake on join + edit capture + changed-grid deltas (base is out-of-band).");
                // M4: keep the server's pyramid fresh on edits and serve deltas.
                api.Event.PlayerNowPlaying += OnClipmapPlayerNowPlaying;
                api.Event.DidPlaceBlock += OnClipmapBlockPlaced;   // real edits only (not ambient ChunkDirty)
                api.Event.DidBreakBlock += OnClipmapBlockBroken;
                channel.SetMessageHandler<LodClipmapSyncRequest>(OnClipmapSyncRequest);
                api.Event.RegisterGameTickListener(OnClipmapTick, ClipmapTickMs);
            }
            else
            {
                api.Event.PlayerNowPlaying += OnPlayerNowPlaying;
                api.Event.RegisterGameTickListener(OnDrainTick, DrainIntervalMs);
                api.Event.RegisterGameTickListener(OnLodGenTick, LodGenTickIntervalMs);
                api.Logger.Notification(
                    "[TopoHorizon] LOD gen: ring={0} chunks, MaxChunkRadius={1}, budget={2} chunks/sec ({3}/tick), rescan every {4}s",
                    lodChunkRadius, maxChunkRadius, config.LodGenChunksPerSec, genBudgetPerTick, config.LodGenRescanIntervalSec);
            }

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
                .EndSubCommand()
                .BeginSubCommand("m2extract")
                .WithDescription("M2.2: extract a voxel-column grid for the caller's loaded chunk and report stats")
                .HandleWith(OnM2ExtractCommand)
                .EndSubCommand()
                .BeginSubCommand("m2store")
                .WithDescription("M2.5a: column-store stats + a serialize round-trip check on the caller's chunk")
                .HandleWith(OnM2StoreCommand)
                .EndSubCommand()
                .BeginSubCommand("repeek")
                .WithDescription("Invalidate stored LOD chunks within <radius> chunks of caller so the rescan re-peeks them under the current UntilPass setting. Use when peek policy changed and existing chunks have stale data.")
                .WithArgs(api.ChatCommands.Parsers.Int("radius"))
                .HandleWith(OnRepeekCommand)
                .EndSubCommand()
                .BeginSubCommand("pregen")
                .WithDescription("M2.7 pre-generate the LOD ring: enqueue every chunk within <radius> chunks of caller that isn't already in the column store. Run this once per world; on subsequent joins the cached detail pyramid loads from disk with no recompute.")
                .WithArgs(api.ChatCommands.Parsers.Int("radius"))
                .HandleWith(OnPregenCommand)
                .EndSubCommand()
                .BeginSubCommand("buildcoarse")
                .WithDescription("M2.7 fast-path: for every chunk in <radius> that already has detail-0 in the column store but is missing coarse detail levels, downsample and persist. ~30 chunks/sec vs ~3 for a full re-peek. Use to populate the coarse pyramid for chunks that pre-date the M2.7 OnChunkPeeked changes.")
                .WithArgs(api.ChatCommands.Parsers.Int("radius"))
                .HandleWith(OnBuildCoarseCommand)
                .EndSubCommand()
                .BeginSubCommand("emitall")
                .WithDescription("M2.8 experiment: emit LOD chunks for every chunk within <chunks> Chebyshev radius regardless of the real-chunk disc. 0 = restore normal disc-cull behavior. Use with `.topohorizon dbg realover on` on the client to make real chunks render over LOD.")
                .WithArgs(api.ChatCommands.Parsers.Int("chunks"))
                .HandleWith(OnEmitAllCommand)
                .EndSubCommand()
                .BeginSubCommand("fillbase")
                .WithDescription("M3/P3: load every pre-generated chunk in <radius> from the savegame (NOT worldgen) and extract its detail-0 into the column store, so /buildpyramid has a complete level-0 base. Add 'force' to RE-extract chunks that already have detail-0 (e.g. to replace terrain-only peek captures with the savegame's trees). Run as the sole activity; progress logs every 5s.")
                .WithArgs(api.ChatCommands.Parsers.Int("radius"), api.ChatCommands.Parsers.OptionalWord("force"))
                .HandleWith(OnFillBaseCommand)
                .EndSubCommand()
                .BeginSubCommand("buildpyramid")
                .WithDescription("M3/P3: fold the clipmap node pyramid (levels 1..LodMaxNodeLevel) from detail-0 within <radius> chunks of caller. Run /fillbase first if the base is sparse. Background; progress in the log.")
                .WithArgs(api.ChatCommands.Parsers.Int("radius"))
                .HandleWith(OnBuildPyramidCommand)
                .EndSubCommand()
                .BeginSubCommand("recompress")
                .WithDescription("M3 size fix: rewrite every detail-0 column region file through the compressed codec (lossless, ~2.5-3x smaller). One-time migration; run with the server idle before /buildpyramid. Background; progress in the log.")
                .HandleWith(OnRecompressCommand)
                .EndSubCommand()
                .BeginSubCommand("m2fold")
                .WithDescription("M3 test: fold the 4 loaded chunks of the caller's level-1 node and report the resulting node (validates stitch+fold in-game).")
                .HandleWith(OnM2FoldCommand)
                .EndSubCommand();
        }

        private TextCommandResult OnEmitAllCommand(TextCommandCallingArgs args)
        {
            int n = Math.Max(0, (int)args[0]);
            int prior = config.LodTestEmitAllRadius;
            config.LodTestEmitAllRadius = n;
            string msg = n == 0
                ? $"[TopoHorizon] emitall disabled (was {prior}) -- normal disc-cull restored"
                : $"[TopoHorizon] emitall = {n} chunks ({n * 32} blocks); LOD will stream for ALL chunks within that radius";
            sapi.Logger.Notification(msg);
            if (args.Caller?.Player is IServerPlayer caller)
            {
                caller.SendMessage(0, msg, EnumChatType.CommandSuccess);
            }
            return TextCommandResult.Success(msg);
        }

        private void OnSaveGameLoaded()
        {
            string baseDir = sapi.GetOrCreateDataPath(
                Path.Combine("topo-horizon", sapi.WorldManager.SaveGame.SavegameIdentifier));
            lodFilePath = Path.Combine(baseDir, "summary.lod");
            columnStore.Init(Path.Combine(baseDir, "columns"));  // M2.5a region files
            coarseCache.Init(Path.Combine(baseDir, "coarse"));   // M2.7 disk-persistent coarse
            nodeStore.Init(Path.Combine(baseDir, "nodes"));      // M3/P3 clipmap node pyramid (levels >= 1)
            pyramid = new LodNodePyramid(columnStore, nodeStore);

            // World box for the client's world-edge fade: the admin sets the true terrain
            // box in the SERVER config (lodWorldExtent) and we push it to every client on
            // connect, so no per-world value is baked into the shipped mod and clients need
            // no config. Unset => push nothing => fade stays off (safe on unbounded worlds).
            // (Not auto-derived from the pyramid: the built columns include a flat sea ring
            // PAST the heightmap edge, so their bounds overshoot the terrain and the fade
            // would sit beyond the coastline wall instead of hiding it.)
            var cfgExt = config.LodWorldExtent;
            if (cfgExt != null && cfgExt.Length >= 4)
            {
                clipmapWorldExtent = new double[] { cfgExt[0], cfgExt[1], cfgExt[2], cfgExt[3] };
                sapi.Logger.Notification(
                    "[TopoHorizon] world extent from server config: X[{0}..{1}] Z[{2}..{3}] blocks (pushed to clients for the world-edge fade)",
                    cfgExt[0], cfgExt[2], cfgExt[1], cfgExt[3]);
            }
            else
            {
                clipmapWorldExtent = null;
                sapi.Logger.Notification(
                    "[TopoHorizon] no lodWorldExtent in server config; world-edge fade stays off "
                    + "(set it to your world's terrain box [minX,minZ,maxX,maxZ] to enable)");
            }

            // M4: version manifest for delta sync. A brand-new world gets a fresh
            // base epoch; an existing one keeps its persisted epoch + watermark.
            clipmapBaseDir = baseDir;
            savegameId = sapi.WorldManager.SaveGame.SavegameIdentifier;
            manifest = new LodVersionManifest();
            manifest.Init(baseDir, DateTime.UtcNow.Ticks);
            sapi.Logger.Notification(
                "[TopoHorizon] clipmap manifest: baseEpoch={0}, watermark={1}",
                manifest.BaseEpoch, manifest.Watermark);

            // The summary store is the legacy M1/M2 path; the clipmap renderer never
            // reads it. Skip the ~2.3M-summary load (RAM + startup time) in clipmap.
            if (config.IsClipmap)
            {
                sapi.Logger.Notification("[TopoHorizon] clipmap: summary store not loaded (unused by the node-pyramid renderer).");
            }
            else
            {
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
        }

        private void OnGameWorldSave()
        {
            if (lodFilePath == null) return;
            // This handler IS the mod save-notify phase (TopoHorizon is the only mod
            // with a GameWorldSave hook), so its cost stalls the autosave tick directly.
            if (config.IsClipmap) { SaveClipmapAsync(); return; }

            // Legacy non-clipmap path: synchronous (the summary/coarse stores it writes
            // are small enough, and this path isn't used by the publish target).
            try
            {
                DrainDirty();
                int summaryRegions = store.Save(lodFilePath);
                columnStore.SaveAll();
                coarseCache.SaveAll();
                nodeStore.SaveAll();
                manifest?.Save();
                sapi.Logger.Notification(
                    "[TopoHorizon] Summary store: flushed {0} dirty region(s) of {1} ({2} summaries total); column store flushed ({3} chunks / {4} regions resident)",
                    summaryRegions, store.RegionCount, store.Count, columnStore.ResidentChunkCount, columnStore.ResidentRegionCount);
            }
            catch (Exception ex)
            {
                sapi.Logger.Error(
                    "[TopoHorizon] Failed to save LOD store to {0}: {1}",
                    lodFilePath, ex.Message);
            }
        }

        // Clipmap autosave: flush the LOD pyramid OFF the main tick, OFF-lock (the stores
        // snapshot dirty regions under their lock then write outside it), so a post-edit
        // save's multi-second node-region writes never freeze the server tick OR stall the
        // refold/delta pipeline. The synchronous Dispose() flush guarantees persistence on
        // /stop. Guarded so a slow flush can't overlap the next autosave. In clipmap, the
        // summary store + coarse cache + DrainDirty are dead weight (unused by the
        // node-pyramid renderer), so they're skipped entirely.
        private void SaveClipmapAsync()
        {
            if (clipmapSaveInProgress)
            {
                sapi.Logger.Notification("[TopoHorizon] world save (clipmap): previous off-thread flush still running — skipping this autosave");
                return;
            }
            clipmapSaveInProgress = true;
            System.Threading.Tasks.Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    columnStore.FlushDirtyOffLock();
                    long tCol = sw.ElapsedMilliseconds;
                    nodeStore.FlushDirtyOffLock();
                    long tNode = sw.ElapsedMilliseconds;
                    manifest?.Save();
                    long tEnd = sw.ElapsedMilliseconds;
                    sapi.Logger.Notification(
                        "[TopoHorizon] world save (clipmap, off-thread): {0}ms | col={1} node={2} manifest={3}",
                        tEnd, tCol, tNode - tCol, tEnd - tNode);
                }
                catch (Exception ex)
                {
                    sapi.Logger.Error("[TopoHorizon] clipmap off-thread save failed: {0}", ex);
                }
                finally { clipmapSaveInProgress = false; }
            });
        }

        public override void Dispose()
        {
            // Synchronous final flush so a clean shutdown (/stop) never loses edits the
            // off-thread autosave flush hasn't persisted yet: wait briefly for an
            // in-flight flush, then a blocking SaveAll (dirty resident + evicting +
            // present) + manifest. Only meaningful once a world was loaded.
            if (lodFilePath != null)
            {
                try
                {
                    int spin = 0;
                    while (clipmapSaveInProgress && spin++ < 200) System.Threading.Thread.Sleep(20);  // up to ~4s
                    columnStore.SaveAll();
                    nodeStore.SaveAll();
                    manifest?.Save();
                    sapi?.Logger?.Notification("[TopoHorizon] final LOD flush on shutdown complete");
                }
                catch (Exception ex)
                {
                    sapi?.Logger?.Error("[TopoHorizon] final flush on shutdown failed: {0}", ex.Message);
                }
            }
            base.Dispose();
        }

        private void OnChunkDirty(Vec3i chunkCoord, IWorldChunk chunk, EnumChunkDirtyReason reason)
        {
            // Clipmap captures edits via DidPlaceBlock/DidBreakBlock and never uses the
            // summary store, so feeding dirtyColumns here is dead weight that grows
            // unbounded (nothing drains it in clipmap) — skip entirely.
            if (config.IsClipmap) return;
            dirtyColumns.Add((chunkCoord.X, chunkCoord.Z));
            // M2.10: a real EDIT (not a load/gen, which the peek/load paths
            // already cover) makes the column's detail-0 LOD stale. Mark it with
            // the edit time so DrainDetailDirty re-extracts the live chunk once
            // edits settle. Gate on a player being online so the headless pregen
            // (which fires ChunkDirty per generated column) doesn't queue work.
            // Non-clipmap streaming path only. Clipmap captures edits via the
            // DidPlaceBlock/DidBreakBlock events instead (ChunkDirty/MarkedDirty also
            // fires for ambient activity — lighting, grass, climate, water — which
            // flooded the M4 delta path and tore down the client mesh set every frame).
            if (reason == EnumChunkDirtyReason.MarkedDirty && playerColumnStates.Count > 0)
                detailDirty[(chunkCoord.X, chunkCoord.Z)] = sapi.World.ElapsedMilliseconds;
        }

        // Columns loaded from disk (generated in a prior session) do NOT fire
        // ChunkDirty, so without this they never get a summary. Inside the
        // ring-skip radius (cheb <= sent radius) Phase 5 never generates them
        // either, leaving permanent voids — the triangular wedge of missing
        // chunks seen 2026-05-28. Capture any loaded column we don't have yet;
        // DrainDirty reads it via the BlockAccessor (it's loaded) and stores it.
        private void OnChunkColumnLoaded(Vec2i chunkCoord, IWorldChunk[] chunks)
        {
            if (config.IsClipmap) return;   // summary store unused by clipmap (see OnChunkDirty)
            if (!store.TryGet(chunkCoord.X, chunkCoord.Y, out _))
                dirtyColumns.Add((chunkCoord.X, chunkCoord.Y));
        }

        private void OnDrainTick(float dt)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long t0 = sw.ElapsedMilliseconds;
            if (dirtyColumns.Count > 0) DrainDirty();
            if (detailDirty.Count > 0) DrainDetailDirty();   // M2.10: re-extract edited columns' detail-0
            long t1 = sw.ElapsedMilliseconds;
            if (dirtyForPush.Count > 0) PushDirty();
            long t2 = sw.ElapsedMilliseconds;
            if (syncJobs.Count > 0) DrainSyncJobs();
            long t3 = sw.ElapsedMilliseconds;
            if (playerColumnStates.Count > 0) PushColumns();
            long t4 = sw.ElapsedMilliseconds;
            // Diagnostic for tick-overload investigation. Only fires when the
            // drain tick exceeds the engine's 100ms budget.
            if (t4 > 100)
            {
                double tickFreq = System.Diagnostics.Stopwatch.Frequency / 1000.0;
                sapi.Logger.Notification(
                    "[TopoHorizon] drain {0}ms (dirty={1} push={2} sync={3} pushcol={4}) ext={5} | pc: pending={6} entries={7} heap={8} drain={9} proc={10} send={11} cacheHits={12} downsamples={13} storeMiss={14} loadSched={15} | step: lookup={16:F1}ms downsample={17:F1}ms msg={18:F1}ms | loader: pending={19} loaded={20}",
                    t4, t1 - t0, t2 - t1, t3 - t2, t4 - t3, pendingExtracts,
                    pcPending, pcEntries,
                    pcPhaseHeap,
                    pcPhaseDrain - pcPhaseHeap,
                    pcPhaseProc - pcPhaseDrain,
                    pcPhaseSend - pcPhaseProc,
                    pcCacheHits, pcDownsamples, pcStoreMiss, pcLoadScheduled,
                    pcTickLookup / tickFreq, pcTickDownsample / tickFreq, pcTickMsg / tickFreq,
                    columnStore.PendingLoadCount, columnStore.LoadedCount);
            }
        }

        // Refresh the coarse summary for dirty columns. M2.10: budgeted per tick
        // (was unbounded) so a bulk change or a mass chunk-load can't process
        // thousands of columns in one tick and stall the server; the remainder
        // carries to the next tick.
        private void DrainDirty()
        {
            int budget = Math.Max(1, config.LodChangeSummaryBudgetPerTick);
            List<(int, int)> done = null;
            foreach (var key in dirtyColumns)
            {
                if (budget-- <= 0) break;
                (done ??= new List<(int, int)>()).Add(key);
                if (TryComputeSummary(key.X, key.Z, out var summary))
                {
                    store.Put(key.X, key.Z, summary);
                    dirtyForPush.Add(key);
                }
            }
            if (done != null)
                foreach (var k in done) dirtyColumns.Remove(k);
        }

        // M2.10: re-extract detail-0 for columns whose blocks were EDITED, reading
        // the LIVE chunk (a peek would regenerate from worldgen and drop the
        // edit). Main-thread for safety — the live chunk is mutated by gameplay,
        // so unlike the isolated peeked columns it can't be walked off-thread.
        // Debounced (LodChangeSettleMs, so an in-progress build settles first)
        // and budgeted (LodChangeRecaptureBudgetPerTick, so bulk edits catch up
        // over several ticks). Reuses the peek path's store/pyramid/push steps.
        private void DrainDetailDirty()
        {
            long now = sapi.World.ElapsedMilliseconds;
            long settle = config.LodChangeSettleMs;
            int budget = Math.Max(1, config.LodChangeRecaptureBudgetPerTick);
            List<(int, int)> done = null;
            foreach (var kv in detailDirty)
            {
                if (budget <= 0) break;
                if (now - kv.Value < settle) continue;   // still being edited
                (done ??= new List<(int, int)>()).Add(kv.Key);
                budget--;
                int cx = kv.Key.X, cz = kv.Key.Z;
                var column = GetLoadedColumn(cx, cz);
                if (column == null) continue;             // unloaded -> can't read live; drop
                var grid = LodColumnExtractor.Extract(column, cx, cz);
                columnStore.SchedulePut(cx, cz, grid);
                coarseCache.Invalidate(cx, cz);
                for (int d = 1; d <= LodDetailLevels.MaxDetail; d++)
                    coarseCache.Put(cx, cz, d, LodColumnDownsampler.DownsampleTo(grid, d));
                EnqueueColumnForAllInRangePlayers(cx, cz);
                RefoldEditedAncestors(cx, cz, grid);   // M3/P3: propagate the edit up the node pyramid
            }
            if (done != null)
                foreach (var k in done) detailDirty.Remove(k);
        }

        // M3/P3: after an edit re-extracts a chunk's detail-0, re-fold its
        // ancestor node chain (levels 1..maxNodeLevel) so distant LOD reflects
        // the change. Off-thread — the pyramid's stores are thread-safe and the
        // fold is pure. Commits the edited detail-0 to the pyramid base first so
        // the level-1 fold reads the fresh grid (columnStore.SchedulePut above
        // is async, so we can't rely on it being applied yet).
        private void RefoldEditedAncestors(int cx, int cz, LodColumnGrid editedGrid)
        {
            if (pyramid == null) return;
            var ng = editedGrid; int ncx = cx, ncz = cz, ml = maxNodeLevel;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    pyramid.Put(ncx, ncz, 0, ng);
                    LodPyramidBuilder.RefoldAncestors(pyramid, ncx, ncz, ml);
                }
                catch (Exception ex)
                {
                    sapi.Logger.Error("[TopoHorizon] node refold failed ({0},{1}): {2}", ncx, ncz, ex);
                }
            });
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
            // M2.5a-ii: create per-player column state. Pending population
            // happens on the next rescan (forced immediate by lastRescanMs=-1
            // below), so the player picks up everything currently in the
            // column store at their target detail in a few ticks.
            if (!playerColumnStates.ContainsKey(player.PlayerName))
                playerColumnStates[player.PlayerName] = new PlayerColumnState { Player = player };
            lastRescanMs = -1;

            if (channel == null || store.Count == 0) return;

            // Snapshot the store and queue it for batched delivery (see
            // InitialSyncBatchChunks). The KeyValuePairs reference the store's
            // existing arrays, so the snapshot is cheap; chunks generated after
            // join still reach this player via the dirtyForPush broadcast.
            var entries = new List<KeyValuePair<(int X, int Z), LodSummary>>(store.Count);
            store.CopyTo(entries);
            syncJobs.Add(new SyncJob { Player = player, Entries = entries, Next = 0 });
            sapi.Logger.Notification(
                "[TopoHorizon] Queued initial sync for {0}: {1} summaries in batches of {2}",
                player.PlayerName, entries.Count, InitialSyncBatchChunks);
        }

        private void OnPlayerDisconnect(IServerPlayer player)
        {
            playerColumnStates.Remove(player.PlayerName);
            // M4: drop clipmap sync state for the leaver.
            clipmapClients.Remove(player.PlayerUID);
            clipmapSyncJobs.RemoveAll(j => j.Player == player);
        }

        // === M4 clipmap distribution / delta sync ============================

        // Capture ONLY real player block edits. ChunkDirty/MarkedDirty also fires for
        // ambient activity (lighting/grass/climate/water) and flooded the delta path;
        // place/break is the precise "terraforming" signal. detailDirty is drained
        // (settle-debounced by LodChangeSettleMs) on the clipmap tick.
        private void OnClipmapBlockPlaced(IServerPlayer byPlayer, int oldblockId, BlockSelection sel, ItemStack withStack)
            => MarkClipmapEdit(sel);
        private void OnClipmapBlockBroken(IServerPlayer byPlayer, int oldblockId, BlockSelection sel)
            => MarkClipmapEdit(sel);
        private void MarkClipmapEdit(BlockSelection sel)
        {
            if (sel?.Position == null) return;
            int cx = sel.Position.X >> 5;   // >>5 = /32 (chunk size), floors for negatives
            int cz = sel.Position.Z >> 5;
            detailDirty[(cx, cz)] = sapi.World.ElapsedMilliseconds;
        }

        // On join: register the client, send the handshake (save id + base epoch +
        // server's store path + current watermark). The client resolves its local
        // store, then replies with a LodClipmapSyncRequest.
        private void OnClipmapPlayerNowPlaying(IServerPlayer player)
        {
            if (channel == null || manifest == null) return;
            clipmapClients.Add(player.PlayerUID);
            channel.SendPacket(new LodClipmapHandshake
            {
                SaveId = savegameId,
                BaseEpoch = manifest.BaseEpoch,
                MaxNodeLevel = maxNodeLevel,
                ServerWatermark = manifest.Watermark,
                ServerStorePath = clipmapBaseDir,
                WorldExtent = clipmapWorldExtent,
            }, player);
            sapi.Logger.Notification(
                "[TopoHorizon] clipmap handshake -> {0} (epoch {1}, watermark {2})",
                player.PlayerName, manifest.BaseEpoch, manifest.Watermark);
        }

        // Client asks for everything changed since its watermark. On a base-epoch
        // mismatch the client must re-download the base out-of-band (deltas don't
        // apply across base builds), so we just terminate its sync.
        private void OnClipmapSyncRequest(IServerPlayer player, LodClipmapSyncRequest req)
        {
            if (manifest == null || pyramid == null || channel == null) return;
            if (req.BaseEpoch != manifest.BaseEpoch)
            {
                channel.SendPacket(new LodClipmapDelta { Last = true, ServerWatermark = manifest.Watermark }, player);
                sapi.Logger.Notification(
                    "[TopoHorizon] clipmap sync {0}: base epoch mismatch (client {1} vs server {2}); client must re-download the base pyramid",
                    player.PlayerName, req.BaseEpoch, manifest.BaseEpoch);
                return;
            }
            var since = manifest.Since(req.HaveWatermark);
            long serverWatermark = manifest.Watermark;
            var job = new ClipmapSyncJob { Player = player };
            clipmapSyncJobs.Add(job);
            // Read grids + pack packets OFF the main thread (paging a region file can
            // be tens of ms); the tick drains job.Ready and sends.
            System.Threading.Tasks.Task.Run(() =>
            {
                try { BuildDeltaPackets(since, serverWatermark, job.Ready); }
                catch (Exception ex) { sapi.Logger.Error("[TopoHorizon] clipmap sync build failed: {0}", ex); }
                finally { job.Done = true; }
            });
            sapi.Logger.Notification(
                "[TopoHorizon] clipmap sync {0}: {1} changed grids since watermark {2}",
                player.PlayerName, since.Count, req.HaveWatermark);
        }

        private void OnClipmapTick(float dt)
        {
            if (detailDirty.Count > 0) DrainClipmapEdits();

            // Real-time edit deltas -> all synced clients.
            while (clipmapRealtime.TryDequeue(out var pkt))
                channel.BroadcastPacket(pkt);

            // Connect-time catch-up: drain a bounded number of ready packets/tick.
            if (clipmapSyncJobs.Count > 0)
            {
                int budget = ClipmapSyncPacketsPerTick;
                for (int i = clipmapSyncJobs.Count - 1; i >= 0; i--)
                {
                    var job = clipmapSyncJobs[i];
                    while (budget > 0 && job.Ready.TryDequeue(out var pkt))
                    {
                        channel.SendPacket(pkt, job.Player);
                        budget--;
                    }
                    if (job.Done && job.Ready.IsEmpty) clipmapSyncJobs.RemoveAt(i);
                }
            }
        }

        // Re-extract edited chunks' detail-0 from the LIVE chunk (mirrors
        // DrainDetailDirty, minus the legacy summary/coarse push), then refold +
        // version + push. Debounced (settle) and budgeted so bulk edits catch up
        // over several ticks.
        private void DrainClipmapEdits()
        {
            long now = sapi.World.ElapsedMilliseconds;
            long settle = config.LodChangeSettleMs;
            int budget = Math.Max(1, config.LodChangeRecaptureBudgetPerTick);
            List<(int, int)> done = null;
            foreach (var kv in detailDirty)
            {
                if (budget <= 0) break;
                if (now - kv.Value < settle) continue;   // still being edited
                (done ??= new List<(int, int)>()).Add(kv.Key);
                budget--;
                int cx = kv.Key.X, cz = kv.Key.Z;
                var column = GetLoadedColumn(cx, cz);
                if (column == null) continue;             // unloaded -> can't read live; drop
                var grid = LodColumnExtractor.Extract(column, cx, cz);
                RefoldEditedAncestorsClipmap(cx, cz, grid);
            }
            if (done != null)
                foreach (var k in done) detailDirty.Remove(k);
        }

        // Commit the edited detail-0, refold its ancestor chain, stamp the affected
        // grids at one new version, and enqueue a real-time delta carrying those
        // grids. Off-thread (the pyramid stores are thread-safe; the fold is pure).
        private void RefoldEditedAncestorsClipmap(int cx, int cz, LodColumnGrid editedGrid)
        {
            if (pyramid == null || manifest == null) return;
            var ng = editedGrid; int ncx = cx, ncz = cz, ml = maxNodeLevel;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    pyramid.Put(ncx, ncz, 0, ng);
                    // Change-detection: only the levels whose aggregate actually changed
                    // are re-Put (and thus dirtied); RefoldAncestors returns the highest
                    // such level. Stamp + broadcast ONLY those — so the manifest doesn't
                    // version-churn unchanged coarse regions and clients don't re-fetch
                    // grids that didn't change.
                    int hi = LodPyramidBuilder.RefoldAncestors(pyramid, ncx, ncz, ml);

                    long v = manifest.NextVersion();
                    var delta = new LodClipmapDelta { Last = true, ServerWatermark = v };
                    StampAndAdd(delta, 0, ncx, ncz, v);          // level 0 (the chunk) always changed
                    for (int L = 1; L <= hi; L++)                // changed ancestor nodes only
                        StampAndAdd(delta, L, ncx >> L, ncz >> L, v);
                    if (delta.Grids.Count > 0) clipmapRealtime.Enqueue(delta);
                }
                catch (Exception ex)
                {
                    sapi.Logger.Error("[TopoHorizon] clipmap refold failed ({0},{1}): {2}", ncx, ncz, ex);
                }
            });
        }

        // Stamp grid (level,x,z) at version v and, if it still exists (a refold can
        // invalidate an all-air node), append it to the delta. NOTE: a node that
        // became all-air is stamped but not re-sent, so the client keeps it until a
        // rebuild — see doc/planning.lod-distribution-sync.md §9.
        private void StampAndAdd(LodClipmapDelta delta, int level, int x, int z, long v)
        {
            manifest.Stamp(level, x, z, v);
            if (pyramid.TryGet(x, z, level, out var g) && g != null)
                delta.Grids.Add(LodColumnGridMsg.From(x, z, g));
        }

        // Read each changed grid and pack into <1MB delta packets (off-thread).
        private void BuildDeltaPackets(List<(int Level, int X, int Z, long Version)> grids,
                                       long serverWatermark,
                                       System.Collections.Concurrent.ConcurrentQueue<LodClipmapDelta> outq)
        {
            var cur = new LodClipmapDelta { ServerWatermark = serverWatermark };
            int curBytes = 0;
            foreach (var g in grids)
            {
                if (!pyramid.TryGet(g.X, g.Z, g.Level, out var grid) || grid == null) continue;
                var msg = LodColumnGridMsg.From(g.X, g.Z, grid);
                int est = EstimateMsgBytes(msg);
                if (cur.Grids.Count > 0 && curBytes + est > ClipmapDeltaMaxBytes)
                {
                    outq.Enqueue(cur);
                    cur = new LodClipmapDelta { ServerWatermark = serverWatermark };
                    curBytes = 0;
                }
                cur.Grids.Add(msg);
                curBytes += est;
            }
            cur.Last = true;
            outq.Enqueue(cur);   // always send a Last packet (possibly empty) so the client advances its watermark
        }

        // M2.5a-ii: one batch per player per drain tick (10/sec). For each
        // player with Pending entries, scan to find the nearest in Chebyshev
        // distance, downsample its stored detail-0 grid to the per-distance
        // target level, and accumulate into a LodColumnBatch until either the
        // size budget or pending set is exhausted.
        private readonly List<((int X, int Z) Key, int Dist)> _columnScratch = new();
        private readonly List<(int X, int Z)> _staleInDisc = new();
        // M2.5b diagnostics: per-phase wall-clock and per-step counters across
        // each PushColumns call, surfaced when the outer drain tick exceeds
        // its budget. Lets us tell heap iteration apart from columnStore
        // paging apart from downsample apart from serialize.
        private long pcPhaseHeap, pcPhaseDrain, pcPhaseProc, pcPhaseSend;
        private int pcPending, pcEntries, pcCacheHits, pcStoreMiss, pcDownsamples, pcLoadScheduled;
        // Per-entry-step accumulated cost (Stopwatch ticks; divide by Stopwatch.Frequency / 1000 for ms).
        private long pcTickLookup, pcTickDownsample, pcTickMsg;
        // Bounded max-heap keyed by negative distance — see PushColumns.
        // Reused across drain ticks to avoid per-tick allocation of a 100-slot
        // heap. .NET PriorityQueue<TElement, TPriority>.
        private readonly System.Collections.Generic.PriorityQueue<(int X, int Z), int> _topK = new();
        private void PushColumns()
        {
            foreach (var st in playerColumnStates.Values)
            {
                if (st.Player.ConnectionState == EnumClientState.Offline) continue;
                if (st.Pending.Count == 0) continue;
                if (st.Player.Entity == null) continue;

                int pcx = (int)Math.Floor(st.Player.Entity.Pos.X / 32.0);
                int pcz = (int)Math.Floor(st.Player.Entity.Pos.Z / 32.0);

                // Find the K nearest pending entries via a max-heap of size K
                // rather than sorting the whole set. With ~130k Pending entries
                // after a fresh-world rescan, the full sort was the main cost
                // of the server-overload spikes (22 ms/tick alone). Heap is
                // O(n log K) = ~5 ms for K=100, n=130k. Stale-in-disc entries
                // are pulled out in the same pass.
                //
                // PriorityQueue is a min-heap; we want to keep the K smallest
                // distances. Trick: priority = -distance. Then the heap's top
                // (smallest priority value = most-negative = largest distance)
                // is the one we evict when a closer chunk comes along.
                _staleInDisc.Clear();
                IServerPlayer isp = st.Player;
                int seam = SeamRadiusChunks(isp);   // M2.11: detail ramp is seam-relative
                _topK.Clear();
                int K = MaxColumnBatchGrids;
                var swPc = System.Diagnostics.Stopwatch.StartNew();
                pcPending = st.Pending.Count;
                pcCacheHits = 0;
                pcStoreMiss = 0;
                pcDownsamples = 0;
                foreach (var c in st.Pending)
                {
                    int dx = c.X - pcx, dz = c.Z - pcz;
                    if (IsInsideVoxelDisc(isp, dx, dz))
                    {
                        _staleInDisc.Add(c);
                        continue;
                    }
                    int d = Math.Max(Math.Abs(dx), Math.Abs(dz));
                    if (_topK.Count < K)
                    {
                        _topK.Enqueue(c, -d);
                    }
                    else
                    {
                        _topK.TryPeek(out _, out int negMaxDist);
                        if (d < -negMaxDist) _topK.DequeueEnqueue(c, -d);
                    }
                }
                foreach (var c in _staleInDisc) st.Pending.Remove(c);
                _staleInDisc.Clear();
                pcPhaseHeap = swPc.ElapsedMilliseconds;

                // Drain the heap into a list ordered by distance ascending.
                // Heap dequeues lowest priority first (= most-negative = largest
                // distance), so we reverse after collecting.
                _columnScratch.Clear();
                while (_topK.TryDequeue(out var heapKey, out var negDist))
                    _columnScratch.Add((heapKey, -negDist));
                _columnScratch.Reverse();
                pcPhaseDrain = swPc.ElapsedMilliseconds;

                var batch = new LodColumnBatch();
                int estBytes = 64;  // batch envelope
                int dropped = 0;

                pcTickLookup = 0;
                pcTickDownsample = 0;
                pcTickMsg = 0;
                pcLoadScheduled = 0;

                for (int i = 0; i < _columnScratch.Count; i++)
                {
                    var entry = _columnScratch[i];
                    var key = entry.Key;
                    int detail = LodDetailLevels.DetailForDistance(entry.Dist, seam, detailRingChunks);

                    // Cache-first: if the target detail is already cached, we
                    // never need to touch columnStore (which can page from
                    // disk under LRU). Major win during steady-state pushes
                    // when the same chunks recur across detail transitions.
                    //
                    // M2.8: coarseCache lookup is now non-blocking. If the
                    // chunk's coarse region isn't resident but IS on disk
                    // (Has() == true), schedule an async load and leave the
                    // chunk in Pending for retry next tick. Mirrors the
                    // columnStore.TryGetIfResident+ScheduleLoad path that
                    // already worked. The previous synchronous TryGet was
                    // the dominant cost of 100-300 ms drain spikes during
                    // initial sync (server-main.log: step: lookup=N ms per
                    // 100-chunk batch).
                    LodColumnGrid coarse = null;
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (detail > 0 && coarseCache.TryGetIfResident(key.X, key.Z, detail, out var cached))
                    {
                        coarse = cached;
                        pcCacheHits++;
                        pcTickLookup += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    }
                    else if (detail > 0 && coarseCache.Has(key.X, key.Z, detail))
                    {
                        // Coarse cache HAS it on disk but the region isn't
                        // resident. Schedule async load, leave in Pending,
                        // retry on a future tick once the region is hot.
                        coarseCache.ScheduleLoad(key.X, key.Z);
                        pcLoadScheduled++;
                        pcTickLookup += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                        continue;
                    }
                    else if (columnStore.TryGetIfResident(key.X, key.Z, out var grid))
                    {
                        pcTickLookup += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                        if (detail <= grid.DetailLevel)
                        {
                            coarse = grid;
                        }
                        else
                        {
                            // M2.8: schedule downsample on a background worker
                            // instead of running it inline. Sync downsample at
                            // ~5 ms/chunk was producing 400-500 ms drain spikes
                            // during walking (server-main.log: step:
                            // downsample=475ms per 100-chunk batch). Dedup via
                            // pushDownsampleInFlight so we don't queue the
                            // same (cx, cz, detail) twice while waiting.
                            int cxc = key.X, czc = key.Z, dc = detail;
                            bool kick = false;
                            lock (pushDownsampleLock)
                            {
                                if (pushDownsampleInFlight.Add((cxc, czc, dc))) kick = true;
                            }
                            if (kick)
                            {
                                Interlocked.Increment(ref pendingPushDownsamples);
                                System.Threading.Tasks.Task.Run(() =>
                                {
                                    try
                                    {
                                        var ds = LodColumnDownsampler.DownsampleTo(grid, dc);
                                        coarseCache.Put(cxc, czc, dc, ds);
                                    }
                                    catch (Exception ex)
                                    {
                                        sapi.Logger.Error(
                                            "[TopoHorizon] async downsample failed for ({0},{1},d{2}): {3}",
                                            cxc, czc, dc, ex);
                                    }
                                    finally
                                    {
                                        lock (pushDownsampleLock)
                                            pushDownsampleInFlight.Remove((cxc, czc, dc));
                                        Interlocked.Decrement(ref pendingPushDownsamples);
                                    }
                                });
                            }
                            pcLoadScheduled++;
                            // Leave key in Pending so it gets retried next tick
                            // (by which time the coarse cache has the entry).
                            continue;
                        }
                    }
                    else
                    {
                        pcTickLookup += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                        // Region not resident. If the chunk was actually
                        // stored (Has() == true), schedule a background load
                        // and leave the entry in Pending for a future tick.
                        // If !Has, the chunk just isn't here at all — drop.
                        if (columnStore.Has(key.X, key.Z))
                        {
                            columnStore.ScheduleLoad(key.X, key.Z);
                            pcLoadScheduled++;
                            // Leave key in Pending so it gets retried after the
                            // region loads. No batch addition this tick.
                            continue;
                        }
                        pcStoreMiss++;
                        st.Pending.Remove(key);
                        dropped++;
                        continue;
                    }

                    long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                    var msg = LodColumnGridMsg.From(key.X, key.Z, coarse);
                    int sz = EstimateMsgBytes(msg);
                    pcTickMsg += System.Diagnostics.Stopwatch.GetTimestamp() - t2;

                    if (batch.Grids.Count > 0 && estBytes + sz > MaxColumnBatchBytes) break;
                    batch.Grids.Add(msg);
                    estBytes += sz;
                    st.SentDetail[key] = (byte)coarse.DetailLevel;
                    st.Pending.Remove(key);
                    if (batch.Grids.Count >= MaxColumnBatchGrids) break;
                }
                _columnScratch.Clear();
                pcPhaseProc = swPc.ElapsedMilliseconds;

                if (batch.Grids.Count > 0)
                    channel.SendPacket(batch, st.Player);
                pcPhaseSend = swPc.ElapsedMilliseconds;
                pcEntries = batch.Grids.Count;
                if (dropped > 0)
                    sapi.Logger.Warning(
                        "[TopoHorizon] PushColumns: dropped {0} stale pending entries for {1}",
                        dropped, st.Player.PlayerName);
            }
        }

        // Rough upper bound on protobuf-serialized size of a column-grid
        // message. Fixed header + 4 B per ColumnStart int + 12 B per segment
        // (BlockId + PackedY + PackedLight as varint-ish 4 B each). Overestimates
        // a touch, which is what we want for a packet cap.
        private static int EstimateMsgBytes(LodColumnGridMsg m)
        {
            int columnStart = (m.ColumnStart?.Length ?? 0) * 4;
            int segments = (m.SegBlockId?.Length ?? 0) * 12;
            return 32 + columnStart + segments;
        }

        // Send one bounded batch per active sync job per tick until drained.
        private void DrainSyncJobs()
        {
            for (int i = syncJobs.Count - 1; i >= 0; i--)
            {
                var job = syncJobs[i];
                if (job.Player.ConnectionState == EnumClientState.Offline)
                {
                    syncJobs.RemoveAt(i);
                    continue;
                }

                int count = Math.Min(InitialSyncBatchChunks, job.Entries.Count - job.Next);
                var slice = job.Entries.GetRange(job.Next, count);
                channel.SendPacket(LodSummaryBatch.FromSummaries(slice, count), job.Player);
                job.Next += count;

                if (job.Next >= job.Entries.Count)
                {
                    sapi.Logger.Notification(
                        "[TopoHorizon] Initial sync complete for {0}: {1} summaries",
                        job.Player.PlayerName, job.Entries.Count);
                    syncJobs.RemoveAt(i);
                }
            }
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

        // --- Phase 5: on-demand LOD-ring chunk gen ---------------------------

        /// <summary>
        /// Every tick: maybe rescan the ring (cheap when time hasn't elapsed),
        /// then pop up to `genBudgetPerTick` nearest candidates and issue a
        /// `PeekChunkColumn(Terrain)` for each. The peek callback (main
        /// thread, see ServerSystemSupplyChunks.cs:1253) captures the summary
        /// straight from the returned chunks[] array, puts into the store, and
        /// adds to dirtyForPush — the existing drain tick broadcasts to
        /// connected clients.
        /// </summary>
        private void OnLodGenTick(float dt)
        {
            long now = sapi.World.ElapsedMilliseconds;
            int playerCount = CountConnectedPlayers();
            if (playerCount == 0) return;

            // Recover stuck peeks whose callback never fired (see
            // InFlightTimeoutMs). Removing them here lets the rescan below
            // re-queue any that are still inside a player's ring.
            if (lodInFlight.Count > 0)
            {
                long cutoff = now - InFlightTimeoutMs;
                staleInFlight.Clear();
                foreach (var kv in lodInFlight)
                    if (kv.Value < cutoff) staleInFlight.Add(kv.Key);
                foreach (var key in staleInFlight) lodInFlight.Remove(key);
                if (staleInFlight.Count > 0)
                    sapi.Logger.Notification(
                        "[TopoHorizon] timed out {0} stuck in-flight peeks; will re-queue", staleInFlight.Count);
            }

            if (lastRescanMs < 0 || now - lastRescanMs >= rescanIntervalMs)
            {
                RescanRingForAllPlayers();
                lastRescanMs = now;
            }

            int issued = 0;
            while (issued < genBudgetPerTick && lodCandidates.Count > 0 && lodInFlight.Count < MaxInFlightPeeks)
            {
                if (!TryPopNearestCandidate(out var coord)) break;
                IssuePeek(coord.X, coord.Z);
                issued++;
            }
        }

        private int CountConnectedPlayers()
        {
            int n = 0;
            foreach (var p in sapi.World.AllOnlinePlayers)
            {
                if (p.Entity != null) n++;
            }
            return n;
        }

        private void RescanRingForAllPlayers()
        {
            int added = 0;
            foreach (var p in sapi.World.AllOnlinePlayers)
            {
                if (p.Entity == null) continue;

                // Gate the ring on where THIS player's real chunks actually
                // end (CurrentChunkSentRadius), not the server's configured
                // MaxChunkRadius. When a player's view distance is below
                // MaxChunkRadius (e.g. MaxChunkRadius=48 but the client only
                // pulls ~32 rings), real chunks stop well short of the config
                // max, leaving a band with neither real chunks nor LOD
                // summaries (the medium-distance void, 2026-05-28).
                //
                // The skip must be CIRCULAR (Euclidean), not a Chebyshev
                // square: VS culls/renders real chunks by squared distance
                // (FrustumCulling.ViewDistanceSq = vd*vd + 400), so real
                // coverage is a disc of radius = view distance. A square skip
                // (cheb <= R) left the square's corners — cheb <= R but
                // Euclidean > R — uncovered by real chunks AND ungenerated,
                // producing the diagonal NW/NE triangular voids. Skip the
                // disc instead; overlap inward one ring so LOD data exists
                // right at the seam (hidden under real chunks by the client
                // depth bias + near cutoff).
                // Re-read each rescan (NOT cached at connect): CurrentChunkSentRadius
                // tracks the player's live view distance, so a mid-session change
                // retunes the ring within one rescan interval.
                int sentRadius = (p as IServerPlayer)?.CurrentChunkSentRadius ?? 0;
                if (sentRadius <= 0) continue;  // chunks still streaming; catch it next rescan
                int maxR = Math.Max(sentRadius - 1, 1);
                long maxRSq = (long)maxR * maxR;
                int seam = SeamRadiusChunks(p as IServerPlayer);   // M2.11: detail ramp is seam-relative

                int pcx = (int)Math.Floor(p.Entity.Pos.X / 32.0);
                int pcz = (int)Math.Floor(p.Entity.Pos.Z / 32.0);

                PlayerColumnState st = null;
                if (p is IServerPlayer sp)
                    playerColumnStates.TryGetValue(sp.PlayerName, out st);

                for (int dz = -lodChunkRadius; dz <= lodChunkRadius; dz++)
                {
                    for (int dx = -lodChunkRadius; dx <= lodChunkRadius; dx++)
                    {
                        if ((long)dx * dx + (long)dz * dz <= maxRSq) continue;  // real chunks (circular) cover these

                        var key = (pcx + dx, pcz + dz);
                        // M2.5a: gate on the column store (the voxel source of
                        // truth) so the ring regenerates column grids, not just
                        // M1 summaries. Existing summary-only chunks re-peek to
                        // gain a column grid (a one-time refill).
                        if (columnStore.Has(key.Item1, key.Item2))
                        {
                            // M2.5a-ii: stored — enqueue for this player if the
                            // target detail (by current distance) doesn't match
                            // what we've already sent. Catches initial sync,
                            // mid-session detail refinement on approach, and
                            // coarsening on retreat.
                            // The outer continue uses the WIDER M1 disc skip
                            // (sentRadius-1, with overlap for the fade band);
                            // for M2 streaming we use the tighter cull-matching
                            // boundary (sentRadius, no overlap) so we don't
                            // loop chunks rescan-adds → PushColumns-drops.
                            if (st != null
                                && !IsInsideVoxelDisc(p as IServerPlayer, dx, dz))
                            {
                                int cheb = Math.Max(Math.Abs(dx), Math.Abs(dz));
                                int target = LodDetailLevels.DetailForDistance(cheb, seam, detailRingChunks);
                                if (!st.SentDetail.TryGetValue(key, out var cur) || cur != (byte)target)
                                    TryAddPending(st, key);
                            }
                            continue;
                        }
                        if (lodInFlight.ContainsKey(key)) continue;
                        if (lodCandidates.Add(key)) added++;
                    }
                }

                sapi.Logger.Notification(
                    "[TopoHorizon] rescan {0}: chunkSentRadius={1}, LOD ring from chunk {2}",
                    p.PlayerName, sentRadius, maxR + 1);
            }
            if (added > 0)
            {
                sapi.Logger.Notification(
                    "[TopoHorizon] LOD ring rescan: +{0} candidates (queue now {1}, in-flight {2})",
                    added, lodCandidates.Count, lodInFlight.Count);
            }
            // M2.9: surface bounded-Pending drops so a backlog at the cap is
            // visible rather than silent. They re-add on a later rescan once
            // the player's Pending drains below LodMaxPendingPerPlayer.
            if (pendingCapDrops > 0)
            {
                sapi.Logger.Notification(
                    "[TopoHorizon] Pending cap ({0}) hit: dropped {1} adds since last rescan (will re-add as backlog drains)",
                    maxPendingPerPlayer, pendingCapDrops);
                pendingCapDrops = 0;
            }
        }

        /// <summary>
        /// O(n) scan over all candidates to find the one with smallest
        /// chunk-Chebyshev distance to any connected player. Removes and
        /// returns it. For up to 200k candidates and a 100 ms tick this is
        /// trivial CPU; refine later if needed.
        /// </summary>
        private bool TryPopNearestCandidate(out (int X, int Z) coord)
        {
            coord = default;
            if (lodCandidates.Count == 0) return false;

            // Snapshot player chunk coords once (avoid per-candidate dereference)
            var players = sapi.World.AllOnlinePlayers;
            int playerCount = 0;
            Span<int> playerCx = stackalloc int[16];
            Span<int> playerCz = stackalloc int[16];
            foreach (var p in players)
            {
                if (p.Entity == null) continue;
                if (playerCount >= 16) break;
                playerCx[playerCount] = (int)Math.Floor(p.Entity.Pos.X / 32.0);
                playerCz[playerCount] = (int)Math.Floor(p.Entity.Pos.Z / 32.0);
                playerCount++;
            }
            if (playerCount == 0) return false;

            int bestDist = int.MaxValue;
            (int X, int Z) best = default;
            bool found = false;
            foreach (var c in lodCandidates)
            {
                int minDist = int.MaxValue;
                for (int i = 0; i < playerCount; i++)
                {
                    int d = Math.Max(Math.Abs(c.X - playerCx[i]), Math.Abs(c.Z - playerCz[i]));
                    if (d < minDist) minDist = d;
                }
                if (minDist < bestDist)
                {
                    bestDist = minDist;
                    best = c;
                    found = true;
                }
            }
            if (!found) return false;
            lodCandidates.Remove(best);
            coord = best;
            return true;
        }

        private void IssuePeek(int cx, int cz)
        {
            lodInFlight[(cx, cz)] = sapi.World.ElapsedMilliseconds;
            var options = new ChunkPeekOptions
            {
                // M2.9: configurable via HorizonConfig.LodPeekPass (default
                // Terrain). Terrain keeps surface block layers (GenBlockLayers
                // is pass 1) so LOD is coloured, skips the Vegetation pass
                // (pass 3) whose tree/forest-floor + fruit-patch generators
                // NRE on null climate / block entities during a peek (see
                // doc/notes.vegetation-peek-nre.md), and is ~2-3x cheaper.
                // Trade-off: no trees → ~tree-height "sky-band" at the disc
                // edge (largely hidden by LodNearCutoffBlocks). Flip to
                // Vegetation to restore the canopy silhouette (re-incurs the
                // NRE + cost). TerrainFeatures (pass 2) adds only underground
                // features LOD can't see.
                UntilPass = lodPeekPass,
                OnGenerated = chunks => OnChunkPeeked(cx, cz, chunks)
            };
            sapi.WorldManager.PeekChunkColumn(cx, cz, options);
        }

        private void OnChunkPeeked(int cx, int cz, Dictionary<Vec2i, IServerChunk[]> chunksByCoord)
        {
            lodInFlight.Remove((cx, cz));

            // PeekChunkArea generates a square area; for UntilPass=Terrain
            // the area is 1x1 (verified in PeekChunkAreaLocking decompile).
            // Extract our requested column from the returned dict.
            if (chunksByCoord == null) return;
            if (!chunksByCoord.TryGetValue(new Vec2i(cx, cz), out var column)) return;
            if (column == null || column.Length == 0) return;

            if (TryComputeSummaryFromChunks(cx, cz, column, out var summary))
            {
                store.Put(cx, cz, summary);
                // Push immediately via dirtyForPush; the next OnDrainTick
                // broadcasts the batch to all connected clients.
                dirtyForPush.Add((cx, cz));
            }

            // M2.5b: extract OFF the main thread. The extractor is read-only
            // over the peeked chunk-column array — VS doesn't touch peeked
            // chunks once the OnGenerated callback returns, so concurrent
            // access is safe. Write-back (columnStore.Put, cache invalidate,
            // EnqueueColumnForAllInRangePlayers) must hop back to the main
            // thread because those structures are not thread-safe.
            // Saves the ~6 ms main-thread cost per peek (140 ms/sec at
            // saturated 23 peeks/sec rate during refill).
            var capturedColumn = column;
            int capturedCx = cx, capturedCz = cz;
            int inFlight = Interlocked.Increment(ref pendingExtracts);
            if (inFlight >= ExtractAlarmThreshold)
            {
                long now = sapi.World.ElapsedMilliseconds;
                if (now - extractAlarmLastFiredMs >= ExtractAlarmCooldownMs)
                {
                    extractAlarmLastFiredMs = now;
                    sapi.Logger.Warning(
                        "[TopoHorizon] pendingExtracts={0} crossed threshold ({1}). Off-thread worker is behind the peek rate — investigate extract cost or peek budget.",
                        inFlight, ExtractAlarmThreshold);
                }
            }
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var grid = LodColumnExtractor.Extract(capturedColumn, capturedCx, capturedCz);
                    // The expensive part (region merge + possible region
                    // load on disk) runs on the LodColumnStore worker via
                    // SchedulePut — safe to invoke from this worker
                    // thread, and Has() reflects the put synchronously.
                    columnStore.SchedulePut(capturedCx, capturedCz, grid);
                    // M2.7: drop any prior coarse-cache entries for this
                    // chunk, then pre-compute the entire detail pyramid and
                    // persist each level. After this writeback completes,
                    // any future PushColumns hit for any detail level reads
                    // straight from the cache — no on-demand downsample,
                    // no detail-0 region paging. ~5-10 ms per peek, off the
                    // main thread.
                    coarseCache.Invalidate(capturedCx, capturedCz);
                    for (int d = 1; d <= LodDetailLevels.MaxDetail; d++)
                    {
                        var coarse = LodColumnDownsampler.DownsampleTo(grid, d);
                        coarseCache.Put(capturedCx, capturedCz, d, coarse);
                    }
                    // EnqueueColumnForAllInRangePlayers touches
                    // playerColumnStates + st.Pending which are owned by the
                    // main thread (read by PushColumns each tick), so it has
                    // to hop back. This is the only main-thread step now —
                    // pure dictionary inserts, no disk.
                    sapi.Event.EnqueueMainThreadTask(() =>
                    {
                        EnqueueColumnForAllInRangePlayers(capturedCx, capturedCz);
                        Interlocked.Decrement(ref pendingExtracts);
                    }, "topohorizon-extract-enqueue");
                }
                catch (Exception ex)
                {
                    sapi.Logger.Error(
                        "[TopoHorizon] off-thread extract failed for ({0},{1}): {2}",
                        capturedCx, capturedCz, ex);
                    Interlocked.Decrement(ref pendingExtracts);
                }
            });
        }
        private int pendingExtracts;
        public int PendingExtractCount => pendingExtracts;

        // M2.8 async coarse downsamples scheduled from PushColumns when the
        // chunk has detail-0 in columnStore but the target detail isn't yet
        // in coarseCache. Dedup on (cx, cz, detail) so a chunk waiting on a
        // downsample doesn't get re-queued every tick.
        private int pendingPushDownsamples;
        public int PendingPushDownsampleCount => pendingPushDownsamples;
        private readonly object pushDownsampleLock = new();
        private readonly HashSet<(int CX, int CZ, int Detail)> pushDownsampleInFlight = new();
        // High-water alarm: warn once when pendingExtracts crosses the
        // threshold for the first time after a cooldown. Steady-state in
        // healthy operation is 0-1; ≥ 100 means the off-thread worker pool
        // is well behind the peek rate and something's wrong.
        private const int ExtractAlarmThreshold = 100;
        private const long ExtractAlarmCooldownMs = 60_000;
        private long extractAlarmLastFiredMs = long.MinValue;

        private void EnqueueColumnForAllInRangePlayers(int cx, int cz)
        {
            if (playerColumnStates.Count == 0) return;
            foreach (var p in sapi.World.AllOnlinePlayers)
            {
                if (p.Entity == null) continue;
                int pcx = (int)Math.Floor(p.Entity.Pos.X / 32.0);
                int pcz = (int)Math.Floor(p.Entity.Pos.Z / 32.0);
                int cheb = Math.Max(Math.Abs(cx - pcx), Math.Abs(cz - pcz));
                if (cheb > lodChunkRadius) continue;
                if (IsInsideVoxelDisc(p as IServerPlayer, cx - pcx, cz - pcz)) continue;
                if (playerColumnStates.TryGetValue(p.PlayerName, out var st))
                    TryAddPending(st, (cx, cz));
            }
        }

        // Server-side equivalent of the voxel renderer's near-cutoff disc:
        // Euclidean radius, NO overlap. Used for the M2 streaming paths
        // (rescan enqueue, peek-completion enqueue, push-time drop) so we
        // don't send chunks the renderer would cull anyway.
        //
        // **Effective radius = max(sentRadius, desired-in-chunks)**. During
        // the join window CurrentChunkSentRadius is briefly 1, 2, 3 before
        // climbing to its target value. A disc check at that moment misses
        // everything (sentRadius² = 1, 4, 9), and any chunk peek/enqueue that
        // races the join leaks into Pending with NO further protection — the
        // chunks reach the client store and persist (no LRU yet). Observed
        // via /lodstat as exactly-full-perimeter counts at every cheb level.
        // DesiredViewDistance is set client → server at connect and stays
        // stable, so it's the reliable bound even while sentRadius spools up.
        //
        // When both are unknown, return true (= "inside disc, don't enqueue")
        // — better to delay enqueue by a tick than to ship inner chunks.
        //
        // The M1 peek disc-skip (the rescan's outer continue) stays wider
        // — sentRadius-1 with overlap — because M1's fade band needs LOD
        // summaries inside the seam to interpolate.
        private bool IsInsideVoxelDisc(IServerPlayer p, int dx, int dz)
        {
            if (p == null) return true;
            // M2.8 experiment: when LodTestEmitAllRadius > 0, override the disc
            // cull for chunks within that Chebyshev distance. Emits LOD even
            // inside the disc so we can see what the LOD-only horizon looks
            // like under real chunks.
            int emitAllR = config?.LodTestEmitAllRadius ?? 0;
            if (emitAllR > 0)
            {
                int cheb = Math.Max(Math.Abs(dx), Math.Abs(dz));
                if (cheb <= emitAllR) return false;  // don't skip
            }
            int sentRadius = p.CurrentChunkSentRadius;
            if (sentRadius <= 0) return true;
            // On the server side, LastApprovedViewDistance's getter returns
            // the WorldData.Viewdistance field — the value that actually
            // drives chunk-sending in ServerSystemSendChunks (`val =
            // ceil(client.WorldData.Viewdistance / 32)`). Since real chunks
            // ARE streaming to the player, that field is non-zero, so this
            // is the reliable view-distance signal. DesiredViewDistance is
            // a separate auto-property that is only written on explicit
            // mode-change packets and stays at 0 in normal join flows —
            // checking it here blocks all M2 streaming forever (observed
            // 2026-05-31, store=0 after fix). Take the max with sentRadius
            // (converted to blocks) so a stale sentRadius=1 doesn't shrink
            // the disc inside the join window.
            int viewBlocks = p.WorldData?.LastApprovedViewDistance ?? 0;
            // Use viewBlocks directly once it's a plausible view distance
            // (>=128 blocks = 4 chunks). VS's sentRadius can be transiently
            // bumped one or two chunks past ceil(viewBlocks/32) (see
            // ServerSystemSendChunks line 137-139 — increments past `num`
            // on chunk-load failures); using `max(sentRadius*32, viewBlocks)`
            // grows the disc by 32-64 blocks and over-skips chunks like
            // (+31, 0) and (+32, 0) that should be in the LOD ring.
            // Fall back to sentRadius * 32 only during the join window
            // when viewBlocks is still 0/tiny.
            int effectiveBlocks = viewBlocks >= 128 ? viewBlocks : sentRadius * 32;
            if (effectiveBlocks < 128) return true;
            // M2.8 fog overlap: shrink the emit-cutoff by LodFogOverlapBlocks
            // so the server emits LOD into the disc's outer fade band. The
            // renderer's depth-bias-inversion (at ~0.85*viewBlocks) needs LOD
            // geometry to draw in that band; without overlap, no LOD chunks
            // exist there and the band shows fog-colored real chunks only.
            // Clamp to a min of 128 blocks so a misconfigured huge overlap
            // can't collapse the cutoff and emit LOD inside the actively-rendered
            // detailed-real-chunk zone.
            int overlapBlocks = Math.Max(0, config?.LodFogOverlapBlocks ?? 0);
            int innerEdge = Math.Max(128, effectiveBlocks - overlapBlocks);
            // M2.6e (server side): skip iff every BLOCK of the chunk is
            // inside the (overlap-adjusted) real-chunk disc, in block
            // coordinates. The old chunk-Chebyshev test (dx²+dz² <=
            // R_chunks²) left a 1-chunk gap in cardinal directions — e.g.
            // with viewBlocks=1024 a chunk at chunk offset (32,0) has
            // chunk-Chebyshev² = 1024 = 32² so it skipped, but its block
            // range is [1024, 1056) so its first block is exactly at the
            // real-chunk edge. The farthest block of chunk (dx, dz) is
            // conservatively at ((|dx|+1)*32, (|dz|+1)*32) blocks from
            // the camera (assumes worst-case intra-chunk camera position),
            // so skipping iff that point is inside guarantees the LOD has
            // data right at the (shrunken-by-overlap) real-chunk edge.
            long farXBlocks = (Math.Abs((long)dx) + 1L) * 32L;
            long farZBlocks = (Math.Abs((long)dz) + 1L) * 32L;
            long discBlocksSq = (long)innerEdge * innerEdge;
            return farXBlocks * farXBlocks + farZBlocks * farZBlocks <= discBlocksSq;
        }

        // M2.11: the player's real-chunk radius in chunks — the "seam" the
        // detail ramp measures from. Mirrors IsInsideVoxelDisc's effective
        // view-distance logic (CurrentChunkSentRadius during the join window,
        // the approved view distance once it settles) so the per-block detail
        // band lines up with where real chunks actually stop, at any view
        // distance. Returns 0 if the player isn't ready yet.
        private static int SeamRadiusChunks(IServerPlayer p)
        {
            if (p == null) return 0;
            int sentRadius = p.CurrentChunkSentRadius;
            int viewBlocks = p.WorldData?.LastApprovedViewDistance ?? 0;
            int effectiveBlocks = viewBlocks >= 128 ? viewBlocks : sentRadius * 32;
            return Math.Max(0, effectiveBlocks / 32);
        }

        /// <summary>
        /// Variant of TryComputeSummary that reads from a directly-supplied
        /// IServerChunk[] (from PeekChunkColumn's OnGenerated callback) rather
        /// than via BlockAccessor. Peeked chunks are NOT loaded into the
        /// world, so the global BlockAccessor doesn't see them. Same height
        /// filter (median-substitute for impossible RainHeightMap values) as
        /// the load-driven path.
        /// </summary>
        // ---- M2.2: voxel-column extraction validation -----------------------
        // The extractor itself lives in LodColumnExtractor (shared with the
        // client M2.3 renderer). NOT yet wired into always-on capture — that
        // lands with M2.5 (storage), so we don't pay full-column reads with
        // nowhere to put the output.

        // Assemble a loaded chunk column (null if none of its sub-chunks are loaded).
        private IWorldChunk[] GetLoadedColumn(int cx, int cz)
        {
            int subCount = sapi.WorldManager.MapSizeY / LodColumnExtractor.CS;
            var col = new IWorldChunk[subCount];
            bool any = false;
            for (int cy = 0; cy < subCount; cy++)
            {
                col[cy] = sapi.WorldManager.GetChunk(cx, cy, cz);
                if (col[cy] != null) any = true;
            }
            return any ? col : null;
        }

        private TextCommandResult OnM2ExtractCommand(TextCommandCallingArgs args)
        {
            var pos = args.Caller?.Pos;
            if (pos == null) return TextCommandResult.Error("This command requires a positioned caller (a player).");
            int cx = (int)Math.Floor(pos.X / 32.0);
            int cz = (int)Math.Floor(pos.Z / 32.0);

            var column = GetLoadedColumn(cx, cz);
            if (column == null) return TextCommandResult.Error($"Chunk ({cx},{cz}) is not loaded.");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var grid = LodColumnExtractor.Extract(column, cx, cz);
            sw.Stop();

            int nonEmpty = 0, maxSeg = 0;
            for (int i = 0; i < grid.ColumnCount; i++)
            {
                int n = grid.ColumnStart[i + 1] - grid.ColumnStart[i];
                if (n > 0) nonEmpty++;
                if (n > maxSeg) maxSeg = n;
            }

            var center = grid.Column(LodColumnExtractor.CS / 2, LodColumnExtractor.CS / 2);
            var sb = new StringBuilder();
            sb.AppendFormat(
                "[M2.2] chunk ({0},{1}) detail0: {2} cols, {3} segs total, {4} non-empty, max {5}/col, {6} ms.\ncenter col ({7} segs):",
                cx, cz, grid.ColumnCount, grid.Segments.Length, nonEmpty, maxSeg, sw.ElapsedMilliseconds, center.Length);
            int shown = 0;
            foreach (var s in center)
            {
                if (shown++ >= 12) { sb.Append(" ..."); break; }
                sb.AppendFormat(" [{0}-{1} id{2} bl{3} sk{4}]", s.BottomY, s.TopY, s.BlockId, s.BlockLight, s.SkyLight);
            }
            string report = sb.ToString();
            sapi.Logger.Notification("[TopoHorizon] {0}", report.Replace("\n", " "));
            return TextCommandResult.Success(report);
        }

        private TextCommandResult OnM2StoreCommand(TextCommandCallingArgs args)
        {
            var pos = args.Caller?.Pos;
            if (pos == null) return TextCommandResult.Error("This command requires a positioned caller (a player).");
            int cx = (int)Math.Floor(pos.X / 32.0);
            int cz = (int)Math.Floor(pos.Z / 32.0);

            var sb = new StringBuilder();
            sb.AppendFormat("[M2.5a] column store: {0} chunks total ({1} chunks / {2} regions resident).\n",
                columnStore.PresentCount, columnStore.ResidentChunkCount, columnStore.ResidentRegionCount);
            sb.AppendFormat("[M2.7] coarse cache (disk): {0} entries on disk, {1} regions resident; pending extracts: {2}; async loads: {3} pending / {4} completed; push downsamples in flight: {5}.\n",
                coarseCache.Count, coarseCache.ResidentRegionCount, pendingExtracts,
                coarseCache.PendingLoadCount, coarseCache.CompletedLoadCount,
                pendingPushDownsamples);
            sb.AppendFormat("[M2.5b] region worker: {0} queued; loads {1}/{2}; puts {3}/{4}.\n",
                columnStore.PendingWorkCount,
                columnStore.LoadedCount, columnStore.ScheduledCount,
                columnStore.PutCount, columnStore.ScheduledPutCount);
            // M2.6e diagnostic: peek queue depth — if the LOD-ring fill is
            // still working through the new boundary chunks (post the
            // chunk-vs-block disc-skip fix), candidates > 0 and in-flight > 0
            // mean the gap-fillers are mid-flight. At LodGenChunksPerSec=10
            // the ~200 cardinal+diagonal boundary chunks should drain in
            // ~20-30s after a rescan tick.
            sb.AppendFormat("[M2.6e] peek queue: {0} candidates pending; {1} chunks in flight.\n",
                lodCandidates.Count, lodInFlight.Count);

            if (!columnStore.TryGet(cx, cz, out var grid))
            {
                var column = GetLoadedColumn(cx, cz);
                if (column == null)
                    return TextCommandResult.Success(sb.AppendFormat("chunk ({0},{1}) not stored and not loaded.", cx, cz).ToString());
                grid = LodColumnExtractor.Extract(column, cx, cz);
                sb.AppendFormat("chunk ({0},{1}) not yet stored (extracted live for the check).\n", cx, cz);
            }
            else
            {
                sb.AppendFormat("chunk ({0},{1}) is stored.\n", cx, cz);
            }

            // Serialize round-trip: grid -> msg -> grid, verify it survives packing.
            var rt = LodColumnGridMsg.From(cx, cz, grid).ToGrid();
            bool ok = rt.Segments.Length == grid.Segments.Length
                      && rt.ColumnStart.Length == grid.ColumnStart.Length
                      && rt.DetailLevel == grid.DetailLevel
                      && rt.ColumnsPerEdge == grid.ColumnsPerEdge;
            if (ok && grid.Segments.Length > 0)
            {
                var a = grid.Segments[grid.Segments.Length / 2];
                var b = rt.Segments[grid.Segments.Length / 2];
                ok = a.BottomY == b.BottomY && a.TopY == b.TopY && a.BlockId == b.BlockId
                     && a.BlockLight == b.BlockLight && a.SkyLight == b.SkyLight;
            }
            sb.AppendFormat("grid: detail {0}, {1} cols, {2} segs. serialize round-trip {3}.",
                grid.DetailLevel, grid.ColumnCount, grid.Segments.Length, ok ? "OK" : "MISMATCH");

            string report = sb.ToString();
            sapi.Logger.Notification("[TopoHorizon] {0}", report.Replace("\n", " "));
            return TextCommandResult.Success(report);
        }

        /// <summary>
        /// Invalidate stored LOD chunks within a chunk-Chebyshev radius of
        /// the caller, so the next rescan re-enqueues them for peek under
        /// the current UntilPass setting. Use after a peek-policy change
        /// (e.g. Terrain -> Vegetation) when existing region files hold
        /// stale data and the visible seam needs refreshing without nuking
        /// the entire column store.
        /// </summary>
        private TextCommandResult OnRepeekCommand(TextCommandCallingArgs args)
        {
            var pos = args.Caller?.Pos;
            if (pos == null) return TextCommandResult.Error("This command requires a positioned caller (a player).");
            int pcx = (int)Math.Floor(pos.X / 32.0);
            int pcz = (int)Math.Floor(pos.Z / 32.0);
            int radius = (int)args[0];
            if (radius < 1 || radius > lodChunkRadius)
                return TextCommandResult.Error($"radius must be in [1, {lodChunkRadius}]");

            int removed = 0;
            for (int dz = -radius; dz <= radius; dz++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int cx = pcx + dx, cz = pcz + dz;
                    if (columnStore.Remove(cx, cz))
                    {
                        coarseCache.Invalidate(cx, cz);
                        removed++;
                    }
                }
            }
            // Clear per-player Pending entries that point at the invalidated
            // region; the rescan will rebuild them after the chunks re-peek.
            foreach (var st in playerColumnStates.Values)
            {
                st.Pending.RemoveWhere(k => {
                    int dx = k.Item1 - pcx, dz = k.Item2 - pcz;
                    return Math.Abs(dx) <= radius && Math.Abs(dz) <= radius;
                });
                st.SentDetail.Keys.ToList().ForEach(k => {
                    int dx = k.Item1 - pcx, dz = k.Item2 - pcz;
                    if (Math.Abs(dx) <= radius && Math.Abs(dz) <= radius) st.SentDetail.Remove(k);
                });
            }

            string msg = string.Format(
                "[topohorizon repeek] invalidated {0} chunks within radius {1} of ({2},{3}). " +
                "Next rescan tick will enqueue them for peek; expect drain at LodGenChunksPerSec={4}.",
                removed, radius, pcx, pcz, genBudgetPerTick);
            sapi.Logger.Notification(msg);
            return TextCommandResult.Success(msg);
        }

        /// <summary>
        /// M2.7 pre-generate: enqueue every chunk in a Chebyshev radius
        /// around the caller that isn't already in the column store. The
        /// existing rescan/peek pipeline drains the queue at
        /// LodGenChunksPerSec (Vegetation pass, ~3-5 effective chunks/sec
        /// per dev-box measurement). Each completed peek extracts detail-0,
        /// downsamples to the full pyramid (M2.7 OnChunkPeeked change), and
        /// persists everything via columnStore + coarseCache. Once the
        /// queue drains, every subsequent join reads the cached pyramid
        /// from disk with no recompute.
        /// </summary>
        private TextCommandResult OnPregenCommand(TextCommandCallingArgs args)
        {
            var pos = args.Caller?.Pos;
            if (pos == null) return TextCommandResult.Error("This command requires a positioned caller (a player).");
            int pcx = (int)Math.Floor(pos.X / 32.0);
            int pcz = (int)Math.Floor(pos.Z / 32.0);
            int radius = (int)args[0];
            if (radius < 1 || radius > lodChunkRadius)
                return TextCommandResult.Error($"radius must be in [1, {lodChunkRadius}]");

            int alreadyStored = 0, inFlight = 0, enqueued = 0;
            for (int dz = -radius; dz <= radius; dz++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int cx = pcx + dx, cz = pcz + dz;
                    var key = (cx, cz);
                    if (columnStore.Has(cx, cz)) { alreadyStored++; continue; }
                    if (lodInFlight.ContainsKey(key)) { inFlight++; continue; }
                    if (lodCandidates.Add(key)) enqueued++;
                }
            }
            int totalChunks = (2 * radius + 1) * (2 * radius + 1);
            // Approximation: budget tick rate is ~10 ticks/sec, so
            // genBudgetPerTick = ceil(chunksPerSec / 10). Recover the
            // approximate chunks/sec by inverting that.
            int chunksPerSec = Math.Max(1, genBudgetPerTick * 10);
            double etaHours = enqueued / (double)chunksPerSec / 3600.0;
            string msg = string.Format(
                "[topohorizon pregen] radius={0} ({1} chunks). enqueued={2}, already stored={3}, in flight={4}. " +
                "Drain at {5} chunks/sec => ETA ~{6:F1} hr (Vegetation pass is the actual bottleneck; see m2store).",
                radius, totalChunks, enqueued, alreadyStored, inFlight, chunksPerSec, etaHours);
            sapi.Logger.Notification(msg);
            // Also push directly to the caller's chat as a regular message —
            // the TextCommandResult.Success below should do this but in
            // testing didn't appear for the player, so belt-and-braces.
            if (args.Caller?.Player is IServerPlayer caller)
            {
                caller.SendMessage(0, msg, EnumChatType.CommandSuccess);
            }
            return TextCommandResult.Success(msg);
        }

        /// <summary>
        /// M2.7 fast-path: walk a chunk-Cheb radius, and for every chunk that
        /// already has detail-0 in the column store but is missing coarse
        /// detail levels in the coarse cache, load detail-0, downsample to
        /// every level 1..MaxDetail, and Put each. Used to retroactively
        /// populate the coarse pyramid for chunks that were peeked before the
        /// M2.7 OnChunkPeeked downsample-pyramid changes. ~30 chunks/sec
        /// (detail-0 region load + ~5 ms of downsample) versus the ~3
        /// chunks/sec of a full Vegetation-pass re-peek.
        ///
        /// Runs the actual work on a background Task so the chat command
        /// returns immediately and the main thread isn't blocked for the
        /// duration of the radius walk. Progress is reported every 5 s in
        /// the server log; final summary lands in both log and caller chat.
        /// </summary>
        private TextCommandResult OnBuildCoarseCommand(TextCommandCallingArgs args)
        {
            var pos = args.Caller?.Pos;
            if (pos == null) return TextCommandResult.Error("This command requires a positioned caller (a player).");
            int pcx = (int)Math.Floor(pos.X / 32.0);
            int pcz = (int)Math.Floor(pos.Z / 32.0);
            int radius = (int)args[0];
            if (radius < 1 || radius > lodChunkRadius)
                return TextCommandResult.Error($"radius must be in [1, {lodChunkRadius}]");

            // Phase 1 (sync): scan the radius. Cheap — only Has() calls, no
            // disk paging — so safe to do on the main thread.
            var toBuild = new List<(int, int)>();
            int missingDetail0 = 0, alreadyCached = 0;
            for (int dz = -radius; dz <= radius; dz++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int cx = pcx + dx, cz = pcz + dz;
                    if (!columnStore.Has(cx, cz)) { missingDetail0++; continue; }
                    bool allCached = true;
                    for (int d = 1; d <= LodDetailLevels.MaxDetail; d++)
                    {
                        if (!coarseCache.Has(cx, cz, d)) { allCached = false; break; }
                    }
                    if (allCached) { alreadyCached++; continue; }
                    toBuild.Add((cx, cz));
                }
            }

            int total = toBuild.Count;
            string startMsg = string.Format(
                "[topohorizon buildcoarse] radius={0}: {1} chunks queued for coarse-pyramid rebuild. " +
                "{2} chunks have full pyramid already, {3} chunks missing detail-0 (pregen them separately).",
                radius, total, alreadyCached, missingDetail0);
            sapi.Logger.Notification(startMsg);
            if (args.Caller?.Player is IServerPlayer caller)
            {
                caller.SendMessage(0, startMsg, EnumChatType.CommandSuccess);
            }

            // Phase 2 (async): downsample + Put per chunk on a worker thread.
            // LodColumnStore.TryGet and LodCoarseStore.Put are thread-safe
            // (both take their own lock), so the call sequence below is safe
            // off the main thread.
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    long lastReportMs = 0;
                    int built = 0, miss = 0;
                    foreach (var (cx, cz) in toBuild)
                    {
                        if (!columnStore.TryGet(cx, cz, out var d0))
                        {
                            miss++;
                            continue;
                        }
                        for (int d = 1; d <= LodDetailLevels.MaxDetail; d++)
                        {
                            if (coarseCache.Has(cx, cz, d)) continue;
                            var coarse = LodColumnDownsampler.DownsampleTo(d0, d);
                            coarseCache.Put(cx, cz, d, coarse);
                        }
                        built++;
                        long ms = sw.ElapsedMilliseconds;
                        if (ms - lastReportMs > 5000)
                        {
                            lastReportMs = ms;
                            sapi.Logger.Notification(
                                "[topohorizon buildcoarse] progress: {0}/{1} chunks ({2:F1}%) — {3:F1} chunks/sec",
                                built, total, 100.0 * built / total, built / (ms / 1000.0));
                        }
                    }
                    string doneMsg = string.Format(
                        "[topohorizon buildcoarse] done: {0}/{1} chunks rebuilt in {2:F1}s ({3:F1} chunks/sec). {4} chunks lost detail-0 mid-run (eviction).",
                        built, total, sw.Elapsed.TotalSeconds, built / Math.Max(0.001, sw.Elapsed.TotalSeconds), miss);
                    sapi.Logger.Notification(doneMsg);
                    if (args.Caller?.Player is IServerPlayer doneCaller)
                    {
                        sapi.Event.EnqueueMainThreadTask(() =>
                        {
                            doneCaller.SendMessage(0, doneMsg, EnumChatType.CommandSuccess);
                        }, "topohorizon-buildcoarse-done");
                    }
                }
                catch (System.Exception ex)
                {
                    sapi.Logger.Error("[topohorizon buildcoarse] background task failed: {0}", ex);
                }
            });

            return TextCommandResult.Success(startMsg);
        }

        // --- M3/P3: fillbase + buildpyramid + m2fold -------------------------

        // Center chunk for the build commands: the caller's position if a player
        // ran it, else the world default spawn — so /fillbase, /buildpyramid and
        // /m2fold also run headless from the server console (the full-world build
        // runs without a connected client).
        private (int cx, int cz) CommandCenterChunk(TextCommandCallingArgs args)
        {
            double px, pz;
            var cpos = args.Caller?.Pos;
            if (cpos != null) { px = cpos.X; pz = cpos.Z; }
            else { var sp = sapi.World.DefaultSpawnPosition; px = sp.X; pz = sp.Z; }
            return ((int)Math.Floor(px / 32.0), (int)Math.Floor(pz / 32.0));
        }

        /// <summary>
        /// fillbase driver (idle unless a sweep is active). Each tick: drain a
        /// budget of freshly-loaded columns (extract detail-0 on the main
        /// thread, store via columnStore), then issue more savegame loads up to
        /// the in-flight cap. Never peeks. See the fill-state fields.
        /// </summary>
        private void OnFillTick(float dt)
        {
            if (!fillActive) return;

            // 1) process freshly-loaded columns (main thread: GetChunk + extract).
            int processed = 0;
            while (processed < FillProcessBudget && fillReady.TryDequeue(out var rc))
            {
                fillInFlight--;
                processed++;
                var column = GetLoadedColumn(rc.X, rc.Z);
                if (column == null) { fillSkipped++; continue; }   // unloaded before we got to it
                try
                {
                    var grid = LodColumnExtractor.Extract(column, rc.X, rc.Z);
                    columnStore.SchedulePut(rc.X, rc.Z, grid);
                    fillDone++;
                }
                catch (Exception ex)
                {
                    fillSkipped++;
                    sapi.Logger.Warning("[TopoHorizon] fillbase extract failed ({0},{1}): {2}", rc.X, rc.Z, ex.Message);
                }
            }

            // 2) issue more loads up to the in-flight cap.
            while (fillInFlight < FillMaxInFlight && fillQueue.Count > 0)
            {
                var (cx, cz) = fillQueue.Dequeue();
                if (!fillForce && columnStore.Has(cx, cz)) { fillDone++; continue; }   // already captured (force re-extracts)
                fillInFlight++;
                int ccx = cx, ccz = cz;
                sapi.WorldManager.LoadChunkColumnPriority(cx, cz, new ChunkLoadOptions
                {
                    KeepLoaded = false,
                    OnLoaded = () => fillReady.Enqueue((ccx, ccz))   // any thread: queue is thread-safe
                });
            }

            // 3) periodic progress.
            long now = sapi.World.ElapsedMilliseconds;
            if (now - fillLastLogMs > 5000)
            {
                fillLastLogMs = now;
                sapi.Logger.Notification(
                    "[TopoHorizon] fillbase: {0}/{1} done ({2} skipped, {3} in flight, {4} queued)",
                    fillDone, fillTotal, fillSkipped, fillInFlight, fillQueue.Count);
            }

            // 4) completion (fillInFlight counts queued-ready items too, so 0 => drained).
            if (fillQueue.Count == 0 && fillInFlight == 0 && fillReady.IsEmpty)
            {
                fillActive = false;
                columnStore.SaveAll();
                string msg = string.Format(
                    "[TopoHorizon] fillbase complete: detail-0 filled for {0} chunks ({1} skipped) of {2}. Now run /topohorizon buildpyramid.",
                    fillDone, fillSkipped, fillTotal);
                sapi.Logger.Notification(msg);
                fillCaller?.SendMessage(0, msg, EnumChatType.CommandSuccess);
                fillCaller = null;
            }
        }

        private TextCommandResult OnFillBaseCommand(TextCommandCallingArgs args)
        {
            if (fillActive) return TextCommandResult.Error("A fillbase sweep is already running.");
            int radius = (int)args[0];
            if (radius < 1) return TextCommandResult.Error("radius must be >= 1");
            bool force = (args[1] as string)?.ToLowerInvariant() == "force";
            var (pcx, pcz) = CommandCenterChunk(args);   // caller pos, or world spawn if headless

            fillQueue.Clear();
            while (fillReady.TryDequeue(out _)) { }
            fillInFlight = 0; fillDone = 0; fillSkipped = 0;
            fillForce = force;
            // NOTE: no existence pre-check — BlockingTestMapChunkExists is
            // pre-RunGame only (throws at runtime). For full-world fills add an
            // async TestMapChunkExists guard so chunks outside the pregenerated
            // area aren't generated; until then run fillbase WITHIN the pregen
            // extent (LoadChunkColumnPriority loads on-disk chunks, generates
            // missing ones).
            int existing = 0;
            for (int dz = -radius; dz <= radius; dz++)
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int cx = pcx + dx, cz = pcz + dz;
                    if (columnStore.Has(cx, cz)) { existing++; if (!force) continue; }
                    fillQueue.Enqueue((cx, cz));
                }
            fillTotal = fillQueue.Count;
            fillCaller = args.Caller?.Player as IServerPlayer;
            fillActive = fillTotal > 0;
            fillLastLogMs = sapi.World.ElapsedMilliseconds;
            string msg = string.Format(
                "[topohorizon fillbase] radius={0}, center chunk ({1},{2}), mode={5}: {3} chunks to load from the "
                + "savegame ({4} already have detail-0{6}). Run WITHIN the pre-generated area; progress logs every 5s.",
                radius, pcx, pcz, fillTotal, existing, force ? "FORCE" : "skip-present",
                force ? ", being RE-extracted" : ", skipped");
            sapi.Logger.Notification(msg);
            return TextCommandResult.Success(msg);
        }

        private TextCommandResult OnBuildPyramidCommand(TextCommandCallingArgs args)
        {
            if (pyramid == null) return TextCommandResult.Error("Pyramid not initialized (no world loaded).");
            int radius = (int)args[0];
            if (radius < 1) return TextCommandResult.Error("radius must be >= 1");
            var (pcx, pcz) = CommandCenterChunk(args);   // caller pos, or world spawn if headless
            int cx0 = pcx - radius, cz0 = pcz - radius, cx1 = pcx + radius, cz1 = pcz + radius;
            int ml = maxNodeLevel;
            var caller = args.Caller?.Player as IServerPlayer;

            string startMsg = string.Format(
                "[topohorizon buildpyramid] radius={0}, folding levels 1..{1} from detail-0 "
                + "(run /topohorizon fillbase first if the base is sparse). Background; progress in the log.",
                radius, ml);
            sapi.Logger.Notification(startMsg);

            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    int total = LodPyramidBuilder.FoldRange(pyramid, cx0, cz0, cx1, cz1, ml,
                        (level, built, scanned) => sapi.Logger.Notification(
                            "[topohorizon buildpyramid] level {0}: {1}/{2} nodes built ({3:F1}s)",
                            level, built, scanned, sw.Elapsed.TotalSeconds));
                    pyramid.SaveAll();
                    // M4: a rebuild changes the base, so bump the epoch + reset the
                    // edit manifest. Connected/returning clients will see the epoch
                    // mismatch and must re-download the new base out-of-band.
                    manifest?.SetEpochAndReset(DateTime.UtcNow.Ticks);
                    manifest?.Save();
                    string doneMsg = string.Format(
                        "[topohorizon buildpyramid] done: {0} nodes written across levels 1..{1} in {2:F1}s. (base epoch bumped -> clients must re-download the base)",
                        total, ml, sw.Elapsed.TotalSeconds);
                    sapi.Logger.Notification(doneMsg);
                    if (caller != null)
                        sapi.Event.EnqueueMainThreadTask(
                            () => caller.SendMessage(0, doneMsg, EnumChatType.CommandSuccess),
                            "topohorizon-buildpyramid-done");
                }
                catch (Exception ex)
                {
                    sapi.Logger.Error("[topohorizon buildpyramid] failed: {0}", ex);
                }
            });
            return TextCommandResult.Success(startMsg);
        }

        private TextCommandResult OnRecompressCommand(TextCommandCallingArgs args)
        {
            if (columnStore == null) return TextCommandResult.Error("Column store not initialized (no world loaded).");
            var caller = args.Caller?.Player as IServerPlayer;
            string startMsg = "[topohorizon recompress] rewriting detail-0 region files to the compressed codec (lossless). Background; progress in the log.";
            sapi.Logger.Notification(startMsg);

            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    columnStore.SaveAll();   // flush any dirty resident first so the files we rewrite are current
                    int lastLogged = 0;
                    var logLock = new object();
                    int n = columnStore.RecompressAll((done, total) =>
                    {
                        bool log = false;
                        lock (logLock) { if (done == total || done - lastLogged >= 250) { lastLogged = done; log = true; } }
                        if (log) sapi.Logger.Notification(
                            "[topohorizon recompress] {0}/{1} region files ({2:F1}s)", done, total, sw.Elapsed.TotalSeconds);
                    });
                    string doneMsg = string.Format(
                        "[topohorizon recompress] done: {0} region files rewritten in {1:F1}s. Now run /topohorizon buildpyramid.",
                        n, sw.Elapsed.TotalSeconds);
                    sapi.Logger.Notification(doneMsg);
                    if (caller != null)
                        sapi.Event.EnqueueMainThreadTask(
                            () => caller.SendMessage(0, doneMsg, EnumChatType.CommandSuccess),
                            "topohorizon-recompress-done");
                }
                catch (Exception ex)
                {
                    sapi.Logger.Error("[topohorizon recompress] failed: {0}", ex);
                }
            });
            return TextCommandResult.Success(startMsg);
        }

        private TextCommandResult OnM2FoldCommand(TextCommandCallingArgs args)
        {
            var (pcx, pcz) = CommandCenterChunk(args);   // caller pos, or world spawn if headless
            int nodeX = LodNodePyramid.ChunkToNode(pcx, 1), nodeZ = LodNodePyramid.ChunkToNode(pcz, 1);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var q = new LodColumnGrid[4];
            int present = 0;
            for (int i = 0; i < 4; i++)
            {
                int qx = i & 1, qz = i >> 1;          // [qz*2 + qx]
                int cx = LodNodePyramid.ChildNodeCoord(nodeX, qx);
                int cz = LodNodePyramid.ChildNodeCoord(nodeZ, qz);
                var column = GetLoadedColumn(cx, cz);
                if (column != null) { q[i] = LodColumnExtractor.Extract(column, cx, cz); present++; }
            }
            var folded = LodNodeAggregator.FoldChildren(q);
            sw.Stop();
            if (folded == null)
                return TextCommandResult.Error(
                    $"No loaded chunks in level-1 node ({nodeX},{nodeZ}) to fold ({present}/4 present).");

            int nonEmpty = 0;
            for (int i = 0; i < folded.ColumnCount; i++)
                if (folded.ColumnStart[i + 1] > folded.ColumnStart[i]) nonEmpty++;
            string msg = string.Format(
                "[m2fold] folded {0}/4 chunks -> level-1 node ({1},{2}): detail {3}, {4}x{4} cols, "
                + "{5} non-empty, {6} segs, {7} ms.",
                present, nodeX, nodeZ, folded.DetailLevel, folded.ColumnsPerEdge, nonEmpty, folded.Segments.Length,
                sw.ElapsedMilliseconds);
            sapi.Logger.Notification("[TopoHorizon] {0}", msg);
            return TextCommandResult.Success(msg);
        }

        private bool TryComputeSummaryFromChunks(int chunkX, int chunkZ, IServerChunk[] column, out LodSummary summary)
        {
            summary = default;
            var mapChunk = column[0].MapChunk;
            if (mapChunk?.RainHeightMap == null) return false;

            int mapSizeY = sapi.World.BlockAccessor.MapSizeY;
            var rain = mapChunk.RainHeightMap;

            // First pass: median of valid heights (same filter as the
            // load-driven TryComputeSummary)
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
                Array.Sort(valid);
                medianH = valid[validCount / 2];
            }

            summary = LodSummary.Empty();
            bool warned = false;
            int columnCount = column.Length;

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
                                "[TopoHorizon] Peeked chunk ({0},{1}) has bogus RainHeightMap value {2} at sample ({3},{4}); clamping to median {5}",
                                chunkX, chunkZ, h, sx, sz, medianH);
                            warned = true;
                        }
                        h = medianH;
                    }
                    summary.Heights[idx] = h;

                    // Block id read directly from the chunk column. Each
                    // IServerChunk in the array is a 32x32x32 voxel slice;
                    // index3d = (y * 32 + z) * 32 + x.
                    int chunkY = h / 32;
                    int withinY = h % 32;
                    if (chunkY < 0 || chunkY >= columnCount)
                    {
                        summary.SurfaceBlockIds[idx] = 0;
                        continue;
                    }
                    var slice = column[chunkY];
                    if (slice?.Data == null)
                    {
                        summary.SurfaceBlockIds[idx] = 0;
                        continue;
                    }
                    summary.SurfaceBlockIds[idx] = slice.Data[(withinY * 32 + inZ) * 32 + inX];
                }
            }
            return true;
        }

        // --- Config loading --------------------------------------------------

        private HorizonConfig LoadConfig()
        {
            string configPath = HorizonConfig.ResolveConfigPath(sapi);

            string json = null;
            if (File.Exists(configPath))
            {
                try
                {
                    json = File.ReadAllText(configPath);
                }
                catch (Exception ex)
                {
                    sapi.Logger.Warning("[TopoHorizon] Could not read server config {0}: {1}", configPath, ex.Message);
                }
            }
            if (string.IsNullOrEmpty(json))
            {
                sapi.Logger.Notification(
                    "[TopoHorizon] No server config at {0}, using defaults (LodGenChunksPerSec=10, LodGenRescanIntervalSec=30)",
                    configPath);
                return new HorizonConfig();
            }

            json = Regex.Replace(json, @"//.*$", "", RegexOptions.Multiline);
            try
            {
                var opts = new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                };
                return JsonSerializer.Deserialize<HorizonConfig>(json, opts) ?? new HorizonConfig();
            }
            catch (Exception ex)
            {
                sapi.Logger.Error("[TopoHorizon] Server config parse error: {0}; using defaults", ex.Message);
                return new HorizonConfig();
            }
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
