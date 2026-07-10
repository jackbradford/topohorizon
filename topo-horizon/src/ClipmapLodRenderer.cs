using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Vintagestory.API.Client;
using Vintagestory.API.Config;     // GamePaths.Logs (trace file)
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client;         // R28: ScreenManager.Platform (public static)
using Vintagestory.Client.NoObf;   // R28: ClientPlatformAbstract (depth-equipped FBO)

namespace TopoHorizon
{
    /// <summary>
    /// M3/P4c — clipmap node renderer. Computes a seam-anchored ring plan
    /// (<see cref="LodClipmapPlan"/>) around the camera, meshes the nodes as cuboid
    /// columns (<see cref="LodColumnMesher"/>), and draws them with the world-space
    /// protocol from <see cref="VoxelLodRenderer"/>.
    ///
    /// Evolution: R2 tile-batching (one mesh per 8×8-node tile → ~tens of draw
    /// calls), R2 disc-matched seam (√2 + Euclidean near-cutoff so the cheb square
    /// fits the real fade disc, corners included), R3 per-node CPU-mesh cache.
    ///
    /// **R4 — async meshing.** Node meshing (the expensive `BuildMesh`) runs on a
    /// background worker pool; the render thread only enqueues misses, stitches
    /// already-cached node meshes into tiles, and uploads. So movement never blocks
    /// on meshing — new leading-edge terrain streams in over a few frames (mild
    /// pop-in) while the frame rate stays smooth. Block colours are pre-resolved on
    /// the main thread into a concurrent cache (workers never touch capi). Grids are
    /// immutable once stored, so reading them off-thread is safe.
    /// </summary>
    public class ClipmapLodRenderer : IRenderer
    {
        private const int BatchBits = 3;                // 8×8 nodes per tile mesh
        private const int MaxTileBuildsPerFrame = 8;    // tile stitch + upload cap/frame (lower = fewer GL-upload bursts)
        private const int NodeCacheCap = 12000;
        // Hard cap on outstanding async mesh jobs. Each in-flight job pins its node
        // + neighbor grid refs, so an unbounded backlog during fast movement was a
        // memory-growth path; once this many are queued we stop enqueuing (tiles
        // wait, pop in as workers drain) — bounded grid pinning.
        private const int MaxInFlight = 256;

        private static readonly float DiagChunk = 32f * 1.41421356f;   // 32·√2

        private readonly ICoreClientAPI capi;
        private readonly HorizonConfig config;
        private readonly LodNodePyramid pyramid;
        private readonly int maxLevel;
        private readonly int ringWidthNodes;
        private readonly int[] explicitRingOffsets;   // seam-relative per-level outer radii (chunks); null = use formula

        private double originX, originZ;
        private bool originSet;
        private long frameCounter;

        private IShaderProgram shaderProg;
        private readonly Matrixf mvMat = new Matrixf();
        private readonly float[] clipMat = new float[16];
        private readonly float[] frustumPlanes = new float[24];

        private sealed class Tile
        {
            public MeshRef Ref;
            public int MinY, MaxY, Level;
            public float MinX, MaxX, MinZ, MaxZ;
            public int Verts, Tris;        // geometry of the stitched mesh (perf accounting)
            public readonly HashSet<(int X, int Z)> BuiltFrom = new();
            public long RetiredAtFrame;    // M3/P5b: frame this tile left `desired` (0 = active)
            // #5b: allocated GPU buffer capacity (verts/indices) of the current Ref, so a
            // re-stitch that fits can UpdateMesh (reuse the VBO) instead of Delete+Upload.
            public int CapVerts, CapIndices;
            // #5a: a stitch (off-thread combine) is in flight for this tile. While true the
            // tile is NOT counted as coverage for anti-pop unless it still has its old Ref.
            public bool Building;
            public long StitchSeq;         // matches the in-flight job; stale results are dropped
        }
        private readonly Dictionary<(int TX, int TZ, int L), Tile> tiles = new();
        // M3/P5b anti-pop: tiles that left `desired` (a ring re-snapped on movement)
        // but are KEPT DRAWN until their replacement coverage is built, then deleted --
        // so a re-snap no longer flashes a hole while the new tile streams in. Bounded:
        // only the boundary tiles currently in transition, held a few frames each.
        private readonly Dictionary<(int TX, int TZ, int L), Tile> retired = new();
        private readonly List<(int TX, int TZ, int L)> _retiredEvict = new();

        private sealed class NodeMesh
        {
            public MeshData Mesh;          // null = all-air node
            public int MinY, MaxY;
            public bool W, E, N, S;        // neighbor-resident state at build time
            public long LastUsed;
        }
        private readonly Dictionary<(int X, int Z, int L), NodeMesh> nodeCache = new();

        // --- async meshing ---
        private struct NodeJob { public int X, Z, L; public LodColumnGrid Grid, GW, GE, GN, GS; public bool W, E, N, S; }
        private struct NodeDone { public int X, Z, L; public MeshData Mesh; public int MinY, MaxY; public bool W, E, N, S; }
        private readonly ConcurrentQueue<NodeJob> jobQueue = new();
        private readonly ConcurrentQueue<NodeDone> doneQueue = new();
        private readonly SemaphoreSlim jobSem = new(0);
        private readonly HashSet<(int X, int Z, int L)> inFlight = new();   // main-thread only
        private readonly ConcurrentDictionary<int, int> colorCache = new();
        // Liquid block ids, resolved on the main thread in WarmColors (before any
        // worker meshes), then read-only — workers tag water columns with it.
        private readonly HashSet<int> liquidIds = new();
        // Bare-rock (stone/ore/mantle) block ids, resolved in WarmColors -- the riser
        // drape paints over everything EXCEPT these (and liquids), so grass/soil/sand/
        // plant slopes get the surface colour while real cliffs keep their cross-section.
        private readonly HashSet<int> rockIds = new();
        private bool drapeSoilRisers;   // initialised from config in the ctor
        private int drapeFlattenLevel;  // LOD level >= this: sides flattened to the surface look
        private Thread[] workers;
        private volatile bool workerStop;
        private bool colorsWarmed;

        private readonly List<ClipmapNode> plan = new();
        private readonly Dictionary<(int TX, int TZ, int L), List<(int X, int Z)>> desired = new();
        private readonly List<(int X, int Z)> _resident = new();
        private readonly List<(int TX, int TZ, int L)> _evict = new();
        // Reused across SYNCHRONOUS tile stitches so we don't allocate a MeshData (4
        // arrays) per built tile every frame — that per-frame garbage was the GC-hiccup
        // source. (Async stitch uses the worker-owned `stitchPool` buffers instead.)
        private readonly MeshData stitchScratch = NewStitchBuffer();
        private int[] rings;
        private int ringsSeam = -1;

        // --- #5a async tile stitching ---------------------------------------
        // The per-tile combine (memcpy of up to ~64 node meshes into one buffer) runs on
        // the existing worker pool; only the GL upload stays on the render thread. Node
        // meshes are immutable once built, so a worker reads the captured `Mesh` refs
        // off-thread safely even if nodeCache later evicts the dict entry.
        private bool asyncStitchOn;
        private struct StitchJob
        { public int TX, TZ, L, MinY, MaxY; public long Seq; public (int X, int Z)[] Members; public MeshData[] Parts; }
        private struct StitchDone
        { public int TX, TZ, L, MinY, MaxY; public long Seq; public (int X, int Z)[] Members; public MeshData Combined; }
        private readonly ConcurrentQueue<StitchJob> stitchQueue = new();
        private readonly ConcurrentQueue<StitchDone> stitchDoneQueue = new();
        // Recycled combine buffers (worker rents, main returns after upload) — bounded so
        // async stitch keeps the "no per-tile MeshData garbage" property of stitchScratch.
        private readonly ConcurrentBag<MeshData> stitchPool = new();
        private const int StitchPoolCap = 8;
        private long stitchSeq;

        // --- #1 measured level-0 (per-block column) store cap ----------------
        // The level-0 store holds full voxel columns (~54 MB/region); the clipmap only
        // meshes them in the thin per-block ring, so we size the store to the ring's
        // measured region working set (+ headroom) each frame instead of the node store's
        // whole-disc cap. See [[project-topo-horizon-anti-pop]].
        private const int Level0RegionShift = 4;   // == LodColumnStore.RegionShift (16 chunks/region)
        private int level0FixedCap;                // >0 = pinned (config escape hatch); 0 = measured
        private int level0CapCeiling;              // upper clamp = LodClientStoreRegions
        private readonly HashSet<(int X, int Z)> _level0Regions = new();
        private int lastLevel0Cap, lastLevel0Ws;

        private int lastFrameDrawn, lastFrameCulled, lastFramePending, lastTiles;
        // pending breakdown: nodata=no node on disk (phantom far-ring, expected),
        // load=node exists & is loading from disk, mesh=nodes resident but tile not
        // yet meshed, cap=ready but deferred by the per-frame build cap.
        private int lastPendNoData, lastPendLoad, lastPendMesh, lastPendCap;
        private int lastFrameGapsVis, lastFrameGapsOff;   // undrawn data tiles: on-screen (true holes) vs off-screen
        // per-frame stat trace (catches transient pops during movement)
        private bool traceOn;
        private StreamWriter traceWriter;
        // per-frame perf telemetry (slow-frame logger; .topohorizon perf). Times the
        // renderer's main-thread OnRenderFrame cost and logs ONLY frames over a
        // threshold, so movement hitches (mesh combine + GL-upload spikes, ring
        // re-snaps) leave a causal trace in topohorizon-perf.log rather than just a
        // felt stutter. Off by default; zero cost when off.
        private bool perfOn;
        private StreamWriter perfWriter;
        private double perfThresholdMs = 8.0;
        private readonly System.Diagnostics.Stopwatch perfSw = new System.Diagnostics.Stopwatch();
        private int perfFrameUploadTiles;     // tiles GL-uploaded this frame (reset each frame)
        private long perfFrameUploadVerts;    // vertices uploaded this frame
        private int perfLastPcx = int.MinValue, perfLastPcz = int.MinValue, perfLastSeam = int.MinValue;
        private long perfObservedFrames, perfLoggedFrames;
        private double perfWorstMs;
        private long lastFrameVerts, lastFrameTris;   // LOD geometry submitted this frame

        // --- demo-lod debug overlay (.topohorizon demo-lod <level> [radius]) ---
        // Renders the actual pyramid nodes around the player at a chosen level,
        // in place and on top of the real terrain, so you can inspect exactly how
        // a patch of world looks at LOD level N up close. World-anchored at call
        // time (walk around it). Built once per command on the main thread.
        private bool demoActive;
        private int demoLevel, demoRadius;
        private readonly List<MeshRef> demoMeshes = new();

        // --- R28 far-depth decouple via a depth-equipped offscreen FBO ---
        // The far LOD renders into farFbo with a pushed-out near plane (clean far
        // precision), then a composite pass draws it into the primary buffer, writing
        // engine-scale gl_FragDepth so the hardware depth-test against the scene
        // (real terrain) occludes it correctly -- no scene-depth sampling, no feedback.
        // The platform (depth-FBO API) is reached via the public static ScreenManager.Platform.
        private FrameBufferRef farFbo;
        private int farFboW, farFboH;
        private IShaderProgram compositeProg;
        private MeshRef screenQuad;
        private static readonly float[] ClearTransparent = { 0f, 0f, 0f, 0f };

        // --- Aerial perspective (live-tunable via `.topohorizon aerial ...`) ---
        private bool aerialOn;
        private float aerialStrength, aerialDensity, aerialTint, aerialHeightFalloff;
        private float aerialBetaR, aerialBetaG, aerialBetaB;
        private float? aerialBaseY;
        private float slopeShadeStrength;   // R36 dynamic hillshade strength (live)
        private float hillshadeDebug;       // R36 debug view: 0 off, 1 slope mag, 2 vSlope
        // --- World-edge fade/cull (live-tunable via `.topohorizon worldedge`) ---
        private bool worldEdgeOn;
        // True once a world box is known — from explicit LodWorldExtent config OR the
        // server's auto-derived extent (handshake, SetWorldExtent). The fade stays inert
        // without one so a fresh install on an unbounded world can't cull to a bogus box.
        private bool hasWorldExtent;
        private double worldExtMinX, worldExtMinZ, worldExtMaxX, worldExtMaxZ;
        private float worldEdgeInset, worldEdgeFade;

        // Sea-level reference (blocks) for snow/aerial/water shading: explicit config
        // override, else the loaded world's actual sea level, else 110. De-specializes
        // the old hardcoded 110 so a fresh install matches any world's sea level.
        private int SeaLevelBlock => config.SeaLevelBlockOverride ?? capi?.World?.SeaLevel ?? 110;

        // --- M3/P5a always-resident coarse base layer (live-tunable via
        // `.topohorizon base`). The base-fill level covers the whole disc under the
        // finer rings so a finer ring's transient streaming gap (the "pop-out" on
        // movement) reveals coarse ground instead of a hole. baseDepthPush pushes the
        // base BEHIND the finer rings (constant NDC offset via the shader's
        // lodDepthPush) so the sharper finer geometry wins wherever both exist. ---
        private bool baseLayerOn;
        private int baseLevelCfg;        // config value: -1 = use maxLevel
        private float baseDepthPush;
        private int lastFrameBaseLevel = -1, lastFrameBaseTiles;

        // --- M3/P5b atomic-ish anti-pop (ready-gated tile retirement; `.topohorizon
        // antipop`). On a ring re-snap the outgoing tile is retired (kept drawn) not
        // deleted, until the desired tiles covering its footprint are all built. ---
        private bool antiPopOn;
        private int antiPopRetireFrames;  // TTL safety valve (force-drop after N frames)
        private const int RetiredCap = 96;             // hard ceiling on retained tiles
        private const float RetiredDepthPush = 0.0008f; // push retired BEHIND active tiles so the incoming wins
        private bool retiredCapWarned;
        private int lastFrameRetiredDrawn;

        // --- R32 snow-whitening (live-tunable via `.topohorizon snow ...`) ---
        private float snowStrength, snowLine, snowBand;
        private float snowR, snowG, snowB;
        // R33 auto-mode: snowline tracks the live climate (recomputed periodically).
        private bool snowAuto;
        private float snowTempThreshold;
        private long lastAutoSnowFrame = long.MinValue;

        public double RenderOrder => 0.34;
        public int RenderRange => 9999;

