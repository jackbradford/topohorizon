using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace TopoHorizon
{
    /// <summary>
    /// Client-side entry point. Loads the heightmap, builds the LOD renderer,
    /// registers it for the Opaque render stage. Silent no-op on the server
    /// or if the heightmap isn't available — this mod is purely visual.
    /// </summary>
    public class HorizonMod : ModSystem
    {
        private ICoreClientAPI capi;
        private HorizonRenderer demRenderer;
        private ChunkLodRenderer summaryRenderer;
        private VoxelLodRenderer voxelRenderer;
        private ClipmapLodRenderer clipmapRenderer;
        private DebugCubeRenderer debugCube;

        // M4 clipmap distribution / delta sync (client side). Stores are created up
        // front but Init is DEFERRED until the server handshake tells us the save id
        // (so we can resolve our own dataPath). See doc/planning.lod-distribution-sync.md.
        private LodColumnStore clipColStore;
        private LodNodeStore clipNodeStore;
        private LodNodePyramid clipPyramid;
        private LodVersionManifest clipManifest;
        private IClientNetworkChannel clipChannel;
        private HorizonConfig clipConfig;
        private string clipDir;
        private bool clipStoresInited;
        private bool clipReadOnly;
        private bool clipDeltasUnsaved;   // writable store has applied deltas not yet flushed to disk

        private string chatLogPath;
        private static readonly Regex VtmlTag = new Regex("<[^>]+>", RegexOptions.Compiled);

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

        public override void StartClientSide(ICoreClientAPI api)
        {
            capi = api;

            HorizonConfig config = LoadConfig();

            // Unconditional build stamp — lets us confirm from the log which dll
            // actually loaded (unpack-cache staleness has bitten us) and whether
            // the shared HorizonConfig.Load agrees the world is clipmap.
            api.Logger.Notification(
                "[TopoHorizon] client build R41 (M4: off-thread off-lock autosave flush + synchronous shutdown flush — node-region writes no longer freeze the server tick; server-side, client unchanged from R38); LoadConfig.DataSource={0}, HorizonConfig.Load.IsClipmap={1}",
                config.DataSource, HorizonConfig.Load(api).IsClipmap);

            // Mirror everything shown in chat -- including client command output
            // (.clipstat / .topohorizon ...), which the engine only paints into the
            // HUD and never writes to any log -- into a dedicated file. Lets us pull
            // diagnostics straight from disk instead of screenshotting the chat box.
            try
            {
                chatLogPath = Path.Combine(GamePaths.Logs, "topohorizon-chat.log");
                api.Event.ChatMessage += OnChatLineLog;
                api.Logger.Notification("[TopoHorizon] chat mirror -> {0}", chatLogPath);
            }
            catch (Exception ex)
            {
                api.Logger.Warning("[TopoHorizon] chat mirror setup failed: {0}", ex.Message);
            }

            if (config.EnableDebugCube)
            {
                debugCube = new DebugCubeRenderer(api);
                api.Event.RegisterRenderer(debugCube, EnumRenderStage.Opaque);
                api.Logger.Notification("[TopoHorizon] DebugCubeRenderer registered on Opaque stage");
            }

            string ds = (config.DataSource ?? "dem").ToLowerInvariant();
            if (ds == "summaries")
            {
                StartSummariesRenderer(api, config);
                return;
            }
            if (ds == "clipmap")
            {
                StartClipmapRenderer(api, config);
                return;
            }
            if (ds == "voxel")
            {
                var store = api.ModLoader.GetModSystem<HorizonClientStoreMod>();
                if (store == null)
                {
                    api.Logger.Error(
                        "[TopoHorizon] DataSource=voxel but HorizonClientStoreMod is missing. " +
                        "Voxel LOD rendering disabled.");
                    return;
                }
                voxelRenderer = new VoxelLodRenderer(api, store, config, config.LodChunkRadius);
                api.Event.RegisterRenderer(voxelRenderer, EnumRenderStage.Opaque);
                api.Logger.Notification(
                    "[TopoHorizon] VoxelLodRenderer (M2.5a-ii streamed) registered for Opaque stage, radius {0} chunks",
                    config.LodChunkRadius);

                // M2.5a-ii diagnostic: top-level client command (separate
                // namespace from the server's /topohorizon, which intercepts
                // any matching subcommand). Mirrors the M1 /frustumtest pattern.
                // Client-side `.topohorizon vstat`. Independent namespace from
                // the server's `/topohorizon ...` (different prefix dispatch:
                // server commands use `/`, local client commands use `.`),
                // so the names don't collide.
                api.ChatCommands
                    .Create("topohorizon")
                    .WithDescription("Topo Horizon client diagnostics")
                    .BeginSubCommand("vstat")
                    .WithDescription("Voxel LOD client stats (M2.5a-ii)")
                    .HandleWith(_ =>
                    {
                        string s = voxelRenderer.DumpStats();
                        // Three sinks: file (guaranteed readable), Notification
                        // logger (client-main.log), and the chat-result string
                        // (UI only, not logged). The file is the reliable one;
                        // path printed back so the user knows where to look.
                        const string outPath = "/tmp/lodstat.txt";
                        try
                        {
                            string stamped = $"=== {System.DateTime.Now:O} ===\n{s}\n";
                            System.IO.File.AppendAllText(outPath, stamped);
                        }
                        catch (System.Exception ex)
                        {
                            api.Logger.Warning("[TopoHorizon] vstat file write failed: {0}", ex.Message);
                        }
                        api.Logger.Notification("[TopoHorizon]\n{0}", s);
                        return TextCommandResult.Success($"vstat appended to {outPath}\n{s}");
                    })
                    .EndSubCommand()
                    .BeginSubCommand("inspect")
                    .WithDescription("M2.7 near-field LOD inspection mode controls")
                    .BeginSubCommand("on")
                    .HandleWith(_ =>
                    {
                        voxelRenderer.SetInspectMode(true);
                        return TextCommandResult.Success("inspect mode ON  — " + voxelRenderer.InspectStatus());
                    })
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ =>
                    {
                        voxelRenderer.SetInspectMode(false);
                        return TextCommandResult.Success("inspect mode OFF — streamed LOD ring restored");
                    })
                    .EndSubCommand()
                    .BeginSubCommand("detail")
                    .WithArgs(api.ChatCommands.Parsers.Int("level"))
                    .HandleWith(args =>
                    {
                        int level = (int)args[0];
                        voxelRenderer.SetInspectDetail(level);
                        return TextCommandResult.Success($"inspect detail = {level}  — " + voxelRenderer.InspectStatus());
                    })
                    .EndSubCommand()
                    .BeginSubCommand("radius")
                    .WithArgs(api.ChatCommands.Parsers.Int("chunks"))
                    .HandleWith(args =>
                    {
                        int r = (int)args[0];
                        voxelRenderer.SetInspectRadius(r);
                        return TextCommandResult.Success($"inspect radius = {r} chunks  — " + voxelRenderer.InspectStatus());
                    })
                    .EndSubCommand()
                    .BeginSubCommand("status")
                    .HandleWith(_ => TextCommandResult.Success(voxelRenderer.InspectStatus()))
                    .EndSubCommand()
                    .EndSubCommand()
                    // M2.8 debug visualization toggles.
                    .BeginSubCommand("dbg")
                    .WithDescription("M2.8 debug visualization toggles (sides/over/flat/status)")
                    .BeginSubCommand("sides")
                    .BeginSubCommand("on")
                    .HandleWith(_ =>
                    {
                        voxelRenderer.SetDbgHideSides(true);
                        return TextCommandResult.Success("dbg sides HIDDEN  — " + voxelRenderer.DbgStatus());
                    })
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ =>
                    {
                        voxelRenderer.SetDbgHideSides(false);
                        return TextCommandResult.Success("dbg sides shown  — " + voxelRenderer.DbgStatus());
                    })
                    .EndSubCommand()
                    .EndSubCommand()
                    .BeginSubCommand("over")
                    .BeginSubCommand("on")
                    .HandleWith(_ =>
                    {
                        voxelRenderer.SetDbgOverdraw(true);
                        return TextCommandResult.Success("dbg over ON — LOD wins everywhere — " + voxelRenderer.DbgStatus());
                    })
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ =>
                    {
                        voxelRenderer.SetDbgOverdraw(false);
                        return TextCommandResult.Success("dbg over off — " + voxelRenderer.DbgStatus());
                    })
                    .EndSubCommand()
                    .EndSubCommand()
                    .BeginSubCommand("flat")
                    .BeginSubCommand("on")
                    .HandleWith(_ =>
                    {
                        voxelRenderer.SetDbgFlatShade(true);
                        return TextCommandResult.Success("dbg flat ON — sides un-darkened — " + voxelRenderer.DbgStatus());
                    })
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ =>
                    {
                        voxelRenderer.SetDbgFlatShade(false);
                        return TextCommandResult.Success("dbg flat off — " + voxelRenderer.DbgStatus());
                    })
                    .EndSubCommand()
                    .EndSubCommand()
                    .BeginSubCommand("realover")
                    .BeginSubCommand("on")
                    .HandleWith(_ =>
                    {
                        voxelRenderer.SetDbgRealOverLod(true);
                        return TextCommandResult.Success("dbg realover ON — real chunks render over LOD — " + voxelRenderer.DbgStatus());
                    })
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ =>
                    {
                        voxelRenderer.SetDbgRealOverLod(false);
                        return TextCommandResult.Success("dbg realover off — " + voxelRenderer.DbgStatus());
                    })
                    .EndSubCommand()
                    .EndSubCommand()
                    .BeginSubCommand("status")
                    .HandleWith(_ => TextCommandResult.Success(voxelRenderer.DbgStatus()))
                    .EndSubCommand()
                    .EndSubCommand()
                    // M2.9 client LOD disk-cache controls.
                    .BeginSubCommand("cache")
                    .WithDescription("M2.9 client LOD disk-cache controls (stats/clear)")
                    .BeginSubCommand("stats")
                    .WithDescription("Print client LOD disk-cache stats")
                    .HandleWith(_ => TextCommandResult.Success(store.CacheStats()))
                    .EndSubCommand()
                    .BeginSubCommand("clear")
                    .WithDescription("Delete the on-disk LOD cache (purges stale emitall data; rejoin to fully clear resident chunks)")
                    .HandleWith(_ =>
                    {
                        string r = store.ClearDiskCache();
                        api.Logger.Notification("[TopoHorizon] cache clear: {0}", r);
                        return TextCommandResult.Success(r);
                    })
                    .EndSubCommand()
                    .EndSubCommand();
                return;
            }
            if (ds != "dem")
            {
                api.Logger.Warning(
                    "[TopoHorizon] Unknown DataSource '{0}'; falling back to 'dem'", config.DataSource);
            }
            StartDemRenderer(api, config);
        }

        private void StartSummariesRenderer(ICoreClientAPI api, HorizonConfig config)
        {
            var store = api.ModLoader.GetModSystem<HorizonClientStoreMod>();
            if (store == null)
            {
                api.Logger.Error(
                    "[TopoHorizon] DataSource=summaries but HorizonClientStoreMod is missing. " +
                    "LOD rendering disabled.");
                return;
            }

            summaryRenderer = new ChunkLodRenderer(api, store, config.LodChunkRadius);
            api.Event.RegisterRenderer(summaryRenderer, EnumRenderStage.Opaque);
            api.Logger.Notification(
                "[TopoHorizon] ChunkLodRenderer (summaries) registered for Opaque stage");

            // Client diagnostic for the disabled frustum cull: invoke as
            // `.frustumtest`. Prints per-plane signed distances for a point
            // 100 blocks dead-ahead, which must be inside all 6 planes.
            api.ChatCommands
                .Create("frustumtest")
                .WithDescription("TopoHorizon: test the LOD frustum planes against a point in view")
                .HandleWith(_ =>
                {
                    summaryRenderer.RequestFrustumTest();
                    return TextCommandResult.Success("frustumtest queued — result prints in chat next frame.");
                });
        }

        private void StartClipmapRenderer(ICoreClientAPI api, HorizonConfig config)
        {
            clipConfig = config;
            int storeRegions = Math.Max(4, config.LodClientStoreRegions);
            // The level-0 (per-block column) store is sized independently: a fixed
            // override if LodLevel0StoreRegions > 0, else the renderer adapts it each
            // frame to the measured ring working set (start small; it grows as needed).
            int level0Start = config.LodLevel0StoreRegions > 0
                ? config.LodLevel0StoreRegions
                : Math.Min(storeRegions, 16);
            clipColStore = new LodColumnStore { MaxResidentRegions = level0Start };
            clipNodeStore = new LodNodeStore { MaxResidentRegions = storeRegions };
            clipPyramid = new LodNodePyramid(clipColStore, clipNodeStore);
            clipmapRenderer = new ClipmapLodRenderer(api, config, clipPyramid,
                config.LodMaxNodeLevel, config.LodClipmapRingWidthNodes);
            api.Event.RegisterRenderer(clipmapRenderer, EnumRenderStage.Opaque);

            // M4: resolve the store path. An explicit LodClipmapNodesPath is a
            // dev/co-located override (read the server's dir directly, read-only).
            // Otherwise we defer Init until the handshake gives us the save id (and
            // tells us whether we're co-located). The renderer reads nothing until
            // then (TryGetIfResident returns false on an un-Init'd store).
            string ov = config.LodClipmapNodesPath;
            if (!string.IsNullOrEmpty(ov) && Directory.Exists(ov))
                InitClipmapStores(api, ov, readOnly: true, why: "LodClipmapNodesPath override");
            else
                api.Logger.Notification(
                    "[TopoHorizon] clipmap: store path deferred to server handshake "
                    + "(no LodClipmapNodesPath override). Renderer idle until handshake.");

            // M4 network: handshake + delta handlers (channel + message types are
            // registered by HorizonClientStoreMod.Start, which runs before this).
            clipChannel = api.Network.GetChannel(HorizonServerMod.ChannelName);
            clipChannel.SetMessageHandler<LodClipmapHandshake>(OnClipmapHandshake);
            clipChannel.SetMessageHandler<LodClipmapDelta>(OnClipmapDelta);

            // Flush applied deltas to the writable store ONCE on disconnect, instead of
            // synchronously per delta (which froze the client on each settled edit —
            // ~9 MB region + ~19 MB present.idx rewrite on the hot path). A crash before
            // this just loses the session's edits, which re-sync from the server on the
            // next connect (the on-disk watermark stays behind). No-op for the co-located
            // ReadOnly store (the server owns those files).
            api.Event.LeaveWorld += () =>
            {
                if (clipReadOnly || !clipDeltasUnsaved || clipPyramid == null) return;
                try
                {
                    clipPyramid.SaveAll();
                    clipManifest?.Save();
                    clipDeltasUnsaved = false;
                    api.Logger.Notification("[TopoHorizon] clipmap: flushed delta store + manifest on disconnect");
                }
                catch (Exception ex)
                {
                    api.Logger.Warning("[TopoHorizon] clipmap flush on leave failed: {0}", ex.Message);
                }
            };

            api.Logger.Notification(
                "[TopoHorizon] ClipmapLodRenderer registered (Opaque): maxLevel {0}, ringWidth {1}",
                config.LodMaxNodeLevel, config.LodClipmapRingWidthNodes);
            api.ChatCommands.Create("clipstat")
                .WithDescription("TopoHorizon clipmap LOD stats")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.DumpStats()));

            // Client-side debug command. Renders the actual pyramid nodes under the
            // player at a chosen LOD level, on top of the real terrain, so you can
            // inspect how a patch of world looks at level N up close. Separate
            // namespace from the server's /topohorizon (client prefix dispatch).
            api.ChatCommands.Create("topohorizon")
                .WithDescription("TopoHorizon clipmap client debug")
                .BeginSubCommand("demo-lod")
                .WithDescription("Render the area under you as an LOD of [level], [radius=3] nodes around you. negative level clears it. E.g. demo-lod 2 5")
                .WithArgs(api.ChatCommands.Parsers.Int("level"), api.ChatCommands.Parsers.OptionalInt("radius", 3))
                .HandleWith(args =>
                    TextCommandResult.Success(clipmapRenderer.SetDemoLod((int)args[0], (int)args[1])))
                .EndSubCommand()
                .BeginSubCommand("seamdither")
                .WithDescription("Toggle the real-terrain/LOD seam dither cross-fade (debug; off = hard edge)")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.ToggleSeamDither()))
                .EndSubCommand()
                .BeginSubCommand("seamcomposite")
                .WithDescription("Toggle the R34 unified seam depth-composite (whole LOD to depth-FBO to per-fragment composite)")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.ToggleSeamComposite()))
                .EndSubCommand()
                .BeginSubCommand("voidfill")
                .WithDescription("Toggle level-0 void-fill (exterior-shell Step 1; off = raw caves/overhangs via depth-FBO, on = legacy cave-sealing fill). Re-meshes tiles.")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.ToggleVoidFill()))
                .EndSubCommand()
                .BeginSubCommand("drape")
                .WithDescription("Toggle riser drape (grass/soil slopes painted with the surface colour instead of subsurface dirt/stone; de-peppers distant hills). Re-meshes tiles.")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.ToggleDrape()))
                .EndSubCommand()
                .BeginSubCommand("flatten")
                .WithDescription("Distant side-flatten level: at LOD level [level] or coarser, paint all sub-column sides like the top (uniform surface mass; kills distant grey-side speckle). 99 = off. Re-meshes.")
                .WithArgs(api.ChatCommands.Parsers.Int("level"))
                .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetDrapeFlatten((int)a[0])))
                .EndSubCommand()
                .BeginSubCommand("base")
                .WithDescription("Always-resident coarse base floor (fills the holes finer rings leave while their re-snapped tiles stream in on movement): bare=status; on; off; level [n] (-1=coarsest/whole-disc); push [ndc]")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.BaseStatus()))
                    .BeginSubCommand("on")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetBaseLayer(true)))
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetBaseLayer(false)))
                    .EndSubCommand()
                    .BeginSubCommand("level")
                    .WithDescription("LOD level for the base floor; -1 = coarsest (whole-disc, no holes). Lower = finer fallback but only covers out to that level's ring extent.")
                    .WithArgs(api.ChatCommands.Parsers.Int("level"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetBaseLevel((int)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("push")
                    .WithDescription("NDC depth offset pushing the base behind the finer rings so they win where both exist (default 0.001; raise if coarse blocks poke through near the seam)")
                    .WithArgs(api.ChatCommands.Parsers.Double("ndc"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetBaseDepthPush((float)(double)a[0])))
                    .EndSubCommand()
                .EndSubCommand()
                .BeginSubCommand("asyncstitch")
                .WithDescription("Off-thread tile combine (only GL upload on render thread; cuts the movement hitch): bare=status; on; off")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.AsyncStitchStatus()))
                    .BeginSubCommand("on")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetAsyncStitch(true)))
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetAsyncStitch(false)))
                    .EndSubCommand()
                .EndSubCommand()
                .BeginSubCommand("antipop")
                .WithDescription("Ready-gated tile retirement (stops LODs flashing holes on movement): bare=status; on; off; ttl [frames]")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.AntiPopStatus()))
                    .BeginSubCommand("on")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetAntiPop(true)))
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetAntiPop(false)))
                    .EndSubCommand()
                    .BeginSubCommand("ttl")
                    .WithDescription("Force-drop a retained tile after this many frames if its replacement still isn't built (safety valve; default 90)")
                    .WithArgs(api.ChatCommands.Parsers.Int("frames"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetAntiPopFrames((int)a[0])))
                    .EndSubCommand()
                .EndSubCommand()
                .BeginSubCommand("trace")
                .WithDescription("Per-frame clipstat trace to topohorizon-trace.log (catches transient pops while moving): bare=status; on; off")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.TraceStatus()))
                    .BeginSubCommand("on")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetTrace(true)))
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetTrace(false)))
                    .EndSubCommand()
                .EndSubCommand()
                .BeginSubCommand("perf")
                .WithDescription("Slow-frame perf log to topohorizon-perf.log (only frames whose LOD render work exceeds the threshold ms; tags ring re-snaps + stitch/upload counts): bare=status; on [ms]; off")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.PerfStatus()))
                    .BeginSubCommand("on")
                    .WithArgs(api.ChatCommands.Parsers.OptionalInt("thresholdMs", 0))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetPerf(true, (int)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetPerf(false)))
                    .EndSubCommand()
                .EndSubCommand()
                .BeginSubCommand("worldedge")
                .WithDescription("Bounded-world edge fade/cull (hide the hard edge wall where the heightmap ends): bare=status; on; off; inset [blocks]; fade [blocks] (0=hard cut)")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.WorldEdgeStatus()))
                    .BeginSubCommand("on")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetWorldEdge(true)))
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetWorldEdge(false)))
                    .EndSubCommand()
                    .BeginSubCommand("inset")
                    .WithDescription("Blocks to inset the cull box inward from the world extent (per side)")
                    .WithArgs(api.ChatCommands.Parsers.Double("blocks"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetWorldEdgeInset((double)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("fade")
                    .WithDescription("Dissolve margin in blocks before the box edge (0 = hard cut)")
                    .WithArgs(api.ChatCommands.Parsers.Double("blocks"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetWorldEdgeFade((double)a[0])))
                    .EndSubCommand()
                .EndSubCommand()
                .BeginSubCommand("hillshade")
                .WithDescription("Dynamic sun hillshade on the LOD slopes (lit by the real sun, fades at night): bare=status; strength [0..]")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.HillshadeStatus()))
                    .BeginSubCommand("strength")
                    .WithDescription("Hillshade strength (0 = off; 0.6 default). Higher = deeper sun/shadow slope contrast")
                    .WithArgs(api.ChatCommands.Parsers.Double("value"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetSlopeShade((float)(double)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("debug")
                    .WithDescription("Debug view: 0=off, 1=decoded slope steepness (greyscale), 2=final vSlope multiplier")
                    .WithArgs(api.ChatCommands.Parsers.Int("mode"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetHillshadeDebug((int)a[0])))
                    .EndSubCommand()
                .EndSubCommand()
                .BeginSubCommand("aerial")
                .WithDescription("Aerial-perspective distance tint (realistic blue-shift haze): bare=status; on; off; strength [0..1]; density [v]; tint [0..1]; height [falloff]")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.AerialStatus()))
                    .BeginSubCommand("on")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetAerial(true)))
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetAerial(false)))
                    .EndSubCommand()
                    .BeginSubCommand("strength")
                    .WithDescription("Blend of the aerial model over flat fog (0..1; 0 also turns it off)")
                    .WithArgs(api.ChatCommands.Parsers.Double("value"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetAerialStrength((float)(double)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("density")
                    .WithDescription("Optical density per block (overall haze strength; default 0.0001)")
                    .WithArgs(api.ChatCommands.Parsers.Double("value"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetAerialDensity((float)(double)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("tint")
                    .WithDescription("Blue nudge of the airlight colour away from engine fog (0..1)")
                    .WithArgs(api.ChatCommands.Parsers.Double("value"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetAerialTint((float)(double)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("height")
                    .WithDescription("Air-density falloff per block of altitude (haze pools low; 0 = uniform)")
                    .WithArgs(api.ChatCommands.Parsers.Double("falloff"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetAerialHeight((float)(double)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("beta")
                    .WithDescription("Per-channel extinction ratio R G B = hue of the distance shift (default 0.23 0.45 1.0). Raise R,G toward B for a greyer/less-saturated blue; 1 1 1 = pure grey")
                    .WithArgs(api.ChatCommands.Parsers.Double("r"), api.ChatCommands.Parsers.Double("g"), api.ChatCommands.Parsers.Double("b"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetAerialBeta((float)(double)a[0], (float)(double)a[1], (float)(double)a[2])))
                    .EndSubCommand()
                .EndSubCommand()
                .BeginSubCommand("snow")
                .WithDescription("LOD snow-whitening: bare=status; on; off; strength [0..1]; line [Y]; band [blocks]; color [hex]")
                .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SnowStatus()))
                    .BeginSubCommand("on")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetSnowStrength(1f)))
                    .EndSubCommand()
                    .BeginSubCommand("off")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetSnowStrength(0f)))
                    .EndSubCommand()
                    .BeginSubCommand("auto")
                    .WithDescription("Snowline auto-tracks the live climate/season")
                    .HandleWith(_ => TextCommandResult.Success(clipmapRenderer.SetSnowAuto()))
                    .EndSubCommand()
                    .BeginSubCommand("threshold")
                    .WithDescription("Auto-mode snow temperature (deg C); tune to match the real snowline")
                    .WithArgs(api.ChatCommands.Parsers.Double("celsius"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetSnowThreshold((float)(double)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("strength")
                    .WithArgs(api.ChatCommands.Parsers.Double("value"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetSnowStrength((float)(double)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("line")
                    .WithArgs(api.ChatCommands.Parsers.Int("y"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetSnowLine((int)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("band")
                    .WithArgs(api.ChatCommands.Parsers.Int("blocks"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetSnowBand((int)a[0])))
                    .EndSubCommand()
                    .BeginSubCommand("color")
                    .WithArgs(api.ChatCommands.Parsers.Word("hex"))
                    .HandleWith(a => TextCommandResult.Success(clipmapRenderer.SetSnowColor((string)a[0])))
                    .EndSubCommand()
                .EndSubCommand();
        }

        // M4: bring the clipmap stores online at a resolved directory. ReadOnly when
        // we're reading the server's own files (co-located / single-player), so the
        // client never writes there.
        private void InitClipmapStores(ICoreClientAPI api, string dir, bool readOnly, string why)
        {
            if (clipStoresInited) return;
            clipReadOnly = readOnly;
            clipColStore.ReadOnly = readOnly;
            clipNodeStore.ReadOnly = readOnly;
            clipColStore.Init(Path.Combine(dir, "columns"));
            clipNodeStore.Init(Path.Combine(dir, "nodes"));
            clipManifest = new LodVersionManifest();
            clipManifest.Init(dir, defaultEpochIfNew: 0);   // epoch reconciled against the handshake
            clipDir = dir;
            clipStoresInited = true;
            clipmapRenderer?.RequestMeshRefresh();   // stores just came online; re-plan/re-mesh
            api.Logger.Notification(
                "[TopoHorizon] clipmap store -> {0} (readOnly={1}, {2}); local manifest epoch={3} watermark={4}",
                dir, readOnly, why, clipManifest.BaseEpoch, clipManifest.Watermark);
        }

        // Server handshake: resolve our store path (override > co-located server dir >
        // our own dataPath), Init if needed, reconcile the base epoch, then ask for
        // everything changed since our watermark.
        private void OnClipmapHandshake(LodClipmapHandshake hs)
        {
            if (!clipStoresInited)
            {
                string ov = clipConfig?.LodClipmapNodesPath;
                string dir;
                bool ro;
                if (!string.IsNullOrEmpty(ov) && Directory.Exists(ov)) { dir = ov; ro = true; }
                else if (capi.IsSinglePlayer
                         && !string.IsNullOrEmpty(hs.ServerStorePath) && Directory.Exists(hs.ServerStorePath))
                { dir = hs.ServerStorePath; ro = true; }   // same machine: read the server's dir
                else { dir = capi.GetOrCreateDataPath(Path.Combine("topo-horizon", hs.SaveId ?? "default")); ro = false; }
                InitClipmapStores(capi, dir, ro, why: "handshake");
            }
            if (clipManifest == null || clipChannel == null) return;

            // Auto-derived world box: activate the client's world-edge fade with no
            // per-world config. Independent of the base epoch (it's just the extent), so
            // apply it even if the base is stale/missing below.
            if (hs.WorldExtent != null && hs.WorldExtent.Length >= 4)
            {
                clipConfig.LodWorldExtent = hs.WorldExtent;
                string es = clipmapRenderer?.SetWorldExtent(
                    hs.WorldExtent[0], hs.WorldExtent[1], hs.WorldExtent[2], hs.WorldExtent[3]);
                if (es != null) capi.Logger.Notification("[TopoHorizon] {0}", es);
            }

            bool baseMatches = clipManifest.BaseEpoch == hs.BaseEpoch;
            if (!baseMatches && !clipReadOnly)
            {
                // Multiplayer: our downloaded base is stale (or missing) vs the
                // server's. Deltas can't apply across base builds — re-download.
                capi.Logger.Warning(
                    "[TopoHorizon] clipmap base epoch mismatch: local {0} vs server {1}. "
                    + "Download the current base pyramid (columns/ + nodes/ + clipmap-manifest.bin) into {2}. "
                    + "Far LOD will be empty/stale until then.",
                    clipManifest.BaseEpoch, hs.BaseEpoch, clipDir);
                return;
            }
            if (!baseMatches && clipReadOnly)
                clipManifest.SetEpochAndReset(hs.BaseEpoch);   // we read the server's own files; adopt its epoch

            clipChannel.SendPacket(new LodClipmapSyncRequest
            {
                BaseEpoch = clipManifest.BaseEpoch,
                HaveWatermark = clipManifest.Watermark,
            });
            capi.Logger.Notification(
                "[TopoHorizon] clipmap sync request -> server (epoch {0}, have watermark {1})",
                clipManifest.BaseEpoch, clipManifest.Watermark);
        }

        // Server delta: apply changed grids to the pyramid (Detail encodes the LOD
        // level). On the terminating batch, advance the watermark, persist (unless
        // read-only), and ask the renderer to re-mesh.
        private void OnClipmapDelta(LodClipmapDelta delta)
        {
            if (!clipStoresInited || clipPyramid == null) return;
            if (delta.Grids != null)
                foreach (var msg in delta.Grids)
                {
                    clipPyramid.Put(msg.ChunkX, msg.ChunkZ, msg.Detail, msg.ToGrid());
                    // Targeted re-mesh of just this node — NOT a global rebuild. The old
                    // per-delta RequestMeshRefresh() re-meshed the whole clipmap and was
                    // the build-time lag (a global rebuild on every settled edit).
                    clipmapRenderer?.RequestNodeInvalidation(msg.Detail, msg.ChunkX, msg.ChunkZ);
                }

            if (delta.Last)
            {
                clipManifest.AdvanceWatermark(delta.ServerWatermark);
                // Persistence is DEFERRED to disconnect (see the LeaveWorld flush). A
                // synchronous SaveAll() here rewrote a ~9 MB level-0 region + node
                // regions + the ~19 MB present.idx on the hot path PER settled edit —
                // a multi-hundred-ms freeze while building. Evicted dirty regions still
                // persist off-thread via the store worker; LeaveWorld flushes the rest.
                if (!clipReadOnly && (delta.Grids?.Count ?? 0) > 0) clipDeltasUnsaved = true;
                capi.Logger.Notification(
                    "[TopoHorizon] clipmap delta applied ({0} grids, watermark now {1})",
                    delta.Grids?.Count ?? 0, clipManifest.Watermark);
            }
        }

        private void StartDemRenderer(ICoreClientAPI api, HorizonConfig config)
        {
            string hmDir = api.GetOrCreateDataPath("Heightmaps");
            string binPath = Path.Combine(hmDir, $"{config.Name}.bin");
            string metaPath = Path.Combine(hmDir, $"{config.Name}.meta.json");

            if (!File.Exists(binPath) || !File.Exists(metaPath))
            {
                api.Logger.Warning(
                    "[TopoHorizon] No heightmap '{0}' in {1} — distant terrain rendering disabled. " +
                    "Run pipeline/build_heightmap.py to generate it, or change 'name' in topohorizon.json.",
                    config.Name, hmDir);
                return;
            }

            Heightmap map;
            try
            {
                map = Heightmap.Load(binPath, metaPath);
            }
            catch (Exception ex)
            {
                api.Logger.Error("[TopoHorizon] Failed to load heightmap '{0}': {1}",
                    config.Name, ex.Message);
                return;
            }

            api.Logger.Notification(
                "[TopoHorizon] Loaded {0}.bin: {1}×{2} blocks @ {3} m/block",
                config.Name, map.Width, map.Height, map.BlockSizeMeters);

            demRenderer = new HorizonRenderer(api, map, config);
            api.Event.RegisterRenderer(demRenderer, EnumRenderStage.Opaque);

            api.Logger.Notification("[TopoHorizon] HorizonRenderer (dem) registered for Opaque stage");
        }

        // Append one line per chat message (server messages, mod notifications, and
        // local command results) to topohorizon-chat.log. Runs on the main thread
        // from the ChatMessage event, so plain File.AppendAllText is safe. Never
        // allowed to throw -- logging must not be able to break the client.
        private void OnChatLineLog(int groupId, string message, EnumChatType chattype, string data)
        {
            if (chatLogPath == null || string.IsNullOrEmpty(message)) return;
            try
            {
                string clean = VtmlTag.Replace(message, "").Replace("\r", "").Replace("\n", " | ");
                string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
                File.AppendAllText(chatLogPath, $"{stamp} [{chattype}] g{groupId} {clean}\n");
            }
            catch { /* swallow -- diagnostics logging is best-effort */ }
        }

        public override void Dispose()
        {
            if (capi != null) capi.Event.ChatMessage -= OnChatLineLog;
            demRenderer?.Dispose();
            summaryRenderer?.Dispose();
            voxelRenderer?.Dispose();
            clipmapRenderer?.Dispose();
            debugCube?.Dispose();
            base.Dispose();
        }

        private HorizonConfig LoadConfig()
        {
            string configPath = HorizonConfig.ResolveConfigPath(capi);

            string json = null;

            if (File.Exists(configPath))
            {
                json = File.ReadAllText(configPath);
            }
            else
            {
                var asset = capi.Assets.Get(new AssetLocation("topohorizon:config/topohorizon.json"));
                if (asset != null)
                {
                    json = asset.ToText();
                    Directory.CreateDirectory(Path.GetDirectoryName(configPath));
                    File.WriteAllText(configPath, json);
                }
            }

            if (string.IsNullOrEmpty(json)) return new HorizonConfig();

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
                capi.Logger.Error("[TopoHorizon] Config parse error: {0}", ex.Message);
                return new HorizonConfig();
            }
        }
    }
}