        public ClipmapLodRenderer(ICoreClientAPI capi, HorizonConfig config,
                                  LodNodePyramid pyramid, int maxLevel, int ringWidthNodes)
        {
            this.capi = capi;
            this.config = config;
            this.pyramid = pyramid;
            this.maxLevel = Math.Max(1, maxLevel);
            this.ringWidthNodes = Math.Max(2, ringWidthNodes);

            // Optional explicit per-level ring extents override the formula.
            // Validity (strictly-increasing positive) is seam-independent, so probe
            // once here with seam 0; keep the raw offsets when valid, else warn and
            // fall through to the seam-anchored formula.
            var lvlOuter = config.LodClipmapLevelOuterChunks;
            if (lvlOuter != null && lvlOuter.Length > 0)
            {
                if (LodClipmapPlan.ExplicitRings(0, lvlOuter, this.maxLevel) != null)
                {
                    explicitRingOffsets = lvlOuter;
                    capi.Logger.Notification(
                        "[TopoHorizon] clipmap rings: explicit per-level outer radii (chunks past seam) [{0}], capped to maxLevel {1}",
                        string.Join(",", lvlOuter), this.maxLevel);
                }
                else
                {
                    capi.Logger.Warning(
                        "[TopoHorizon] LodClipmapLevelOuterChunks must be strictly-increasing positive ints; "
                        + "ignoring it and using the seam-anchored formula (ringWidth {0}).", this.ringWidthNodes);
                }
            }
            waterColorOverride = ParseHexColor(config.LodWaterColorHex);
            snowStrength = Math.Clamp(config.LodSnowStrength, 0f, 1f);
            snowLine = config.LodSnowLine;
            snowBand = Math.Max(1f, config.LodSnowBand);
            snowAuto = config.LodSnowAuto;
            snowTempThreshold = config.LodSnowTempThreshold;
            seamCompositeOn = config.LodSeamDepthComposite;
            level0VoidFill = config.LodLevel0VoidFill;
            drapeSoilRisers = config.LodDrapeSoilRisers;
            drapeFlattenLevel = config.LodDrapeFlattenLevel;
            aerialOn = config.LodAerialPerspective;
            aerialStrength = Math.Clamp(config.LodAerialStrength, 0f, 1f);
            aerialDensity = Math.Max(0f, config.LodAerialDensity);
            aerialTint = Math.Clamp(config.LodAerialTint, 0f, 1f);
            aerialHeightFalloff = Math.Max(0f, config.LodAerialHeightFalloff);
            slopeShadeStrength = Math.Max(0f, config.LodSlopeShade);
            aerialBaseY = config.LodAerialBaseY;
            var wext = config.LodWorldExtent;
            if (wext != null && wext.Length >= 4)
            { worldExtMinX = wext[0]; worldExtMinZ = wext[1]; worldExtMaxX = wext[2]; worldExtMaxZ = wext[3]; hasWorldExtent = true; }
            // Inert until a world box is known (explicit config here, or the server's
            // auto-derived extent applied later via SetWorldExtent on the handshake).
            worldEdgeOn = config.LodWorldEdge && hasWorldExtent;
            worldEdgeInset = (float)config.LodWorldEdgeInset;
            worldEdgeFade = (float)config.LodWorldEdgeFade;
            baseLayerOn = config.LodBaseLayer;
            baseLevelCfg = config.LodBaseLevel;
            baseDepthPush = Math.Max(0f, config.LodBaseDepthPush);
            antiPopOn = config.LodAntiPop;
            antiPopRetireFrames = Math.Max(1, config.LodAntiPopRetireFrames);
            asyncStitchOn = config.LodAsyncStitch;
            level0FixedCap = Math.Max(0, config.LodLevel0StoreRegions);
            level0CapCeiling = Math.Max(8, config.LodClientStoreRegions);
            var beta = config.LodAerialBeta;
            aerialBetaR = beta != null && beta.Length > 0 ? Math.Max(0f, beta[0]) : 0.23f;
            aerialBetaG = beta != null && beta.Length > 1 ? Math.Max(0f, beta[1]) : 0.45f;
            aerialBetaB = beta != null && beta.Length > 2 ? Math.Max(0f, beta[2]) : 1.0f;
            SetSnowColorRgb(ParseHexColor(config.LodSnowColorHex) is int sc && sc >= 0 ? sc : 0xF2F6FB);
            capi.Event.ReloadShader += LoadShader;
            LoadShader();
            StartWorkers();
        }

        private void StartWorkers()
        {
            int n = Math.Min(3, Math.Max(1, Environment.ProcessorCount - 2));
            workers = new Thread[n];
            for (int i = 0; i < n; i++)
            {
                workers[i] = new Thread(WorkerLoop)
                { IsBackground = true, Name = "TopoHorizon-ClipMesher", Priority = ThreadPriority.BelowNormal };
                workers[i].Start();
            }
        }

        private void WorkerLoop()
        {
            while (!workerStop)
            {
                jobSem.Wait();
                if (workerStop) return;
                if (!jobQueue.TryDequeue(out var job))
                {
                    // No node-mesh job pending — node meshing has priority (it gates
                    // every tile); otherwise drain a tile-stitch combine off-thread (#5a).
                    if (stitchQueue.TryDequeue(out var sjob)) RunStitchJob(sjob);
                    continue;
                }
                MeshData mesh = null;
                try
                {
                    var nb = new LodNeighbors { West = job.GW, East = job.GE, North = job.GN, South = job.GS };
                    // Level 0 is raw chunk columns (the fold only void-fills levels
                    // ≥1), so it carries real underground caves. The legacy fix void-
                    // filled them (sealing caves but collapsing overhangs). Exterior-
                    // shell Step 1: when level0VoidFill is off, leave the raw gaps and
                    // let the depth-FBO self-occlusion resolve the caves, preserving
                    // overhangs. Higher levels are already void-filled in storage.
                    var grid = (job.L == 0 && level0VoidFill) ? LodColumnDownsampler.FillVoids(job.Grid) : job.Grid;
                    mesh = LodColumnMesher.BuildMesh(grid, originX, originZ, ColorFromCache, nb, default, IsLiquidCached, config.LodSlopeShade, config.LodHeightMesh, config.LodAmbientOcclusion, config.LodFractionalHeight, DrapeSurfaceArg, drapeFlattenLevel);
                }
                catch { mesh = null; }
                int minY = int.MaxValue, maxY = int.MinValue;
                foreach (var seg in job.Grid.Segments) { if (seg.BottomY < minY) minY = seg.BottomY; if (seg.TopY > maxY) maxY = seg.TopY; }
                if (minY > maxY) { minY = 0; maxY = 0; }
                doneQueue.Enqueue(new NodeDone
                {
                    X = job.X, Z = job.Z, L = job.L,
                    Mesh = (mesh != null && mesh.VerticesCount > 0) ? mesh : null,
                    MinY = minY, MaxY = maxY, W = job.W, E = job.E, N = job.N, S = job.S,
                });
            }
        }

        // #5a: combine a tile's captured node meshes into one buffer off the main thread.
        // Renting from stitchPool (or allocating only when the pool is empty) keeps the
        // steady-state allocation-free, like the synchronous stitchScratch path.
        private void RunStitchJob(StitchJob sj)
        {
            MeshData buf = stitchPool.TryTake(out var b) ? b : NewStitchBuffer();
            buf.Clear();
            try
            {
                if (sj.Parts != null)
                    foreach (var p in sj.Parts)
                        if (p != null && p.VerticesCount > 0) buf.AddMeshData(p);
            }
            catch { /* drop a bad combine; the tile re-enqueues next frame */ }
            stitchDoneQueue.Enqueue(new StitchDone
            {
                TX = sj.TX, TZ = sj.TZ, L = sj.L, Seq = sj.Seq,
                MinY = sj.MinY, MaxY = sj.MaxY, Members = sj.Members, Combined = buf,
            });
        }

        // Combine-buffer factory (matches the synchronous stitchScratch geometry layout:
        // xyz + rgba + flags + indices; no normals/uv). Static so workers can allocate
        // one without touching capi.
        private static MeshData NewStitchBuffer() => new(16384, 24576, false, false, true, true);

        private int ColorFromCache(int blockId) => colorCache.TryGetValue(blockId, out var c) ? c : 0x808080;
        private bool IsLiquidCached(int blockId) => liquidIds.Contains(blockId);
        // Drape classifier handed to the mesher (method group -> no Func cast needed).
        // Drape ANY surface that isn't bare rock or liquid (grass/soil/sand/gravel/plant)
        // -- robust where a vegetated surface is a grass PLANT or a grass-tinted soil
        // variant rather than the bare Soil material. Live flag, so a toggle re-meshes.
        private bool DrapeSurfaceArg(int blockId) => drapeSoilRisers && !rockIds.Contains(blockId) && !liquidIds.Contains(blockId);

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            EntityPlayer entity = capi.World?.Player?.Entity;
            if (entity == null || shaderProg == null || pyramid == null) return;
            frameCounter++;
            if (perfOn) { perfSw.Restart(); perfFrameUploadTiles = 0; perfFrameUploadVerts = 0; }

            // M4: a delta sync (connect-time catch-up or a real-time edit) updated
            // the underlying pyramid grids off the render thread. Drop cached meshes
            // so the affected nodes re-mesh from the fresh data. DEBOUNCED: only rebuild
            // once the deltas stop arriving for MeshRefreshDebounceFrames, so a burst
            // (or a flood) can't tear down the mesh set every frame. Full re-mesh is
            // heavy but edits are infrequent; per-region targeting is a later polish
            // (see doc/planning.lod-distribution-sync.md §9).
            if (meshRefreshRequested && frameCounter - meshRefreshReqFrame >= MeshRefreshDebounceFrames)
            { meshRefreshRequested = false; InvalidateMeshes(); }
            DrainNodeInvalidations();   // M4: cheap targeted re-mesh of edited nodes

            // Engine shaders aren't loaded when our renderer is constructed and the
            // ReloadShader event doesn't fire on initial world load, so patch the
            // real-chunk edge fade lazily here — by the first render frame
            // chunkopaque is loaded and is the live instance the engine draws with.
            if (!edgeFadePatched) PatchTerrainEdgeFade();

            int pcx = (int)Math.Floor(entity.CameraPos.X / 32.0);
            int pcz = (int)Math.Floor(entity.CameraPos.Z / 32.0);
            if (!originSet) { originX = pcx * 32.0; originZ = pcz * 32.0; originSet = true; }
            if (!colorsWarmed) WarmColors(entity.Pos.AsBlockPos);

            // R33: auto snow follows the live climate -- recompute the snowline ~1x/sec
            // (and immediately on connect / after a force-sentinel). The sentinel is
            // negative (long.MinValue), so test it BEFORE the subtraction: frameCounter
            // - long.MinValue overflows to a negative value, which made the >= 60 gate
            // never fire -- auto-snow never ran and the snowline stuck at the default.
            if (snowAuto && (lastAutoSnowFrame < 0 || frameCounter - lastAutoSnowFrame >= 60))
            {
                UpdateAutoSnow(entity);
                lastAutoSnowFrame = frameCounter;
            }

            // Drain completed node meshes from the workers.
            while (doneQueue.TryDequeue(out var d))
            {
                nodeCache[(d.X, d.Z, d.L)] = new NodeMesh
                { Mesh = d.Mesh, MinY = d.MinY, MaxY = d.MaxY, W = d.W, E = d.E, N = d.N, S = d.S, LastUsed = frameCounter };
                inFlight.Remove((d.X, d.Z, d.L));
            }

            // #5a: drain off-thread tile combines and do the (main-thread-only) GL upload.
            // Apply only if the tile still exists and the combine isn't stale (a newer
            // re-stitch superseded it). The freshly combined buffer is recycled either way.
            while (stitchDoneQueue.TryDequeue(out var sd))
            {
                var sk = (sd.TX, sd.TZ, sd.L);
                Tile st = tiles.TryGetValue(sk, out var at) ? at
                        : (retired.TryGetValue(sk, out var rt) ? rt : null);
                if (st != null && st.StitchSeq == sd.Seq)
                {
                    TileAabbXZ(sk, out st.MinX, out st.MinZ, out st.MaxX, out st.MaxZ);
                    st.MinY = sd.MinY; st.MaxY = sd.MaxY; st.Level = sd.L;
                    UploadTileMesh(st, sd.Combined);
                    st.BuiltFrom.Clear();
                    if (sd.Members != null) foreach (var m in sd.Members) st.BuiltFrom.Add(m);
                    st.Building = false;
                }
                sd.Combined.Clear();
                if (stitchPool.Count < StitchPoolCap) stitchPool.Add(sd.Combined);
            }

            int viewDist = ResolveViewDist();
            int seamBlocks = Math.Max(32, viewDist - Math.Max(0, config.LodFogOverlapBlocks));
            int seam = Math.Max(1, (int)(seamBlocks / DiagChunk));   // /√2 — fit the cheb square inside the real disc

            if (rings == null || seam != ringsSeam)
            {
                rings = explicitRingOffsets != null
                    ? LodClipmapPlan.ExplicitRings(seam, explicitRingOffsets, maxLevel)
                    : LodClipmapPlan.SeamAnchoredRings(seam, ringWidthNodes, maxLevel);
                ringsSeam = seam;
            }

            // M3/P5a: the coarse base floor fills the whole disc under the finer
            // rings (Compute pulls this level's inner hole in to the seam). -1 = off.
            int baseFill = baseLayerOn ? ResolveBaseLevel() : -1;
            lastFrameBaseLevel = baseFill;

            plan.Clear();
            LodClipmapPlan.Compute(pcx, pcz, seam, rings, plan, baseFill);

            // #1: size the level-0 (per-block column) store to the ring's MEASURED region
            // working set. Only level-0 nodes (== chunks) page the heavy ~54 MB column
            // regions; the ring touches a handful, so cap to (workingSet + headroom) and
            // let the LRU trim the rest instead of over-retaining ~3.5 GB behind the
            // player. Headroom (>= 8 regions) covers the leading-edge loads + neighbour
            // fringe during movement, so the cap always exceeds the live need (no thrash).
            if (level0FixedCap > 0) { pyramid.SetLevel0Cap(level0FixedCap); lastLevel0Cap = level0FixedCap; lastLevel0Ws = -1; }
            else
            {
                _level0Regions.Clear();
                foreach (var n in plan)
                    if (n.Level == 0) _level0Regions.Add((n.NodeX >> Level0RegionShift, n.NodeZ >> Level0RegionShift));
                int ws = _level0Regions.Count;
                int target = Math.Clamp(ws + Math.Max(8, ws / 2), 8, level0CapCeiling);
                pyramid.SetLevel0Cap(target);
                lastLevel0Cap = target; lastLevel0Ws = ws;
            }

            foreach (var kv in desired) kv.Value.Clear();
            foreach (var n in plan)
            {
                var tk = (n.NodeX >> BatchBits, n.NodeZ >> BatchBits, n.Level);
                if (!desired.TryGetValue(tk, out var list)) { list = new List<(int, int)>(); desired[tk] = list; }
                list.Add((n.NodeX, n.NodeZ));
            }

            float nearCutoff = EffectiveNearCutoff(viewDist);
            float nearCutoffSq = nearCutoff * nearCutoff;
            float camX = (float)(entity.CameraPos.X - originX);
            float camZ = (float)(entity.CameraPos.Z - originZ);

            _evict.Clear();
            foreach (var kv in tiles)
                if (!desired.TryGetValue(kv.Key, out var l) || l.Count == 0) _evict.Add(kv.Key);
            foreach (var k in _evict)
            {
                var t = tiles[k];
                tiles.Remove(k);
                // M3/P5b: instead of deleting on the spot (which flashes a hole until
                // the replacement streams in), retire the tile -- keep its mesh and
                // draw it until CollectRetired confirms the new coverage is built. A
                // null-mesh (all-air) tile has nothing to keep on screen, so drop it.
                if (antiPopOn && t.Ref != null)
                {
                    t.RetiredAtFrame = frameCounter;
                    if (retired.TryGetValue(k, out var old) && old.Ref != null && old != t)
                        capi.Render.DeleteMesh(old.Ref);
                    retired[k] = t;
                }
                else if (t.Ref != null) capi.Render.DeleteMesh(t.Ref);
            }
            _evict.Clear();
            foreach (var kv in desired) if (kv.Value.Count == 0) _evict.Add(kv.Key);
            foreach (var k in _evict) desired.Remove(k);

            // Enqueue misses (async), stitch tiles whose nodes are all cached.
            int jobBudget = Math.Max(1, config.LodClipmapMeshBudgetPerFrame);
            int enqueued = 0, builtTiles = 0, pending = 0;
            int pendNoData = 0, pendLoad = 0, pendMesh = 0, pendCap = 0;
            int gapsVis = 0, gapsOff = 0;
            foreach (var kv in desired)
            {
                var key = kv.Key;
                var members = kv.Value;

                TileAabbXZ(key, out float minx, out float minz, out float maxx, out float maxz);
                if (TileInsideNearDisc(minx, minz, maxx, maxz, camX, camZ, nearCutoffSq)) continue;

                _resident.Clear();
                bool hasData = false;
                foreach (var m in members)
                {
                    if (pyramid.TryGetIfResident(m.X, m.Z, key.L, out var g) && g != null) { _resident.Add(m); hasData = true; }
                    else { if (pyramid.Has(m.X, m.Z, key.L)) { pyramid.ScheduleLoad(m.X, m.Z, key.L); pendLoad++; hasData = true; } else pendNoData++; pending++; }
                }
                // Direct visible-hole gauge: the area has terrain data and is not
                // near-disc-culled, yet no drawable mesh exists for this key -- neither a
                // built tile nor an antipop-retained one. That IS a popped-out band. It
                // catches level-transition holes that antipop's key-exact retention can't
                // cover (old level retired under a different key). Ignores frustum, so an
                // upper bound, but 0 means definitely no holes.
                bool drawable = (tiles.TryGetValue(key, out var cur) && cur.Ref != null)
                             || (retired.TryGetValue(key, out var rcur) && rcur.Ref != null);
                if (hasData && !drawable)
                {
                    // frustumPlanes are from last frame (extracted after this loop) -- fine
                    // for a diagnostic. Tile not built yet so no real Y; use a wide column
                    // (-50..1000 covers portland2 relief) so it's an on-screen XZ test.
                    if (AabbInFrustum(minx, -50f, minz, maxx, 1000f, maxz)) gapsVis++; else gapsOff++;
                }
                if (_resident.Count == 0) continue;

                bool have = tiles.TryGetValue(key, out var tile);
                // M3/P5b: this key is desired again after being retired (camera
                // crossed the boundary back) -- reactivate the retained tile instead
                // of rebuilding it. SameSet below still re-stitches if its node set
                // changed while retired.
                if (!have && retired.TryGetValue(key, out tile))
                { tile.RetiredAtFrame = 0; tiles[key] = tile; retired.Remove(key); have = true; }
                // Decide whether this tile needs a (re)stitch. BuiltFrom is authoritative:
                // it reflects the node set of the CURRENTLY uploaded Ref. While a stitch is
                // in flight (Building) we wait for it; if the set changed meanwhile, the
                // result applies, then next frame !SameSet triggers the corrective rebuild.
                bool needBuild;
                if (!have) needBuild = true;
                else if (tile.Building) needBuild = false;
                else needBuild = !SameSet(tile.BuiltFrom, _resident);
                if (!needBuild) continue;

                bool allReady = true;
                foreach (var m in _resident)
                {
                    if (NodeCacheValid(m.X, m.Z, key.L)) continue;
                    allReady = false;
                    var nk = (m.X, m.Z, key.L);
                    if (!inFlight.Contains(nk) && enqueued < jobBudget && inFlight.Count < MaxInFlight
                        && EnqueueNodeJob(m.X, m.Z, key.L)) enqueued++;
                }
                if (!allReady) { pending += _resident.Count; pendMesh += _resident.Count; continue; }
                if (builtTiles >= MaxTileBuildsPerFrame) { pending += _resident.Count; pendCap += _resident.Count; continue; }
                if (!have) { tile = new Tile { Level = key.L }; tiles[key] = tile; }
                if (asyncStitchOn) EnqueueStitch(tile, key, _resident);
                else StitchTile(tile, key, _resident);
                builtTiles++;
            }

            CollectRetired(camX, camZ, nearCutoffSq);
            EvictNodeCache();

            // --- render (mirrors VoxelLodRenderer's protocol) ---
            mvMat.Identity()
                 .Set(capi.Render.CameraMatrixOrigin)
                 .Translate((float)(originX - entity.CameraPos.X),
                            (float)(0 - entity.CameraPos.Y),
                            (float)(originZ - entity.CameraPos.Z));
            // R21: the engine's projection far clip plane is sized for VS's normal
            // view distance, far short of our ~48 km LOD horizon. Distant LOD past it
            // gets clipped -- and our depth-bias clamp (clipPos.z = min(..)) FLATTENS
            // the beyond-far part onto the far plane (a view-perpendicular grey
            // "slice" that swings with the camera, since the far plane cuts by
            // along-axis depth = dist*cos(angle), not Euclidean distance). Push the
            // far plane out for the LOD pass so the whole horizon is contained. Used
            // for BOTH the uniform and the frustum extraction (else we'd cull the very
            // tiles we want to draw). LodFarPlaneBlocks <= 0 disables (engine proj).
            float[] proj = ExtendFarPlane(capi.Render.CurrentProjectionMatrix, config.LodFarPlaneBlocks);
            MultiplyMat4(clipMat, proj, mvMat.Values);
            ExtractFrustumPlanes(clipMat);

            // R27 far-depth decouple: render the LOD in two passes -- a near 'seam'
            // pass with the engine projection (keeps the dither + real-vs-LOD order)
            // up to farBoundary, and a far pass beyond it with a pushed-out near plane
            // (projFar) for far better depth precision (kills the km-scale z-fight).
            // farBoundary sits just past the real edge so the far pass never has to
            // depth-order against real terrain. Frustum side planes are FOV-only, so
            // the near-pass frustum culls both passes fine.
            // R34 unified seam composite (takes precedence over R27 decouple): render
            // the WHOLE LOD into the FBO and composite per-fragment. EnsureFarFbo() is
            // gated last so a not-yet-ready platform falls back to the shared-buffer path.
            bool seamComposite = seamCompositeOn && ScreenManager.Platform != null
                && compositeProg != null && screenQuad != null && EnsureFarFbo();
            bool decouple = !seamComposite && config.LodFarDepthDecouple && ScreenManager.Platform != null;
            float farBoundary = decouple ? viewDist * Math.Max(1.0f, config.LodFarDepthBoundaryFrac) : 0f;
            float[] projFar = (decouple || seamComposite)
                ? SetNearFar(capi.Render.CurrentProjectionMatrix, config.LodFarNearPlane, config.LodFarPlaneBlocks)
                : null;

            float dayBrightness = Math.Max(
                capi.World?.Calendar?.DayLightStrength ?? 1f,
                (capi.World?.Calendar?.MoonLightStrength ?? 0f) * 0.3f);
            var fogColor = capi.Render.FogColor;
            float fogR = fogColor?.R ?? 0.7f, fogG = fogColor?.G ?? 0.7f, fogB = fogColor?.B ?? 0.8f;

            shaderProg.Use();
            capi.Render.GLEnableDepthTest();
            capi.Render.GLDepthMask(true);
            capi.Render.GlToggleBlend(false);
            shaderProg.UniformMatrix("projectionMatrix", proj);
            shaderProg.UniformMatrix("modelViewMatrix", mvMat.Values);
            shaderProg.Uniform("dayBrightness", dayBrightness);
            shaderProg.Uniform("fogColor", new Vec3f(fogR, fogG, fogB));
            shaderProg.Uniform("fogMin", capi.Render.FogMin);
            shaderProg.Uniform("fogDensity", capi.Render.FogDensity);
            shaderProg.Uniform("fogScale", Math.Max(0f, config.LodFogScale));
            shaderProg.Uniform("nearCutoff", nearCutoff);
            shaderProg.Uniform("farCutoff", farBoundary);   // R27: near pass stops here (0 = off, single pass)
            shaderProg.Uniform("seaLevel", (float)SeaLevelBlock);
            shaderProg.Uniform("waterCutoff",
                config.LodCullUnderwaterInDisc ? viewDist * config.LodWaterCutoffFrac : 0f);
            shaderProg.Uniform("cameraOffsetXZ",
                new Vec2f((float)(originX - entity.CameraPos.X), (float)(originZ - entity.CameraPos.Z)));
            shaderProg.Uniform("biasThreshold", viewDist * 0.85f);
            shaderProg.Uniform("biasFadeWidth", viewDist * 0.04f);
            shaderProg.Uniform("topOnlyBias", 1.0f);
            shaderProg.Uniform("hideSides", 0.0f);
            shaderProg.Uniform("flatShade", 0.0f);
            shaderProg.Uniform("realOverLod", 0.0f);
            shaderProg.Uniform("lodDepthPush", 0.0f);   // demo-lod only; 0 for the horizon
            shaderProg.Uniform("snowStrength", snowStrength);   // R32 snow (persists for the far/demo passes too)
            shaderProg.Uniform("snowLine", snowLine);
            shaderProg.Uniform("snowBand", snowBand);
            shaderProg.Uniform("snowColor", new Vec3f(snowR, snowG, snowB));
            // Aerial perspective: airlight derived from the engine fog colour (tracks
            // day/night/weather) nudged toward blue so distant terrain melts into a
            // realistic haze rather than a flat grey. Set before the seam-composite
            // branch so it persists into the FBO + demo passes.
            float aerialT = aerialOn ? aerialStrength : 0f;
            float airR = fogR * (1f - aerialTint * 0.30f);
            float airG = fogG * (1f - aerialTint * 0.10f);
            float airB = fogB * (1f + aerialTint * 0.40f);
            float aerialBase = aerialBaseY ?? SeaLevelBlock;
            shaderProg.Uniform("aerialStrength", aerialT);
            shaderProg.Uniform("aerialDensity", aerialDensity);
            shaderProg.Uniform("aerialBeta", new Vec3f(aerialBetaR, aerialBetaG, aerialBetaB));
            shaderProg.Uniform("aerialAirColor", new Vec3f(airR, airG, airB));
            shaderProg.Uniform("aerialHeightFalloff", aerialHeightFalloff);
            shaderProg.Uniform("aerialBaseY", aerialBase);

            // R36 dynamic hillshade: live sun direction + strength so far slopes light
            // with the real time of day (golden-hour rake light), fading flat at night.
            // Set with the aerial block so it persists into the FBO + demo passes.
            var sunPos = capi.World.Calendar.SunPositionNormalized;
            float sunLen = (float)Math.Sqrt(sunPos.X * sunPos.X + sunPos.Y * sunPos.Y + sunPos.Z * sunPos.Z);
            Vec3f sunN = sunLen > 1e-4f
                ? new Vec3f(sunPos.X / sunLen, sunPos.Y / sunLen, sunPos.Z / sunLen)
                : new Vec3f(-0.455f, 0.766f, -0.455f);
            shaderProg.Uniform("sunDir", sunN);
            shaderProg.Uniform("slopeShade", slopeShadeStrength);
            shaderProg.Uniform("dbgHillshade", hillshadeDebug);

            // World-edge fade/cull: box inset from the world extent, expressed relative
            // to the mesh origin (small numbers -> fp32-safe in the shader).
            shaderProg.Uniform("worldEdgeOn", worldEdgeOn ? 1f : 0f);
            shaderProg.Uniform("worldEdgeMin", new Vec2f(
                (float)(worldExtMinX + worldEdgeInset - originX),
                (float)(worldExtMinZ + worldEdgeInset - originZ)));
            shaderProg.Uniform("worldEdgeMax", new Vec2f(
                (float)(worldExtMaxX - worldEdgeInset - originX),
                (float)(worldExtMaxZ - worldEdgeInset - originZ)));
            shaderProg.Uniform("worldEdgeFade", worldEdgeFade);
            shaderProg.Uniform("camY", (float)entity.CameraPos.Y);

            int drawn = 0, culled = 0, baseTilesDrawn = 0;
            long drawnVerts = 0, drawnTris = 0;   // summed over the active (mutually-exclusive) primary pass
            // M3/P5a: push the coarse base level BEHIND the finer rings (constant NDC
            // offset) so the sharper finer geometry wins wherever both are present;
            // the base then only shows through the finer rings' transient gaps. 0 for
            // every non-base tile (must be set per tile so a base tile's push doesn't
            // leak to the next non-base tile drawn with the same program).
            float BasePush(Tile t) => (baseLayerOn && t.Level == baseFill) ? -baseDepthPush : 0f;
            // M3/P5b: draw the retained (outgoing) tiles BEHIND the active ones (pushed
            // back in NDC) so any built active tile wins where they overlap and the
            // retained copy only shows through the active set's transient gaps. Same
            // frustum/near-disc cull as the active pass. Returns how many it drew.
            int DrawRetiredTiles(bool nearDiscCull)
            {
                if (!antiPopOn || retired.Count == 0) return 0;
                int n = 0;
                shaderProg.Uniform("lodDepthPush", -RetiredDepthPush);
                foreach (var kv in retired)
                {
                    var t = kv.Value;
                    if (t.Ref == null) continue;
                    if (nearDiscCull && TileInsideNearDisc(t.MinX, t.MinZ, t.MaxX, t.MaxZ, camX, camZ, nearCutoffSq)) continue;
                    if (!AabbInFrustum(t.MinX, t.MinY - 1f, t.MinZ, t.MaxX, t.MaxY + 1f, t.MaxZ)) continue;
                    capi.Render.RenderMesh(t.Ref);
                    n++;
                }
                return n;
            }
            if (seamComposite)
            {
                // R34: render the WHOLE LOD into the depth-FBO with the pushed-near
                // projection (clean far precision, isolated from the scene depth), then
                // composite per-fragment so the hardware depth-test interleaves it with
                // real terrain at the seam. No engine-projection near pass and no
                // per-vertex depth bias -- the composite owns real-vs-LOD ordering. Keep
                // the inner-disc hole (nearCutoff) and the water cull (set above); they
                // are about coverage, not depth.
                var platform = ScreenManager.Platform;
                platform.LoadFrameBuffer(farFbo);
                platform.ClearFrameBuffer(farFbo, ClearTransparent, clearDepthBuffer: true, clearColorBuffers: true);
                capi.Render.GLEnableDepthTest();
                capi.Render.GLDepthMask(true);
                capi.Render.GlToggleBlend(false);
                shaderProg.UniformMatrix("projectionMatrix", projFar);
                shaderProg.Uniform("farCutoff", 0f);          // no split; whole horizon into the FBO
                shaderProg.Uniform("biasThreshold", 0.001f);  // tiny +ve -> biasFar fades the per-vertex bias to 0 (clean FBO depth for recovery)
                foreach (var kv in tiles)
                {
                    var t = kv.Value;
                    if (t.Ref == null) continue;
                    if (TileInsideNearDisc(t.MinX, t.MinZ, t.MaxX, t.MaxZ, camX, camZ, nearCutoffSq)) { culled++; continue; }
                    if (!AabbInFrustum(t.MinX, t.MinY - 1f, t.MinZ, t.MaxX, t.MaxY + 1f, t.MaxZ)) { culled++; continue; }
                    shaderProg.Uniform("lodDepthPush", BasePush(t));
                    capi.Render.RenderMesh(t.Ref);
                    drawn++; drawnVerts += t.Verts; drawnTris += t.Tris;
                    if (t.Level == baseFill) baseTilesDrawn++;
                }
                lastFrameRetiredDrawn = DrawRetiredTiles(nearDiscCull: true);
                shaderProg.Stop();
                platform.LoadFrameBuffer(EnumFrameBuffer.Primary);   // restore scene buffer
                CompositeSeam(viewDist, projFar);
                shaderProg.Use();   // re-bind the LOD shader for the demo pass below
            }
            else
            {
                foreach (var kv in tiles)
                {
                    var t = kv.Value;
                    if (t.Ref == null) continue;
                    if (TileInsideNearDisc(t.MinX, t.MinZ, t.MaxX, t.MaxZ, camX, camZ, nearCutoffSq)) { culled++; continue; }
                    if (!AabbInFrustum(t.MinX, t.MinY - 1f, t.MinZ, t.MaxX, t.MaxY + 1f, t.MaxZ)) { culled++; continue; }
                    shaderProg.Uniform("lodDepthPush", BasePush(t));
                    capi.Render.RenderMesh(t.Ref);
                    drawn++; drawnVerts += t.Verts; drawnTris += t.Tris;
                    if (t.Level == baseFill) baseTilesDrawn++;
                }
                lastFrameRetiredDrawn = DrawRetiredTiles(nearDiscCull: true);

                // R28 far pass: render the far LOD (beyond farBoundary) into our own
                // depth-FBO with the pushed-near projection (clean far precision), then
                // composite it into the primary with a hardware depth-test so real terrain
                // occludes it correctly. Replaces the R27 shared-buffer attempt (whose
                // pushed depth was incomparable to the scene -> the grey overdraw band).
                if (decouple && projFar != null && compositeProg != null && screenQuad != null && EnsureFarFbo())
                {
                    var platform = ScreenManager.Platform;
                    platform.LoadFrameBuffer(farFbo);
                    platform.ClearFrameBuffer(farFbo, ClearTransparent, clearDepthBuffer: true, clearColorBuffers: true);
                    capi.Render.GLEnableDepthTest();
                    capi.Render.GLDepthMask(true);
                    capi.Render.GlToggleBlend(false);
                    shaderProg.UniformMatrix("projectionMatrix", projFar);
                    shaderProg.Uniform("nearCutoff", farBoundary);
                    shaderProg.Uniform("farCutoff", 0f);
                    foreach (var kv in tiles)
                    {
                        var t = kv.Value;
                        if (t.Ref == null) continue;
                        if (!AabbInFrustum(t.MinX, t.MinY - 1f, t.MinZ, t.MaxX, t.MaxY + 1f, t.MaxZ)) continue;
                        shaderProg.Uniform("lodDepthPush", BasePush(t));
                        capi.Render.RenderMesh(t.Ref);
                        drawn++;
                        if (t.Level == baseFill) baseTilesDrawn++;
                    }
                    DrawRetiredTiles(nearDiscCull: false);   // far pass: shader nearCutoff=farBoundary trims the near fragments
                    shaderProg.Stop();
                    platform.LoadFrameBuffer(EnumFrameBuffer.Primary);   // restore scene buffer
                    CompositeFarFbo(viewDist);
                    shaderProg.Use();   // re-bind the LOD shader for the demo pass below
                }
            }

            // demo-lod overlay: draw the chosen-level nodes around the player ON TOP
            // of the real terrain (no near/water cull; pushed toward the camera so it
            // wins the depth test). World-anchored, so the meshes use the same
            // origin/mvMat as the horizon. Uses the near (engine) projection.
            if (demoActive && demoMeshes.Count > 0)
            {
                shaderProg.UniformMatrix("projectionMatrix", proj);
                shaderProg.Uniform("nearCutoff", 0f);
                shaderProg.Uniform("farCutoff", 0f);
                shaderProg.Uniform("waterCutoff", 0f);
                shaderProg.Uniform("lodDepthPush", 0.0008f);
                foreach (var mr in demoMeshes) if (mr != null) capi.Render.RenderMesh(mr);
            }

            shaderProg.Stop();
            lastFrameDrawn = drawn; lastFrameCulled = culled; lastFramePending = pending; lastTiles = tiles.Count;
            lastFrameVerts = drawnVerts; lastFrameTris = drawnTris; lastFrameBaseTiles = baseTilesDrawn;
            lastPendNoData = pendNoData; lastPendLoad = pendLoad; lastPendMesh = pendMesh; lastPendCap = pendCap;
            lastFrameGapsVis = gapsVis; lastFrameGapsOff = gapsOff;

            if (perfOn)
            {
                perfSw.Stop();
                double perfMs = perfSw.Elapsed.TotalMilliseconds;
                bool resnap = pcx != perfLastPcx || pcz != perfLastPcz || seam != perfLastSeam;
                perfLastPcx = pcx; perfLastPcz = pcz; perfLastSeam = seam;
                perfObservedFrames++;
                if (perfMs > perfWorstMs) perfWorstMs = perfMs;
                if (perfMs >= perfThresholdMs && perfWriter != null)
                {
                    perfLoggedFrames++;
                    try
                    {
                        perfWriter.WriteLine(
                            $"{DateTime.Now:HH:mm:ss.fff} f{frameCounter} {perfMs:F1}ms"
                            + $"{(resnap ? " RESNAP" : "")} chunk=({pcx},{pcz}) seam={seam} "
                            + $"built={builtTiles} enq={enqueued} up={perfFrameUploadTiles}t/{perfFrameUploadVerts:N0}v "
                            + $"pending={pending} drawn={drawn} tris={drawnTris:N0} gaps={gapsVis}");
                    }
                    catch { /* best-effort; stop logging on write failure */ perfOn = false; }
                }
            }

            if (traceOn && traceWriter != null)
            {
                try { traceWriter.WriteLine($"{DateTime.Now:HH:mm:ss.fff} f{frameCounter} {DumpStats()}"); }
                catch { /* best-effort; stop tracing on write failure */ traceOn = false; }
            }
        }

        // Pre-resolve every block's colour on the main thread so workers never call
        // capi. Uses the player's pos as the climate-tint reference (uniform across
        // the world — fine for distant LOD).
        private void WarmColors(BlockPos pos)
        {
            var blocks = capi.World?.Blocks;
            if (blocks == null) return;
            foreach (var b in blocks)
            {
                if (b == null) continue;
                try { colorCache[b.BlockId] = ColorFor(b.BlockId, pos); } catch { }
                var mat = b.BlockMaterial;
                if (mat == EnumBlockMaterial.Liquid) liquidIds.Add(b.BlockId);
                else if (mat == EnumBlockMaterial.Stone || mat == EnumBlockMaterial.Ore || mat == EnumBlockMaterial.Mantle)
                    rockIds.Add(b.BlockId);
            }
            colorsWarmed = true;
        }

        // Build (or clear) the demo-lod overlay: load the actual pyramid nodes in a
        // (2*radius+1)^2 block at `level` around the player, mesh them with the real
        // render pipeline, and upload. level < 0 clears it. Runs on the main thread
        // (blocking disk loads + GL upload) -- a one-shot hitch on command, fine for
        // a debug tool. Returns a status string for the chat result.
        public string SetDemoLod(int level, int radius)
        {
            foreach (var mr in demoMeshes) if (mr != null) capi.Render.DeleteMesh(mr);
            demoMeshes.Clear();
            demoActive = false;
            if (level < 0) return "demo-lod OFF";

            level = Math.Min(level, maxLevel);
            radius = Math.Max(0, Math.Min(radius, 8));   // cap so we don't mesh a huge block on the main thread

            var entity = capi.World?.Player?.Entity;
            if (entity == null || pyramid == null) return "demo-lod: no player/pyramid";
            if (!originSet)
            {
                originX = Math.Floor(entity.CameraPos.X / 32.0) * 32.0;
                originZ = Math.Floor(entity.CameraPos.Z / 32.0) * 32.0;
                originSet = true;
            }
            if (!colorsWarmed) WarmColors(entity.Pos.AsBlockPos);

            int pcx = (int)Math.Floor(entity.CameraPos.X / 32.0);
            int pcz = (int)Math.Floor(entity.CameraPos.Z / 32.0);
            int cnx = LodNodePyramid.ChunkToNode(pcx, level);
            int cnz = LodNodePyramid.ChunkToNode(pcz, level);

            int built = 0, missing = 0; long verts = 0;
            for (int dz = -radius; dz <= radius; dz++)
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int nx = cnx + dx, nz = cnz + dz;
                    if (!pyramid.TryGet(nx, nz, level, out var g) || g == null) { missing++; continue; }
                    // Mirror the worker: void-fill the level-0 grid only when enabled.
                    var grid = (level == 0 && level0VoidFill) ? LodColumnDownsampler.FillVoids(g) : g;
                    var nb = new LodNeighbors
                    {
                        West = DemoNeighbor(nx - 1, nz, level),
                        East = DemoNeighbor(nx + 1, nz, level),
                        North = DemoNeighbor(nx, nz - 1, level),
                        South = DemoNeighbor(nx, nz + 1, level),
                    };
                    var mesh = LodColumnMesher.BuildMesh(grid, originX, originZ, ColorFromCache, nb, default,
                        IsLiquidCached, config.LodSlopeShade, config.LodHeightMesh, config.LodAmbientOcclusion, config.LodFractionalHeight,
                        DrapeSurfaceArg, drapeFlattenLevel);
                    if (mesh == null || mesh.VerticesCount == 0) continue;
                    demoMeshes.Add(capi.Render.UploadMesh(mesh));
                    built++; verts += mesh.VerticesCount;
                }

            demoLevel = level; demoRadius = radius;
            demoActive = built > 0;
            int span = LodNodePyramid.NodeSpanBlocks(level);
            return $"demo-lod L{level} r{radius}: {built} nodes built ({missing} missing/air), {verts} verts; "
                 + $"node span {span} blocks ({LodNodePyramid.NodeChunks(level)} chunks); center node ({cnx},{cnz}). "
                 + (demoActive ? "Drawn on top of real terrain. /topohorizon demo-lod -1 to clear." : "Nothing to draw here.");
        }

        private LodColumnGrid DemoNeighbor(int nx, int nz, int level)
            => pyramid.TryGet(nx, nz, level, out var g) ? g : null;

        // True if a valid (matching neighbor-state) node mesh is cached.
        private bool NodeCacheValid(int x, int z, int L)
        {
            bool w = pyramid.TryGetIfResident(x - 1, z, L, out _);
            bool e = pyramid.TryGetIfResident(x + 1, z, L, out _);
            bool n = pyramid.TryGetIfResident(x, z - 1, L, out _);
            bool s = pyramid.TryGetIfResident(x, z + 1, L, out _);
            if (nodeCache.TryGetValue((x, z, L), out var nm) && nm.W == w && nm.E == e && nm.N == n && nm.S == s)
            {
                nm.LastUsed = frameCounter;
                return true;
            }
            return false;
        }

        // Queue a node for off-thread meshing. Returns false if the node isn't
        // resident (nothing to mesh).
        private bool EnqueueNodeJob(int x, int z, int L)
        {
            if (!pyramid.TryGetIfResident(x, z, L, out var grid) || grid == null) return false;
            bool w = pyramid.TryGetIfResident(x - 1, z, L, out var gW);
            bool e = pyramid.TryGetIfResident(x + 1, z, L, out var gE);
            bool n = pyramid.TryGetIfResident(x, z - 1, L, out var gN);
            bool s = pyramid.TryGetIfResident(x, z + 1, L, out var gS);
            jobQueue.Enqueue(new NodeJob
            { X = x, Z = z, L = L, Grid = grid, GW = gW, GE = gE, GN = gN, GS = gS, W = w, E = e, N = n, S = s });
            inFlight.Add((x, z, L));
            jobSem.Release();
            return true;
        }

        // Push a freshly combined tile mesh to the GPU. #5b: when the tile already has a
        // Ref whose allocated buffer is big enough, UpdateMesh reuses it (BufferSubData --
        // no glDeleteBuffers/glBufferData realloc churn on a re-stitch); only when the new
        // mesh OUTGROWS the buffer do we Delete+Upload (UpdateMesh never resizes the VBO).
        // CapVerts/CapIndices track the live buffer's allocated size. Main-thread only.
        private void UploadTileMesh(Tile tile, MeshData combined)
        {
            int vc = combined.VerticesCount, ic = combined.IndicesCount;
            if (vc <= 0)
            {
                if (tile.Ref != null) { capi.Render.DeleteMesh(tile.Ref); tile.Ref = null; }
                tile.CapVerts = tile.CapIndices = 0;
                tile.Verts = tile.Tris = 0;
                return;
            }
            if (perfOn) { perfFrameUploadTiles++; perfFrameUploadVerts += vc; }
            if (tile.Ref != null && vc <= tile.CapVerts && ic <= tile.CapIndices)
            {
                capi.Render.UpdateMesh(tile.Ref, combined);   // fits -> reuse the VBO
            }
            else
            {
                if (tile.Ref != null) capi.Render.DeleteMesh(tile.Ref);
                tile.Ref = capi.Render.UploadMesh(combined);
                tile.CapVerts = vc; tile.CapIndices = ic;     // buffer now allocated to this size
            }
            tile.Verts = vc; tile.Tris = ic / 3;
        }

        // Synchronous stitch (used when async stitch is OFF): combine cached node meshes
        // into stitchScratch on the main thread, then upload. Caller guarantees all nodes
        // are cached.
        private void StitchTile(Tile tile, (int TX, int TZ, int L) key, List<(int X, int Z)> resident)
        {
            TileAabbXZ(key, out tile.MinX, out tile.MinZ, out tile.MaxX, out tile.MaxZ);

            var combined = stitchScratch;
            combined.Clear();
            int minY = int.MaxValue, maxY = int.MinValue;
            foreach (var m in resident)
            {
                if (!nodeCache.TryGetValue((m.X, m.Z, key.L), out var nm)) continue;
                nm.LastUsed = frameCounter;
                if (nm.Mesh != null && nm.Mesh.VerticesCount > 0) combined.AddMeshData(nm.Mesh);
                if (nm.MinY < minY) minY = nm.MinY;
                if (nm.MaxY > maxY) maxY = nm.MaxY;
            }
            if (minY > maxY) { minY = 0; maxY = 0; }
            tile.MinY = minY; tile.MaxY = maxY; tile.Level = key.L;

            tile.BuiltFrom.Clear();
            foreach (var m in resident) tile.BuiltFrom.Add(m);
            UploadTileMesh(tile, combined);
        }

        // #5a: capture a tile's node meshes (main-thread read of nodeCache) + AABB and
        // queue the combine for a worker. The tile keeps its current Ref (if any) drawn
        // until the combine lands, so a re-stitch never flashes a hole. StitchSeq stamps
        // the job so a superseded combine (set changed again) is dropped on completion.
        private void EnqueueStitch(Tile tile, (int TX, int TZ, int L) key, List<(int X, int Z)> resident)
        {
            TileAabbXZ(key, out tile.MinX, out tile.MinZ, out tile.MaxX, out tile.MaxZ);
            int minY = int.MaxValue, maxY = int.MinValue;
            var parts = new List<MeshData>(resident.Count);
            foreach (var m in resident)
            {
                if (!nodeCache.TryGetValue((m.X, m.Z, key.L), out var nm)) continue;
                nm.LastUsed = frameCounter;
                if (nm.Mesh != null && nm.Mesh.VerticesCount > 0) parts.Add(nm.Mesh);
                if (nm.MinY < minY) minY = nm.MinY;
                if (nm.MaxY > maxY) maxY = nm.MaxY;
            }
            if (minY > maxY) { minY = 0; maxY = 0; }
            tile.Level = key.L;
            tile.Building = true;
            tile.StitchSeq = ++stitchSeq;
            stitchQueue.Enqueue(new StitchJob
            {
                TX = key.TX, TZ = key.TZ, L = key.L, Seq = tile.StitchSeq,
                MinY = minY, MaxY = maxY, Members = resident.ToArray(), Parts = parts.ToArray(),
            });
            jobSem.Release();
        }

        // M3/P5b: drop retained tiles once their replacement coverage is built (or a
        // TTL/size safety valve trips). A retired tile is safe to delete when every
        // currently-desired tile overlapping its footprint is built -- the clipmap
        // tiles the plane with no gaps, so full overlap-coverage by built tiles means
        // its area is now drawn by live geometry and the retained copy is redundant.
        private void CollectRetired(float camX, float camZ, float nearCutoffSq)
        {
            if (retired.Count == 0) return;
            _retiredEvict.Clear();
            foreach (var kv in retired)
            {
                bool aged = frameCounter - kv.Value.RetiredAtFrame >= antiPopRetireFrames;
                if (aged || ReplacementReady(kv.Value, camX, camZ, nearCutoffSq)) _retiredEvict.Add(kv.Key);
            }
            foreach (var k in _retiredEvict)
            {
                if (retired[k].Ref != null) capi.Render.DeleteMesh(retired[k].Ref);
                retired.Remove(k);
            }

            // Size safety valve: if movement is outrunning the mesh pipeline, force-drop
            // the oldest retained tiles so the set can't grow without bound (a hole may
            // briefly reappear there -- bounded memory wins). Log once per overflow run.
            if (retired.Count > RetiredCap)
            {
                while (retired.Count > RetiredCap)
                {
                    (int, int, int) oldestKey = default; long oldest = long.MaxValue; bool found = false;
                    foreach (var kv in retired)
                        if (kv.Value.RetiredAtFrame < oldest) { oldest = kv.Value.RetiredAtFrame; oldestKey = kv.Key; found = true; }
                    if (!found) break;
                    if (retired[oldestKey].Ref != null) capi.Render.DeleteMesh(retired[oldestKey].Ref);
                    retired.Remove(oldestKey);
                }
                if (!retiredCapWarned)
                {
                    capi.Logger.Notification(
                        "[TopoHorizon] anti-pop retained-tile cap ({0}) hit -- movement outrunning the mesh pipeline; "
                        + "raising LodClipmapMeshBudgetPerFrame would help.", RetiredCap);
                    retiredCapWarned = true;
                }
            }
            else retiredCapWarned = false;
        }

        // A retired tile's footprint is covered iff every desired tile that overlaps it
        // (and isn't itself culled by the near disc) is built. Desired tiles culled
        // inside the near disc aren't drawn, so they don't count as coverage owed.
        private bool ReplacementReady(Tile r, float camX, float camZ, float nearCutoffSq)
        {
            foreach (var kv in desired)
            {
                TileAabbXZ(kv.Key, out float minx, out float minz, out float maxx, out float maxz);
                if (minx >= r.MaxX || maxx <= r.MinX || minz >= r.MaxZ || maxz <= r.MinZ) continue;   // no overlap
                if (TileInsideNearDisc(minx, minz, maxx, maxz, camX, camZ, nearCutoffSq)) continue;    // culled, owes nothing
                // Built (present in `tiles`) is enough -- a null Ref means built-as-air
                // (legitimately no geometry there), which still resolves the footprint.
                // Absent from `tiles` = still loading/meshing -> not yet covered.
                // #5a: an in-flight FIRST build (Building && no Ref yet) draws nothing, so
                // it can't yet cover the retired tile's footprint -- don't drop early.
                if (!tiles.TryGetValue(kv.Key, out var dt)) return false;
                if (dt.Ref == null && dt.Building) return false;
            }
            return true;
        }

        private void EvictNodeCache()
        {
            if (nodeCache.Count <= NodeCacheCap) return;
            // Evict down to 85% (hysteresis) so this O(n log n) pass runs every few
            // hundred frames, not every frame once at the cap.
            var stale = new List<KeyValuePair<(int, int, int), NodeMesh>>(nodeCache.Count);
            foreach (var kv in nodeCache) if (kv.Value.LastUsed != frameCounter) stale.Add(kv);
            stale.Sort((a, b) => a.Value.LastUsed.CompareTo(b.Value.LastUsed));
            int remove = nodeCache.Count - (int)(NodeCacheCap * 0.85);
            for (int i = 0; i < stale.Count && remove > 0; i++, remove--) nodeCache.Remove(stale[i].Key);
        }

        private void TileAabbXZ((int TX, int TZ, int L) key, out float minx, out float minz, out float maxx, out float maxz)
        {
            int L = key.L;
            int n0x = key.TX << BatchBits, n0z = key.TZ << BatchBits;
            int n1x = n0x + (1 << BatchBits) - 1, n1z = n0z + (1 << BatchBits) - 1;
            int span = LodNodePyramid.NodeSpanBlocks(L);
            minx = (float)(LodNodePyramid.NodeOriginBlock(n0x, L) - originX);
            minz = (float)(LodNodePyramid.NodeOriginBlock(n0z, L) - originZ);
            maxx = (float)(LodNodePyramid.NodeOriginBlock(n1x, L) - originX) + span;
            maxz = (float)(LodNodePyramid.NodeOriginBlock(n1z, L) - originZ) + span;
        }

        private static bool SameSet(HashSet<(int X, int Z)> built, List<(int X, int Z)> cur)
        {
            if (built.Count != cur.Count) return false;
            foreach (var c in cur) if (!built.Contains(c)) return false;
            return true;
        }

        public string DumpStats()
        {
            int vd = ResolveViewDist();
            float wc = config.LodCullUnderwaterInDisc ? vd * config.LodWaterCutoffFrac : 0f;
            return $"[clipmap] tiles={lastTiles} drawn={lastFrameDrawn} culled={lastFrameCulled} gaps={lastFrameGapsVis}(off={lastFrameGapsOff}) "
                 + $"verts={lastFrameVerts:N0} tris={lastFrameTris:N0} "
                 + $"pending={lastFramePending}(nodata={lastPendNoData} load={lastPendLoad} mesh={lastPendMesh} cap={lastPendCap}) "
                 + $"nodeCache={nodeCache.Count} inFlight={inFlight.Count} "
                 + $"store={pyramid.NodeResident}/{pyramid.NodeCap}rgn done={pyramid.NodeCompletedLoads} "
                 + $"l0store={pyramid.Level0Resident}/{pyramid.Level0Cap}rgn(ws={lastLevel0Ws}) "
                 + $"asyncstitch={(asyncStitchOn ? $"on(q={stitchQueue.Count})" : "off")} "
                 + $"base={(baseLayerOn ? $"L{lastFrameBaseLevel} push={baseDepthPush:0.####} tilesDrawn={lastFrameBaseTiles}" : "off")} "
                 + $"antipop={(antiPopOn ? $"retained={retired.Count} drawn={lastFrameRetiredDrawn} ttl={antiPopRetireFrames}f" : "off")} "
                 + $"rings(seam={ringsSeam})=[{(rings == null ? "" : string.Join(",", rings))}] "
                 + $"| viewDist={vd} nearCut={EffectiveNearCutoff(vd):F0} overlap={config.LodFogOverlapBlocks} "
                 + $"underwaterCull={config.LodCullUnderwaterInDisc} frac={config.LodWaterCutoffFrac} "
                 + $"waterCutoff={wc:F0} seaLevel={SeaLevelBlock}";
        }

        public void Dispose()
        {
            try { traceWriter?.Dispose(); } catch { } traceWriter = null; traceOn = false;
            try { perfWriter?.Dispose(); } catch { } perfWriter = null; perfOn = false;
            workerStop = true;
            if (workers != null) { jobSem.Release(workers.Length); foreach (var t in workers) { try { t.Join(500); } catch { } } }
            capi.Event.ReloadShader -= LoadShader;
            foreach (var kv in tiles) if (kv.Value.Ref != null) capi.Render.DeleteMesh(kv.Value.Ref);
            tiles.Clear();
            foreach (var kv in retired) if (kv.Value.Ref != null) capi.Render.DeleteMesh(kv.Value.Ref);
            retired.Clear();
            foreach (var mr in demoMeshes) if (mr != null) capi.Render.DeleteMesh(mr);
            demoMeshes.Clear();
            nodeCache.Clear();
            pyramid?.Shutdown();
            DisposeFarFbo();
            if (screenQuad != null) { capi.Render.DeleteMesh(screenQuad); screenQuad = null; }
            compositeProg?.Dispose();
            compositeProg = null;
            shaderProg?.Dispose();
            shaderProg = null;
        }

        // --- reused GL helpers (same as VoxelLodRenderer) --------------------

        private int ResolveViewDist()
        {
            // Use the SERVER-APPROVED view distance (clamped to MaxChunkRadius) —
            // that's where real chunks actually END. 'desired' overshoots when the
            // server caps below the client's setting (e.g. MaxChunkRadius 16 vs a
            // client setting of 25 chunks), leaving a gap ring between the real
            // edge and the LOD near-cutoff (the regressed seam).
            int approved = capi.World.Player.WorldData?.LastApprovedViewDistance ?? 0;
            int desired = capi.World.Player.WorldData?.DesiredViewDistance ?? 0;
            int vd = approved > 0 ? approved : desired;
            return vd > 0 ? vd : 256;
        }

        private float EffectiveNearCutoff(int viewDist)
            => Math.Max(32f, viewDist - Math.Max(0f, config.LodFogOverlapBlocks));

        // The level used for the always-resident coarse base floor. Config -1 (or any
        // out-of-range value) means the coarsest level, which fills the ENTIRE disc so
        // no ring can leave a hole. A lower (finer) value gives a sharper fallback but
        // only covers out to that level's own ring extent.
        private int ResolveBaseLevel()
            => (baseLevelCfg >= 0 && baseLevelCfg <= maxLevel) ? baseLevelCfg : maxLevel;

        private static bool TileInsideNearDisc(float minx, float minz, float maxx, float maxz,
                                               float camX, float camZ, float ncSq)
        {
            float dx = Math.Max(Math.Abs(camX - minx), Math.Abs(maxx - camX));
            float dz = Math.Max(Math.Abs(camZ - minz), Math.Abs(maxz - camZ));
            return dx * dx + dz * dz < ncSq;
        }

        // Parsed once from config.LodWaterColorHex; -1 = auto (no override).
        private readonly int waterColorOverride;

        // Parse a hex RGB string ("2E6E78", "#2E6E78", "0x2E6E78") to 0xRRGGBB,
        // or -1 if empty/invalid.
        private static int ParseHexColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return -1;
            s = s.Trim();
            if (s.StartsWith("#")) s = s.Substring(1);
            else if (s.StartsWith("0x") || s.StartsWith("0X")) s = s.Substring(2);
            return int.TryParse(s, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out int v) ? (v & 0xFFFFFF) : -1;
        }

        private int ColorFor(int blockId, BlockPos pos)
        {
            var block = capi.World?.GetBlock(blockId);
            if (block != null)
            {
                // Colour pass: let the config override the flat LOD water colour.
                if (waterColorOverride >= 0 && block.BlockMaterial == EnumBlockMaterial.Liquid)
                    return waterColorOverride;
                int rgba = block.GetColor(capi, pos);
                if ((rgba & 0xFFFFFF) != 0)
                {
                    int r = rgba & 0xFF, g = (rgba >> 8) & 0xFF, b = (rgba >> 16) & 0xFF;
                    return (r << 16) | (g << 8) | b;
                }
            }
            return PaletteFor(block?.BlockMaterial ?? EnumBlockMaterial.Air);
        }

        private static int PaletteFor(EnumBlockMaterial mat) => mat switch
        {
            EnumBlockMaterial.Soil => 0x825F3C,
            EnumBlockMaterial.Gravel => 0x6E5F50,
            EnumBlockMaterial.Sand => 0xD2C391,
            EnumBlockMaterial.Wood => 0x6E4B2D,
            EnumBlockMaterial.Leaves => 0x3C6428,
            EnumBlockMaterial.Stone => 0x828282,
            EnumBlockMaterial.Ore => 0x5A5A5A,
            EnumBlockMaterial.Liquid => 0x3264B4,
            EnumBlockMaterial.Lava => 0xDC501E,
            EnumBlockMaterial.Snow => 0xF0F5FA,
            EnumBlockMaterial.Ice => 0xBEDCF0,
            EnumBlockMaterial.Metal => 0xAAAAAF,
            EnumBlockMaterial.Mantle => 0x501E1E,
            EnumBlockMaterial.Plant => 0x4B822D,
            EnumBlockMaterial.Glass => 0xBEDCF0,
            EnumBlockMaterial.Ceramic => 0xA58273,
            EnumBlockMaterial.Cloth => 0xC8B48C,
            EnumBlockMaterial.Brick => 0xA55037,
            EnumBlockMaterial.Fire => 0xF06E32,
            _ => 0xC800C8,
        };

        private static void MultiplyMat4(float[] outM, float[] a, float[] b)
        {
            for (int c = 0; c < 4; c++)
                for (int r = 0; r < 4; r++)
                    outM[c * 4 + r] =
                        a[0 * 4 + r] * b[c * 4 + 0] + a[1 * 4 + r] * b[c * 4 + 1] +
                        a[2 * 4 + r] * b[c * 4 + 2] + a[3 * 4 + r] * b[c * 4 + 3];
        }

        // Return a copy of a standard GL perspective matrix with its far clip plane
        // pushed out to newFar (near/FOV/aspect unchanged), so the LOD horizon isn't
        // sliced by the engine's shorter far plane. Returns the input unchanged if
        // newFar <= 0, the matrix isn't a standard perspective (m[11]==-1, m[15]==0),
        // or the engine far is already >= newFar. Standard perspective relations:
        //   m[10] = -(f+n)/(f-n),  m[14] = -2fn/(f-n)
        //   => near n = m[14]/(m[10]-1),  far f = m[14]/(m[10]+1).
        private static float[] ExtendFarPlane(float[] m, float newFar)
        {
            if (newFar <= 0f || Math.Abs(m[11] + 1f) > 1e-3f || Math.Abs(m[15]) > 1e-3f)
                return m;
            float denom = m[10] - 1f;
            if (Math.Abs(denom) < 1e-9f) return m;
            float n = m[14] / denom;                 // near plane
            float fCur = m[14] / (m[10] + 1f);       // current (engine) far plane
            if (!(n > 0f) || newFar <= fCur) return m;
            var r = (float[])m.Clone();
            r[10] = -(newFar + n) / (newFar - n);
            r[14] = -2f * newFar * n / (newFar - n);
            return r;
        }

        // R28 composite shader: a fullscreen quad that reads the far-LOD FBO (color +
        // its own pushed-near depth), re-encodes the LOD's eye distance into
        // ENGINE-scale window depth, and lets the hardware depth-test it against the
        // primary buffer (real terrain) -- so no scene-depth sampling / feedback loop.
        // ASCII only (verbatim string).
        private const string CompositeVsh = @"
#version 330 core
layout(location = 0) in vec3 vertex;
out vec2 uv;
void main() {
    uv = vertex.xy * 0.5 + 0.5;
    gl_Position = vec4(vertex.xy, 0.0, 1.0);
}
";
        private const string CompositeFsh = @"
#version 330 core
in vec2 uv;
uniform sampler2D lodColor;
uniform sampler2D lodDepth;
// 0 = R29 far-only composite: the far LOD is ALWAYS behind every real chunk, so it
//     doesn't need per-fragment depth (its internal occlusion was resolved in the
//     FBO) -- draw it at one window-depth value (farLodDepth) just behind the
//     farthest near geometry but in front of the sky.
// 1 = R34 unified seam composite: the FBO holds the WHOLE LOD (near band included),
//     so recover each fragment's eye distance from the FBO depth and re-encode it to
//     ENGINE-scale window depth, so the hardware depth-test interleaves it correctly
//     with real terrain at the seam. farLodDepth is then the FAR CLAMP (window depth
//     at the far boundary) that keeps genuinely-far LOD off the sky.
uniform float useFboDepth;
uniform float farLodDepth;
// Pushed-near planes the FBO was rendered with (recover eye distance from its depth).
uniform float farN;
uniform float farF;
// Engine projection planes (re-encode to the scene's window-depth scale).
uniform float engN;
uniform float engF;
// Tie-break: small positive bias so real terrain wins ties in the overlap band.
uniform float depthBias;
out vec4 outColor;
void main() {
    vec4 c = texture(lodColor, uv);
    if (c.a < 0.5) discard;                 // no LOD at this pixel (cleared)
    float zw;
    if (useFboDepth > 0.5) {
        float zf = texture(lodDepth, uv).r;
        if (zf >= 1.0) discard;             // FBO background (no LOD geometry here)
        float ndc = 2.0 * zf - 1.0;         // NDC depth in the pushed-near projection
        float d   = 2.0 * farF * farN / ((farF + farN) - ndc * (farF - farN)); // eye dist
        float ze  = (engF / (engF - engN)) * (1.0 - engN / d);   // engine window depth
        zw = min(ze + depthBias, farLodDepth);   // tie-break, then clamp the far field
    } else {
        zw = farLodDepth;                   // R29 constant-depth far composite
    }
    gl_FragDepth = zw;
    outColor = vec4(c.rgb, 1.0);
}
";

        // Create/resize the far-LOD FBO to match the primary buffer (so the composite
        // is 1:1). Color = Rgba8, Depth = DepthComponent32; the platform allocates both
        // (TextureId 0). Returns false if the platform/primary isn't available.
        private bool EnsureFarFbo()
        {
            var prim = capi.Render.FrameBuffers?[(int)EnumFrameBuffer.Primary];
            if (ScreenManager.Platform == null || prim == null || prim.Width <= 0 || prim.Height <= 0) return false;
            if (farFbo != null && farFboW == prim.Width && farFboH == prim.Height) return true;
            DisposeFarFbo();
            var attrs = new FramebufferAttrs("topohorizon-far", prim.Width, prim.Height)
            {
                Attachments = new[]
                {
                    new FramebufferAttrsAttachment
                    {
                        AttachmentType = EnumFramebufferAttachment.ColorAttachment0,
                        Texture = new RawTexture
                        {
                            Width = prim.Width, Height = prim.Height,
                            PixelFormat = EnumTexturePixelFormat.Rgba,
                            PixelInternalFormat = EnumTextureInternalFormat.Rgba8,
                            MinFilter = EnumTextureFilter.Nearest, MagFilter = EnumTextureFilter.Nearest,
                        }
                    },
                    new FramebufferAttrsAttachment
                    {
                        AttachmentType = EnumFramebufferAttachment.DepthAttachment,
                        Texture = new RawTexture
                        {
                            Width = prim.Width, Height = prim.Height,
                            PixelFormat = EnumTexturePixelFormat.DepthComponent,
                            PixelInternalFormat = EnumTextureInternalFormat.DepthComponent32,
                            MinFilter = EnumTextureFilter.Nearest, MagFilter = EnumTextureFilter.Nearest,
                        }
                    },
                }
            };
            farFbo = ScreenManager.Platform.CreateFramebuffer(attrs);
            farFboW = prim.Width; farFboH = prim.Height;
            return farFbo != null;
        }

        private void DisposeFarFbo()
        {
            if (farFbo != null) { ScreenManager.Platform?.DisposeFrameBuffer(farFbo, disposeTextures: true); farFbo = null; }
            farFboW = farFboH = 0;
        }

        // Composite the far-LOD FBO into the (now-bound) primary buffer. The far LOD
        // is drawn at a single window-depth just behind the farthest near-pass
        // geometry (farBoundary) and in front of the sky, so the hardware depth-test
        // lets real terrain occlude it. LodFarDepthDebug bypasses the depth test
        // (paints the far LOD over everything where it has coverage) to confirm the
        // FBO render itself is non-empty.
        private void CompositeFarFbo(int viewDist)
        {
            var eng = capi.Render.CurrentProjectionMatrix;
            float nE = eng[14] / (eng[10] - 1f);
            float fE = eng[14] / (eng[10] + 1f);
            float refDist = viewDist * Math.Max(1f, config.LodFarDepthBoundaryFrac);
            float dRef = (fE / (fE - nE)) * (1f - nE / refDist);   // window depth at farBoundary
            float farLodDepth = Math.Min(0.999999f, dRef + (1f - dRef) * 0.5f);

            compositeProg.Use();
            if (config.LodFarDepthDebug) capi.Render.GLDisableDepthTest();
            else capi.Render.GLEnableDepthTest();
            capi.Render.GLDepthMask(true);
            capi.Render.GlToggleBlend(false);
            compositeProg.BindTexture2D("lodColor", farFbo.ColorTextureIds[0], 0);
            compositeProg.BindTexture2D("lodDepth", farFbo.DepthTextureId, 1);   // unused at useFboDepth=0; bound to avoid a stale sampler unit
            compositeProg.Uniform("useFboDepth", 0f);   // R29: constant-depth far composite
            compositeProg.Uniform("farLodDepth", farLodDepth);
            capi.Render.RenderMesh(screenQuad);
            compositeProg.Stop();
        }

        // R34 unified seam composite: the FBO holds the WHOLE LOD, so re-encode each
        // fragment's depth to engine scale (recover eye distance from the FBO depth,
        // re-encode under the engine planes) and let the hardware depth-test interleave
        // it with real terrain at the seam. Genuinely-far LOD (beyond the engine far
        // plane) is clamped to the far-boundary window depth so it stays in front of
        // the sky and behind all real terrain. See doc/rendering/seam-composite-plan.md.
        private void CompositeSeam(int viewDist, float[] projFar)
        {
            var eng = capi.Render.CurrentProjectionMatrix;
            float nE = eng[14] / (eng[10] - 1f);
            float fE = eng[14] / (eng[10] + 1f);
            // The pushed-near planes the FBO was rendered with (recover eye distance).
            float nF = projFar[14] / (projFar[10] - 1f);
            float fF = projFar[14] / (projFar[10] + 1f);
            float refDist = viewDist * Math.Max(1f, config.LodFarDepthBoundaryFrac);
            float farClamp = Math.Min(0.999999f, (fE / (fE - nE)) * (1f - nE / refDist));

            compositeProg.Use();
            if (config.LodFarDepthDebug) capi.Render.GLDisableDepthTest();
            else capi.Render.GLEnableDepthTest();
            capi.Render.GLDepthMask(true);
            capi.Render.GlToggleBlend(false);
            compositeProg.BindTexture2D("lodColor", farFbo.ColorTextureIds[0], 0);
            compositeProg.BindTexture2D("lodDepth", farFbo.DepthTextureId, 1);
            compositeProg.Uniform("useFboDepth", 1f);
            compositeProg.Uniform("farLodDepth", farClamp);
            compositeProg.Uniform("farN", nF);
            compositeProg.Uniform("farF", fF);
            compositeProg.Uniform("engN", nE);
            compositeProg.Uniform("engF", fE);
            compositeProg.Uniform("depthBias", Math.Max(0f, config.LodSeamCompositeBias));
            capi.Render.RenderMesh(screenQuad);
            compositeProg.Stop();
        }

        // Like ExtendFarPlane, but sets BOTH the near and far plane (keeping FOV/aspect
        // in m[0]/m[5]). Used for the R27 far pass: a pushed-out near plane gives the
        // distant LOD far better depth precision. Returns the input unchanged if it's
        // not a standard perspective matrix or the values are invalid.
        private static float[] SetNearFar(float[] m, float newNear, float newFar)
        {
            if (Math.Abs(m[11] + 1f) > 1e-3f || Math.Abs(m[15]) > 1e-3f) return m;
            if (!(newNear > 0f) || !(newFar > newNear)) return m;
            var r = (float[])m.Clone();
            r[10] = -(newFar + newNear) / (newFar - newNear);
            r[14] = -2f * newFar * newNear / (newFar - newNear);
            return r;
        }

        private void ExtractFrustumPlanes(float[] m)
        {
            SetPlane(0, m[3] + m[0], m[7] + m[4], m[11] + m[8], m[15] + m[12]);
            SetPlane(1, m[3] - m[0], m[7] - m[4], m[11] - m[8], m[15] - m[12]);
            SetPlane(2, m[3] + m[1], m[7] + m[5], m[11] + m[9], m[15] + m[13]);
            SetPlane(3, m[3] - m[1], m[7] - m[5], m[11] - m[9], m[15] - m[13]);
            SetPlane(4, m[3] + m[2], m[7] + m[6], m[11] + m[10], m[15] + m[14]);
            SetPlane(5, m[3] - m[2], m[7] - m[6], m[11] - m[10], m[15] - m[14]);
        }
        private void SetPlane(int i, float a, float b, float c, float d)
        { frustumPlanes[i * 4] = a; frustumPlanes[i * 4 + 1] = b; frustumPlanes[i * 4 + 2] = c; frustumPlanes[i * 4 + 3] = d; }

        private bool AabbInFrustum(float minx, float miny, float minz, float maxx, float maxy, float maxz)
        {
            for (int i = 0; i < 6; i++)
            {
                float a = frustumPlanes[i * 4], b = frustumPlanes[i * 4 + 1];
                float c = frustumPlanes[i * 4 + 2], d = frustumPlanes[i * 4 + 3];
                if (a * a + b * b + c * c < 1e-6f) continue;   // degenerate far plane
                float px = a >= 0 ? maxx : minx, py = b >= 0 ? maxy : miny, pz = c >= 0 ? maxz : minz;
                if (a * px + b * py + c * pz + d < 0) return false;
            }
            return true;
        }

        private bool LoadShader()
        {
            shaderProg?.Dispose();
            shaderProg = capi.Shader.NewShaderProgram();
            shaderProg.VertexShader = capi.Shader.NewShader(EnumShaderType.VertexShader);
            shaderProg.FragmentShader = capi.Shader.NewShader(EnumShaderType.FragmentShader);
            shaderProg.VertexShader.Code = VoxelLodRenderer.VertexShaderCode;
            shaderProg.FragmentShader.Code = VoxelLodRenderer.FragmentShaderCode;
            capi.Shader.RegisterMemoryShaderProgram("clipmaplod", shaderProg);
            bool ok = shaderProg.Compile();
            capi.Logger.Notification("[TopoHorizon] ClipmapLOD shader compile {0}", ok ? "OK" : "FAILED");

            // R28: composite shader for the far-depth FBO path (+ a fullscreen quad).
            compositeProg?.Dispose();
            compositeProg = capi.Shader.NewShaderProgram();
            compositeProg.VertexShader = capi.Shader.NewShader(EnumShaderType.VertexShader);
            compositeProg.FragmentShader = capi.Shader.NewShader(EnumShaderType.FragmentShader);
            compositeProg.VertexShader.Code = CompositeVsh;
            compositeProg.FragmentShader.Code = CompositeFsh;
            capi.Shader.RegisterMemoryShaderProgram("clipmaplod-composite", compositeProg);
            bool cok = compositeProg.Compile();
            capi.Logger.Notification("[TopoHorizon] ClipmapLOD composite shader compile {0}", cok ? "OK" : "FAILED");
            if (screenQuad == null)
            {
                var qm = new MeshData(4, 6, withNormals: false, withUv: false, withRgba: true, withFlags: false)
                {
                    xyz = new float[] { -1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0 },
                    Rgba = new byte[] { 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255 },
                    Indices = new int[] { 0, 1, 2, 0, 2, 3 },
                    VerticesCount = 4,
                    IndicesCount = 6,
                };
                screenQuad = capi.Render.UploadMesh(qm);
            }

            // A manual shader reload (settings change / hotkey) disposes the old
            // chunkopaque and builds a fresh instance with stock code, so request a
            // re-patch; OnRenderFrame re-applies it on the next frame against the
            // new live instance.
            edgeFadePatched = false;
            edgeFadePatchTries = 0;
            return ok;
        }

        // --- chunkopaque (land/forest) ---
        // (1) The radial fade-out line in chunkopaque.vsh. Pinning rgba.a = 1.0
        // stops the engine's distance fade AND the sky-colour tint on the foliage
        // pass (chunkopaque.fsh only blends to sky when rgba.a < 0.999), so no grey
        // forest band. With rgba.a == 1 the fsh's aTest term
        //   max(0.0, 1 - rgba.a) * min(1, outColor.a * 10)
        // collapses to 0, i.e. aTest == outColor.a - lod0Fade — a clean cutout test.
        private const string OpaqueFadeNeedle =
            "rgba.a = clamp(17.0 - 20.0 * length(worldPos.xz) / viewDistance + max(0.0, worldPos.y * 0.02), -1.0, 1.0);";
        private const string OpaqueFadeReplacement =
            "rgba.a = 1.0; // TopoHorizon: edge fade disabled (LOD horizon behind)";
        // (2) The fsh discard line: keep the cutout test, drop the now-pointless
        // rgba.a < 0.005 branch, append the dither dissolve (see DitherBlock).
        private const string OpaqueDitherNeedle =
            "if (aTest < alphaTest || rgba.a < 0.005) discard;";
        private const string OpaqueDitherKeep = "if (aTest < alphaTest) discard;";

        // --- chunkliquid (water) ---
        // (1) The radial fade in chunkliquid.vsh caps the water's fresnel→alpha by
        // d/viewDistance — VS's "edge chunk" fade, the water analog of chunkopaque's
        // line 95. It's why real water fades out in a circle at the loaded edge and
        // the LOD shows through it (x-ray + lighter ring). We disable it (keep
        // min(fresnel,1.5), the near-player behaviour) so distant water keeps its
        // grazing-angle fresnel and renders opaque/reflective right to its loaded
        // chunk edge — covering the LOD instead of revealing it, exactly like the
        // patched land. NO Bayer dither (that, not the fresnel removal, is what
        // caused the screen-locked green patches in R6/R7 — transparent water never
        // needed it). Result is a hard seam at the chunk edge, which reads fine
        // since the LOD is blocky anyway.
        private const string LiquidFadeNeedle =
            "fresnel = min(fresnel, clamp(20 * (1.05 - length(worldPos.xz) / viewDistance) - 5 + max(0.0, worldPos.y * 0.02), -1.0, 1.5));";
        private const string LiquidFadeReplacement =
            "fresnel = min(fresnel, 1.5); // TopoHorizon: water edge fade disabled (render to chunk edge like land)";
        // (2) Colour-fog clarity only (alpha untouched) so distant water stays clear
        // teal instead of hazing pale.
        private const string LiquidColorFogNeedle =
            "texColor = applyFog(texColor, fogAmount);";

        private bool edgeFadePatched;
        private int edgeFadePatchTries;
        private const int EdgeFadePatchMaxTries = 600; // ~10 s @60fps before giving up
        // Real-terrain<->LOD seam dither (the chunkopaque cross-fade over the outer
        // LodEdgeFadeBlocks). Default OFF -> a hard opaque edge at the loaded-chunk
        // boundary (the LOD still renders behind it); toggle with `.topohorizon
        // seamdither`. (rgba.a=1.0 / no engine fog-fade still applies either way.)
        private bool seamDitherOn;   // default false = dither off

        public string ToggleSeamDither()
        {
            seamDitherOn = !seamDitherOn;
            capi.Shader.ReloadShaders();
            edgeFadePatched = false;   // re-patch next frame (band = seamDitherOn ? LodEdgeFadeBlocks : 0)
            return SeamDitherStatus() + " -- shaders reloaded.";
        }

        private string SeamDitherStatus()
            => seamDitherOn
                ? $"Real-terrain/LOD seam dither is ON (Bayer cross-fade over the outer {config.LodEdgeFadeBlocks:0} m of the loaded disc)."
                : "Real-terrain/LOD seam dither is OFF (hard opaque edge at the loaded-chunk boundary; LOD still renders behind it).";

        // R34 unified seam depth-composite: render the WHOLE LOD into the offscreen
        // depth-FBO and composite per-fragment (see doc/rendering/seam-composite-plan.md).
        // Runtime toggle so it can be A/B'd in-game against the shared-buffer seam.
        private bool seamCompositeOn;   // initialised from config in the ctor

        public string ToggleSeamComposite()
        {
            seamCompositeOn = !seamCompositeOn;
            return SeamCompositeStatus();
        }

        private string SeamCompositeStatus()
            => seamCompositeOn
                ? "Unified seam depth-composite is ON (whole LOD to depth-FBO to per-fragment composite; near plane decoupled from the scene buffer)."
                : "Unified seam depth-composite is OFF (R4f..R33 shared-buffer seam: engine-projection near pass + per-vertex depth bias).";

        // Exterior-shell Step 1: void-fill the level-0 (per-block) ring before meshing.
        // OFF (default) leaves raw column gaps so overhangs survive and caves render via
        // the depth-FBO self-occlusion; ON restores the legacy cave-sealing fill. Baked
        // into the mesh, so toggling re-meshes the cached tiles.
        private bool level0VoidFill;   // initialised from config in the ctor

        public string ToggleVoidFill()
        {
            level0VoidFill = !level0VoidFill;
            InvalidateMeshes();
            return VoidFillStatus();
        }

        private string VoidFillStatus()
            => level0VoidFill
                ? "Level-0 void-fill is ON (legacy: interior air gaps filled before meshing -- caves sealed, overhangs collapsed)."
                : "Level-0 void-fill is OFF (raw column gaps kept -- overhangs preserved; caves resolved by the depth-FBO self-occlusion). Needs seam depth-composite ON.";

        // M4: set from the network thread when a delta updates the pyramid; the
        // render loop drains it into InvalidateMeshes() on the main thread.
        private volatile bool meshRefreshRequested;
        private long meshRefreshReqFrame;   // frame the latest request arrived (for debounce)
        // Coalesce a burst of deltas into ONE rebuild after a quiet gap (~0.75s @60fps).
        // Without this, a flurry of edits (or a server-side delta flood) tears down the
        // whole mesh set every frame, starving the render thread and flickering ALL
        // terrain. (M4 regression fix.)
        private const long MeshRefreshDebounceFrames = 45;

        /// <summary>Thread-safe: request a (debounced) full mesh rebuild after a delta
        /// sync mutated the underlying pyramid grids. Used for one-shot events (store
        /// init); live edits use the cheap targeted path below.</summary>
        public void RequestMeshRefresh() { meshRefreshReqFrame = frameCounter; meshRefreshRequested = true; }

        // M4 targeted invalidation: a delta changed specific nodes. Re-mesh ONLY those
        // (+ cardinal neighbours, whose boundary-face culling depends on the changed
        // node) and re-stitch their covering tiles — instead of the whole clipmap. This
        // is what makes live edits cheap: a tower edit touches ~9 nodes across the level
        // chain (≈9-18 small tiles), not the thousands a global InvalidateMeshes rebuilt
        // (that global rebuild per delta was the build-time lag). Drained on the render
        // thread; dropping a tile mid-stitch is safe (the stitch-done apply discards a
        // result whose tile is gone — see the stitchDoneQueue drain).
        private readonly ConcurrentQueue<(int L, int X, int Z)> pendingNodeInval = new();
        public void RequestNodeInvalidation(int level, int x, int z) => pendingNodeInval.Enqueue((level, x, z));

        private void DrainNodeInvalidations()
        {
            int budget = 8192;   // bound a one-time connect-sync burst per frame
            while (budget-- > 0 && pendingNodeInval.TryDequeue(out var c))
            {
                int L = c.L, x = c.X, z = c.Z;
                nodeCache.Remove((x, z, L));
                nodeCache.Remove((x - 1, z, L)); nodeCache.Remove((x + 1, z, L));
                nodeCache.Remove((x, z - 1, L)); nodeCache.Remove((x, z + 1, L));
                DropTileAt(x, z, L);
                DropTileAt(x - 1, z, L); DropTileAt(x + 1, z, L);
                DropTileAt(x, z - 1, L); DropTileAt(x, z + 1, L);
            }
        }

        private void DropTileAt(int x, int z, int L)
        {
            var tk = (x >> BatchBits, z >> BatchBits, L);
            if (tiles.Remove(tk, out var t) && t.Ref != null) capi.Render.DeleteMesh(t.Ref);
            if (retired.Remove(tk, out var r) && r.Ref != null) capi.Render.DeleteMesh(r.Ref);
        }

        // Drop every cached node mesh + stitched tile + in-flight job so the render loop
        // re-meshes from scratch with the current settings (used by mesh-affecting toggles).
        private void InvalidateMeshes()
        {
            foreach (var kv in tiles) if (kv.Value.Ref != null) capi.Render.DeleteMesh(kv.Value.Ref);
            tiles.Clear();
            // Retained tiles hold meshes built with the OLD settings too -- drop them
            // so they don't linger on screen until their TTL after a re-mesh toggle.
            foreach (var kv in retired) if (kv.Value.Ref != null) capi.Render.DeleteMesh(kv.Value.Ref);
            retired.Clear();
            nodeCache.Clear();
            inFlight.Clear();
            // #5a: drop queued/returning stitch work too -- its results reference the now-
            // cleared node meshes and tiles, so they'd be dropped on arrival anyway. Bumping
            // stitchSeq makes any combine already running in a worker land stale (no apply).
            stitchSeq++;
            while (stitchQueue.TryDequeue(out _)) { }
            while (stitchDoneQueue.TryDequeue(out var sd))
            { sd.Combined.Clear(); if (stitchPool.Count < StitchPoolCap) stitchPool.Add(sd.Combined); }
        }

        // Riser drape: paint side faces of grass/soil columns with the surface colour so
        // distant slopes stop peppering grey/cream. Baked into the mesh, so toggling re-meshes.
        public string ToggleDrape()
        {
            drapeSoilRisers = !drapeSoilRisers;
            InvalidateMeshes();
            return DrapeStatus();
        }

        private string DrapeStatus()
            => drapeSoilRisers
                ? "Riser drape is ON (grass/soil slopes painted with the surface colour; cliffs/rock keep their layers)."
                : "Riser drape is OFF (risers show the exposed subsurface -- distant slopes pepper grey/cream).";

        // Distant side-flatten level: at LOD level >= this, sub-column sides render like the
        // top (uniform surface mass). Baked into the mesh, so changing it re-meshes.
        public string SetDrapeFlatten(int level)
        {
            drapeFlattenLevel = Math.Max(0, level);
            InvalidateMeshes();
            return drapeFlattenLevel >= 99
                ? "Distant side-flatten OFF (all levels show real riser shading/subsurface)."
                : $"Distant side-flatten ON at LOD level {drapeFlattenLevel} or coarser: those columns render as a uniform surface-coloured mass.";
        }

        // --- M3/P5a coarse-base-layer live controls. Toggling the layer or its level
        // changes the node plan (which the next frame recomputes); the depth push is a
        // per-frame uniform. None of these re-mesh existing tiles. ---
        public string BaseStatus()
        {
            if (!baseLayerOn) return "Coarse base layer OFF (finer-ring gaps on movement show as holes).";
            int lvl = ResolveBaseLevel();
            int span = LodNodePyramid.NodeSpanBlocks(lvl);
            string cover = lvl >= maxLevel
                ? "whole disc (no ring can hole)"
                : $"out to level {lvl}'s ring extent (rings beyond it can still hole)";
            return $"Coarse base layer ON: level {lvl}{(baseLevelCfg < 0 ? " (=coarsest)" : "")}, "
                 + $"node span {span} blocks, covers {cover}; depth push {baseDepthPush:0.####} NDC. "
                 + $"Last frame base tiles drawn: {lastFrameBaseTiles}.";
        }
        public string SetBaseLayer(bool on) { baseLayerOn = on; return BaseStatus(); }
        public string ToggleBaseLayer() { baseLayerOn = !baseLayerOn; return BaseStatus(); }
        public string SetBaseLevel(int level)
        {
            // -1 / out-of-range -> coarsest. Clamp the upper end to maxLevel; keep the
            // sentinel for "use coarsest" so it tracks maxLevel if that ever changes.
            baseLevelCfg = level < 0 ? -1 : Math.Min(level, maxLevel);
            baseLayerOn = true;
            return BaseStatus();
        }
        public string SetBaseDepthPush(float v) { baseDepthPush = Math.Max(0f, v); return BaseStatus(); }

        // --- M3/P5b anti-pop live controls. Turning it OFF deletes the retained set so
        // it can't keep drawing stale tiles. ---
        public string AntiPopStatus()
            => antiPopOn
                ? $"Anti-pop ON (ready-gated tile retirement): {retired.Count} retained now, "
                  + $"{lastFrameRetiredDrawn} drawn last frame; TTL {antiPopRetireFrames} frames, cap {RetiredCap}."
                : "Anti-pop OFF (tiles deleted immediately on re-snap; LODs flash holes on movement).";
        public string SetAntiPop(bool on)
        {
            antiPopOn = on;
            if (!on) { foreach (var kv in retired) if (kv.Value.Ref != null) capi.Render.DeleteMesh(kv.Value.Ref); retired.Clear(); }
            return AntiPopStatus();
        }
        public string ToggleAntiPop() => SetAntiPop(!antiPopOn);
        public string SetAntiPopFrames(int frames) { antiPopRetireFrames = Math.Max(1, frames); return AntiPopStatus(); }

        // --- #5a async tile-stitch live control. No re-mesh needed (same geometry either
        // way); in-flight combines still drain + apply after a toggle. ---
        public string AsyncStitchStatus()
            => asyncStitchOn
                ? $"Async tile-stitch ON (off-thread combine; only GL upload on render thread). "
                  + $"queued={stitchQueue.Count} returning={stitchDoneQueue.Count} pool={stitchPool.Count}."
                : "Async tile-stitch OFF (synchronous combine on the render thread -- pre-optimization).";
        public string SetAsyncStitch(bool on) { asyncStitchOn = on; return AsyncStitchStatus(); }
        public string ToggleAsyncStitch() => SetAsyncStitch(!asyncStitchOn);

        public string TraceStatus()
            => traceOn ? "clipmap trace ON (one clipstat line/frame to topohorizon-trace.log)"
                       : "clipmap trace OFF.";
        public string SetTrace(bool on)
        {
            if (on == traceOn) return TraceStatus();
            if (on)
            {
                try
                {
                    string path = Path.Combine(GamePaths.Logs, "topohorizon-trace.log");
                    traceWriter = new StreamWriter(path, append: true) { AutoFlush = true };
                    traceWriter.WriteLine($"==== trace start {DateTime.Now:yyyy-MM-dd HH:mm:ss} ====");
                    traceOn = true;
                    return $"clipmap trace ON: {path}\nWalk around to trigger a pop, then: .topohorizon trace off";
                }
                catch (Exception ex) { traceWriter = null; traceOn = false; return "trace start failed: " + ex.Message; }
            }
            try { traceWriter?.WriteLine($"==== trace stop {DateTime.Now:HH:mm:ss} ===="); traceWriter?.Dispose(); } catch { }
            traceWriter = null; traceOn = false;
            return "clipmap trace OFF (topohorizon-trace.log flushed).";
        }

        public string PerfStatus()
            => perfOn
                ? $"clipmap perf-log ON (threshold {perfThresholdMs:F0} ms -> topohorizon-perf.log). "
                  + $"observed={perfObservedFrames} logged={perfLoggedFrames} worst={perfWorstMs:F1}ms"
                : $"clipmap perf-log OFF (threshold {perfThresholdMs:F0} ms). Enable: .topohorizon perf on [ms]";

        // Slow-frame logger. Times the renderer's main-thread work each frame and writes
        // only frames over perfThresholdMs to topohorizon-perf.log, tagging ring re-snaps
        // and per-frame stitch/upload counts so a drop is diagnosable. NOTE: this measures
        // CPU submission cost (GL uploads, mesh combine, plan work), NOT GPU fill -- low
        // logged ms while FPS still sags points at GPU/fill-rate rather than us.
        public string SetPerf(bool on, int thresholdMs = 0)
        {
            if (thresholdMs > 0) perfThresholdMs = thresholdMs;
            if (on == perfOn) return PerfStatus();
            if (on)
            {
                try
                {
                    string path = Path.Combine(GamePaths.Logs, "topohorizon-perf.log");
                    perfWriter = new StreamWriter(path, append: true) { AutoFlush = true };
                    perfWriter.WriteLine($"==== perf start {DateTime.Now:yyyy-MM-dd HH:mm:ss} threshold={perfThresholdMs:F0}ms ====");
                    perfObservedFrames = perfLoggedFrames = 0; perfWorstMs = 0;
                    perfLastPcx = perfLastPcz = perfLastSeam = int.MinValue;
                    perfOn = true;
                    return $"clipmap perf-log ON: {path}\nThreshold {perfThresholdMs:F0} ms. Walk and rotate to catch drops, then: .topohorizon perf off";
                }
                catch (Exception ex) { perfWriter = null; perfOn = false; return "perf start failed: " + ex.Message; }
            }
            try { perfWriter?.WriteLine($"==== perf stop {DateTime.Now:HH:mm:ss} observed={perfObservedFrames} logged={perfLoggedFrames} worst={perfWorstMs:F1}ms ===="); perfWriter?.Dispose(); } catch { }
            perfWriter = null; perfOn = false;
            return $"clipmap perf-log OFF (flushed). observed={perfObservedFrames} logged={perfLoggedFrames} worst={perfWorstMs:F1}ms";
        }

        // --- Aerial perspective live controls (uniforms pushed each frame, no reload) ---
        public string SetAerial(bool on) { aerialOn = on; return AerialStatus(); }
        public string ToggleAerial() { aerialOn = !aerialOn; return AerialStatus(); }
        public string SetAerialStrength(float v) { aerialStrength = Math.Clamp(v, 0f, 1f); aerialOn = aerialStrength > 0f; return AerialStatus(); }
        public string SetAerialDensity(float v) { aerialDensity = Math.Max(0f, v); return AerialStatus(); }
        public string SetAerialTint(float v) { aerialTint = Math.Clamp(v, 0f, 1f); return AerialStatus(); }
        public string SetAerialHeight(float falloff) { aerialHeightFalloff = Math.Max(0f, falloff); return AerialStatus(); }
        public string SetSlopeShade(float v) { slopeShadeStrength = Math.Max(0f, v); return HillshadeStatus(); }
        public string SetHillshadeDebug(int mode)
        {
            hillshadeDebug = Math.Clamp(mode, 0, 2);
            return $"LOD hillshade debug = {hillshadeDebug:0} (0 off, 1 slope-steepness greyscale, 2 vSlope multiplier).";
        }
        public string HillshadeStatus()
            => $"LOD dynamic hillshade strength = {slopeShadeStrength:0.##} (0 = off). "
             + "Slopes lit by the live sun; strongest at low sun, flat at night.";
        // Per-channel extinction ratio = hue of the distance shift. Spread (R<G<B)
        // = saturated blue; flatten R,G up toward B = greyer; all equal = grey.
        public string SetAerialBeta(float r, float g, float b)
        { aerialBetaR = Math.Max(0f, r); aerialBetaG = Math.Max(0f, g); aerialBetaB = Math.Max(0f, b); return AerialStatus(); }

        // --- World-edge fade/cull live controls (shader uniforms; no re-mesh) ---
        public string WorldEdgeStatus()
            => worldEdgeOn
                ? string.Format("World-edge fade ON: cull box X[{0:0}..{1:0}] Z[{2:0}..{3:0}] (extent inset {4:0}), dissolve {5:0} blocks ({6}).",
                    worldExtMinX + worldEdgeInset, worldExtMaxX - worldEdgeInset,
                    worldExtMinZ + worldEdgeInset, worldExtMaxZ - worldEdgeInset,
                    worldEdgeInset, worldEdgeFade, worldEdgeFade > 0 ? "dissolve" : "hard cut")
                : "World-edge fade OFF.";
        public string SetWorldEdge(bool on)
        {
            if (on && !hasWorldExtent)
                return "World-edge fade needs a world box, which is auto-derived from the "
                     + "server's pyramid on connect. None known yet (unbounded world, or not "
                     + "yet received) — set lodWorldExtent in config to force one.";
            worldEdgeOn = on;
            return WorldEdgeStatus();
        }
        public string SetWorldEdgeInset(double v) { worldEdgeInset = (float)Math.Max(0, v); worldEdgeOn = hasWorldExtent; return WorldEdgeStatus(); }
        public string SetWorldEdgeFade(double v) { worldEdgeFade = (float)Math.Max(0, v); worldEdgeOn = hasWorldExtent; return WorldEdgeStatus(); }

        /// <summary>Apply the server's auto-derived world box (from the clipmap handshake).
        /// Enables the world-edge fade per the config's LodWorldEdge preference now that a
        /// box exists. Uniforms are read per-frame, so this takes effect immediately.</summary>
        public string SetWorldExtent(double minX, double minZ, double maxX, double maxZ)
        {
            worldExtMinX = minX; worldExtMinZ = minZ; worldExtMaxX = maxX; worldExtMaxZ = maxZ;
            hasWorldExtent = true;
            worldEdgeOn = config.LodWorldEdge;
            return WorldEdgeStatus();
        }
        public string AerialStatus()
        {
            float baseY = aerialBaseY ?? SeaLevelBlock;
            // Blue 1/e distance in metres (transmittance ~0.37) at base density.
            float oneOverE = aerialDensity > 0f && aerialBetaB > 0f
                ? 1f / (aerialDensity * aerialBetaB) : 0f;
            return $"LOD aerial perspective: {(aerialOn ? "ON" : "OFF")} strength={aerialStrength:0.##}, "
                 + $"density={aerialDensity:0.#####}/block (blue 1/e ~= {oneOverE:0}m), "
                 + $"beta=({aerialBetaR:0.##},{aerialBetaG:0.##},{aerialBetaB:0.##}), tint={aerialTint:0.##}, "
                 + $"heightFalloff={aerialHeightFalloff:0.#####}/block (base Y={baseY:0}). "
                 + "(aerial [on|off|strength v|density v|tint 0..1|height falloff])";
        }

        // --- R32/R33 snow-whitening live controls (uniforms pushed each frame, no reload) ---
        public string SetSnowStrength(float v) { snowStrength = Math.Clamp(v, 0f, 1f); return SnowStatus(); }
        public string SetSnowLine(float y) { snowLine = y; snowAuto = false; return SnowStatus(); }  // manual snowline
        public string SetSnowBand(float b) { snowBand = Math.Max(1f, b); return SnowStatus(); }
        public string SetSnowAuto() { snowAuto = true; lastAutoSnowFrame = long.MinValue; return SnowStatus(); }  // recompute next frame
        public string SetSnowThreshold(float c) { snowTempThreshold = c; lastAutoSnowFrame = long.MinValue; return SnowStatus(); }

        // R33: recompute the snowline from the live climate -- the altitude where the
        // current (season/day) temperature crosses the snow threshold. Two climate
        // samples give the altitude lapse; no gradient -> snow all-or-nothing by the
        // sea-level temperature. Same temperature signal that drives the real snow.
        private void UpdateAutoSnow(EntityPlayer entity)
        {
            try
            {
                var ba = capi.World?.BlockAccessor;
                if (ba == null) return;
                int seaLevel = SeaLevelBlock;
                int px = (int)entity.Pos.X, pz = (int)entity.Pos.Z;
                var cSea = ba.GetClimateAt(new BlockPos(px, seaLevel, pz), EnumGetClimateMode.NowValues);
                if (cSea == null) return;
                var cHi = ba.GetClimateAt(new BlockPos(px, seaLevel + 256, pz), EnumGetClimateMode.NowValues);
                float tSea = cSea.Temperature;
                float tHi = cHi?.Temperature ?? tSea;
                float lapse = (tHi - tSea) / 256f;     // deg C per block (negative as it cools with height)
                if (lapse < -1e-4f)
                    snowLine = seaLevel + (snowTempThreshold - tSea) / lapse;   // altitude where temp == threshold
                else
                    snowLine = (tSea <= snowTempThreshold) ? (seaLevel - 64f) : 100000f;  // flat: all or nothing
            }
            catch { }
        }
        public string SetSnowColor(string hex)
        {
            int c = ParseHexColor(hex);
            if (c < 0) return "Bad colour; use hex RGB like F2F6FB. " + SnowStatus();
            SetSnowColorRgb(c);
            return SnowStatus();
        }
        private void SetSnowColorRgb(int rgb)
        {
            snowR = ((rgb >> 16) & 0xFF) / 255f;
            snowG = ((rgb >> 8) & 0xFF) / 255f;
            snowB = (rgb & 0xFF) / 255f;
        }
        public string SnowStatus()
        {
            int hex = ((int)(snowR * 255) << 16) | ((int)(snowG * 255) << 8) | (int)(snowB * 255);
            string lineDesc = snowAuto
                ? $"AUTO snowline (climate, threshold {snowTempThreshold:0.#}C) at Y={snowLine:0}"
                : $"MANUAL snowline Y={snowLine:0}";
            return $"LOD snow: {(snowStrength > 0f ? "ON" : "OFF")} strength={snowStrength:0.##}, {lineDesc}, "
                 + $"band={snowBand:0}m, colour #{hex:X6}. "
                 + "(snow [on|off|auto|strength v|line Y|band m|threshold C|color hex])";
        }

        // Ordered (Bayer 4x4) dissolve over the outer LodEdgeFadeBlocks of the loaded
        // disc: as opaque real terrain nears its true radial edge it stochastically
        // discards, revealing the matching LOD already drawn behind it — a real→LOD
        // cross-fade with no grey and no hard circle. (Land only; water uses its own
        // alpha fade.)
        private static string DitherBlock(float band)
        {
            string b = band.ToString("0.0###", System.Globalization.CultureInfo.InvariantCulture);
            return " { float thzBand = " + b + "; float thzFade = clamp((length(worldPos.xz)" +
                " - (viewDistance - thzBand)) / max(1.0, thzBand), 0.0, 1.0); " +
                "float thzB[16] = float[16](0.0,8.0,2.0,10.0,12.0,4.0,14.0,6.0,3.0,11.0,1.0,9.0,15.0,7.0,13.0,5.0); " +
                "int thzI = (int(gl_FragCoord.x) & 3) + (int(gl_FragCoord.y) & 3) * 4; " +
                "if (thzFade > (thzB[thzI] + 0.5) / 16.0) discard; } // TopoHorizon: dither cross-fade to LOD";
        }

        private void PatchTerrainEdgeFade()
        {
            if (!config.LodPatchTerrainEdgeFade) { edgeFadePatched = true; return; }
            try
            {
                // Engine default programs are registered by EnumShaderProgram (into
                // shaderPrograms[]/shaderNames[]) but NOT into the by-name table, so
                // GetProgramByName(...) is always null — must use the enum.
                var opaque = capi.Render.GetEngineShader(EnumShaderProgram.Chunkopaque);
                var liquid = capi.Render.GetEngineShader(EnumShaderProgram.Chunkliquid);
                string ov = opaque?.VertexShader?.Code, of = opaque?.FragmentShader?.Code;
                string lf = liquid?.FragmentShader?.Code;
                if (string.IsNullOrEmpty(ov) || string.IsNullOrEmpty(of) || string.IsNullOrEmpty(lf))
                {
                    if (++edgeFadePatchTries >= EdgeFadePatchMaxTries)
                    {
                        edgeFadePatched = true;
                        capi.Logger.Warning("[TopoHorizon] edge-fade patch: chunk programs never appeared; leaving stock");
                    }
                    return;
                }

                float band = seamDitherOn ? config.LodEdgeFadeBlocks : 0f;
                string fogScale = Math.Max(0f, config.LodFogScale)
                    .ToString("0.0###", System.Globalization.CultureInfo.InvariantCulture);

                // chunkopaque: kill the radial fade/sky-tint + dither-dissolve into LOD.
                bool oFade = false, oDither = false;
                if (ov.Contains(OpaqueFadeNeedle)) { opaque.VertexShader.Code = ov.Replace(OpaqueFadeNeedle, OpaqueFadeReplacement); oFade = true; }
                if (band > 0f && of.Contains(OpaqueDitherNeedle)) { opaque.FragmentShader.Code = of.Replace(OpaqueDitherNeedle, OpaqueDitherKeep + DitherBlock(band)); oDither = true; }
                if (oFade || oDither) opaque.Compile();

                // chunkliquid: (1) vsh — kill the radial fresnel fade so water renders
                // to its loaded edge like land (covers the LOD); (2) fsh — colour-fog.
                bool lFade = false, lFog = false;
                string lv = liquid.VertexShader?.Code;
                if (!string.IsNullOrEmpty(lv) && lv.Contains(LiquidFadeNeedle))
                {
                    liquid.VertexShader.Code = lv.Replace(LiquidFadeNeedle, LiquidFadeReplacement);
                    lFade = true;
                }
                if (lf.Contains(LiquidColorFogNeedle))
                {
                    liquid.FragmentShader.Code = lf.Replace(LiquidColorFogNeedle,
                        "texColor = applyFog(texColor, fogAmount * " + fogScale + "); // TopoHorizon: clear distant water");
                    lFog = true;
                }
                if (lFade || lFog) liquid.Compile();

                edgeFadePatched = true;
                capi.Logger.Notification(
                    "[TopoHorizon] chunk edge patch applied — opaque(fade={0},dither={1}) liquid(fade={2},colorFog={3}) band={4}m fogScale={5}",
                    oFade, oDither, lFade, lFog, band, fogScale);
            }
            catch (Exception e)
            {
                edgeFadePatched = true;
                capi.Logger.Warning("[TopoHorizon] edge-fade patch threw: {0}", e.Message);
            }
        }
    }
}
