using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace TopoHorizon
{
    /// <summary>
    /// M2.5a-ii client-side voxel LOD renderer. Reads <see cref="LodColumnGrid"/>s
    /// streamed by the server (downsampled per-distance) from
    /// <see cref="HorizonClientStoreMod"/>, meshes them as cuboid columns with
    /// hidden-face culling (M2.3 mesher), and draws them with the proven
    /// world-space render protocol (origin-relative verts, per-tile MeshRefs,
    /// frustum cull incl. the degenerate-far-plane skip from Phase 6).
    ///
    /// Boxes render only past the real-chunk edge — the server's LOD ring
    /// skips chunks already covered by real geometry (see
    /// <c>HorizonServerMod.RescanRingForAllPlayers</c>), so the renderer trusts
    /// the streamed set as its near cutoff. No depth bias.
    ///
    /// Replaces the M2.3/M2.4 client-extract-and-downsample proof path; the
    /// loaded-chunks-only radius is gone, so the renderer can cover the full
    /// LOD ring (config.LodChunkRadius).
    /// </summary>
    public class VoxelLodRenderer : IRenderer
    {
        private const int CS = LodColumnExtractor.CS;       // 32
        // M2.8: bumped 2 -> 16 to drain the dirty queue after a cache load
        // (and after large detail-band transitions during walking) within
        // a couple of seconds instead of ~1 minute. Each mesh upload is a
        // tiny vertex buffer; cost per frame is negligible for the GPU.
        private const int MaxChunkMeshesPerFrame = 16;

        private readonly ICoreClientAPI capi;
        private readonly HorizonClientStoreMod store;
        private readonly HorizonConfig config;
        private readonly int radiusChunks;

        private double originX, originZ;
        private bool originSet;

        // --- M2.7 inspect-mode state (only used when config.LodInspectMode=true) ---
        // Per-chunk detail-0 cache. We extract from the client's loaded chunks once
        // and downsample to the configured detail level on the way to meshing, so
        // toggling detail doesn't re-touch the chunk column.
        private readonly Dictionary<(int X, int Z), LodColumnGrid> inspectDetail0 = new();
        // Per-chunk mesh for the currently-active inspect detail level.
        private readonly Dictionary<(int X, int Z), ChunkMesh> inspectChunks = new();
        private readonly HashSet<(int X, int Z)> inspectDirty = new();
        private int inspectActiveDetail = int.MinValue;
        private int inspectLastPcx = int.MinValue;
        private int inspectLastPcz = int.MinValue;
        private bool inspectWasOnLastFrame = false;
        private const int MaxInspectExtractsPerFrame = 2;
        private const int MaxInspectMeshesPerFrame = 4;

        private IShaderProgram shaderProg;
        private readonly Matrixf mvMat = new Matrixf();
        private readonly float[] clipMat = new float[16];
        private readonly float[] frustumPlanes = new float[24];

        private sealed class ChunkMesh
        {
            public MeshRef Ref;
            public int MinY, MaxY;
            public int Detail;
        }
        private readonly Dictionary<(int X, int Z), ChunkMesh> chunks = new();
        // Server-pushed updates land here; OnRenderFrame builds nearest-first
        // up to a per-frame budget so a heavy initial-sync batch doesn't stall
        // the GL thread.
        private readonly HashSet<(int X, int Z)> dirty = new();
        private readonly List<(int X, int Z)> _evict = new();
        // Per-frame counters surfaced via vstat so we can see what the actual
        // render path is doing (tile-culled vs frustum-culled vs drawn) and
        // distinguish 'gap because the chunk isn't in store' from 'gap
        // because the cull culled it'.
        private int lastFrameTileCulled, lastFrameFrustumCulled, lastFrameDrawn;

        // M2 renders BEFORE M1 (which is also at 0.35) so that at equal
        // post-bias depth, M2's color wins via OpenGL's GL_LESS test.
        // Without this, M1's alpha-faded heightmap could occlude M2 in
        // the M1 fade band (vd-48 .. vd) — visible as the empty/foggy
        // ring between the real-chunk edge and the first opaque M2
        // voxels. Real chunks (no bias) still win over both.
        public double RenderOrder => 0.34;
        public int RenderRange => 9999;

        public VoxelLodRenderer(ICoreClientAPI capi, HorizonClientStoreMod store, HorizonConfig config, int radiusChunks)
        {
            this.capi = capi;
            this.store = store;
            this.config = config;
            this.radiusChunks = Math.Max(1, radiusChunks);
            capi.Event.ReloadShader += LoadShader;
            LoadShader();
            store.ColumnsUpdated += OnColumnsUpdated;
            store.ColumnsEvicted += OnColumnsEvicted;
            // M2.8: HorizonClientStoreMod persists across disconnect/reconnect
            // but the renderer instance does NOT -- chunks dict and dirty set
            // start empty in this fresh instance. Mark every column the store
            // already has as dirty so the mesh pass picks them up. Also covers
            // the case where the cache-load LevelFinalize ran before this
            // constructor (if the renderer registration order ever flips).
            if (store.ColumnCount > 0)
            {
                var existing = new List<(int X, int Z)>(store.ColumnCount);
                foreach (var k in store.Columns.Keys) existing.Add(k);
                OnColumnsUpdated(existing);
                capi.Logger.Notification(
                    "[TopoHorizon] renderer caught up to {0} pre-existing store entries", existing.Count);
            }

            // M2.8 reconciliation tick. Safety net: whatever timing or
            // ordering issue ever causes a store entry to be missing from
            // both `chunks` and `dirty`, this catches it. Runs every 10 s;
            // negligible CPU cost (one HashSet contains-check per stored
            // chunk). The cheb-8 chunks that previously never meshed under
            // either the cache-load path or the constructor catch-up path
            // will be picked up here within at most 10 s of joining.
            capi.Event.RegisterGameTickListener(_ => ReconcileDirty(), 10000);
        }

        private void ReconcileDirty()
        {
            if (store == null) return;
            int added = 0;
            foreach (var k in store.Columns.Keys)
            {
                if (!chunks.ContainsKey(k) && dirty.Add(k)) added++;
            }
            if (added > 0)
            {
                capi.Logger.Notification(
                    "[TopoHorizon] reconcile: re-queued {0} store chunks missing from dirty/chunks " +
                    "(store={1} meshed={2} dirty-now={3})",
                    added, store.ColumnCount, chunks.Count, dirty.Count);
            }
        }

        /// <summary>
        /// Inspect-mode toggle for chat commands. Sets the config flag; the
        /// next render frame picks up the new state, extracting nearby chunks
        /// when turning on or freeing inspect resources when turning off.
        /// </summary>
        public void SetInspectMode(bool on) => config.LodInspectMode = on;

        /// <summary>
        /// Force every visible LOD chunk to render at this quadtree detail
        /// level. 0..MaxDetail; values outside that range are clamped. Called
        /// from <c>.topohorizon inspect detail N</c>; takes effect next frame.
        /// </summary>
        public void SetInspectDetail(int detail) =>
            config.LodInspectDetail = Math.Clamp(detail, 0, LodDetailLevels.MaxDetail);

        /// <summary>Chunk-Chebyshev radius around the player to extract for inspect mode.</summary>
        public void SetInspectRadius(int radius) =>
            config.LodInspectRadius = Math.Clamp(radius, 1, 64);

        public string InspectStatus() =>
            $"inspect mode={(config.LodInspectMode ? "ON" : "off")} detail={config.LodInspectDetail} " +
            $"radius={config.LodInspectRadius}  meshed={inspectChunks.Count} dirty={inspectDirty.Count} " +
            $"grids cached={inspectDetail0.Count}";

        // --- M2.8 debug visualization toggles (live, no re-mesh) ---

        public void SetDbgHideSides(bool on) => config.LodDbgHideSides = on;
        public void SetDbgOverdraw(bool on) => config.LodDbgOverdraw = on;
        public void SetDbgFlatShade(bool on) => config.LodDbgFlatShade = on;
        public void SetDbgRealOverLod(bool on) => config.LodDbgRealOverLod = on;

        public string DbgStatus() =>
            $"dbg sides={(config.LodDbgHideSides ? "HIDDEN" : "shown")}  " +
            $"over={(config.LodDbgOverdraw ? "ON (LOD wins all)" : "off")}  " +
            $"flat={(config.LodDbgFlatShade ? "ON (undark sides)" : "off")}  " +
            $"realover={(config.LodDbgRealOverLod ? "ON (real on top)" : "off")}";

        private void OnColumnsUpdated(IReadOnlyList<(int X, int Z)> keys)
        {
            foreach (var k in keys)
            {
                dirty.Add(k);
                // M2.6a: a new neighbor changes seam-face culling, so any
                // already-meshed cardinal neighbor needs to re-mesh. Chunks
                // not yet meshed will pick up this one as their neighbor on
                // their first mesh, so no need to add them.
                MarkNeighborDirty((k.X - 1, k.Z));
                MarkNeighborDirty((k.X + 1, k.Z));
                MarkNeighborDirty((k.X, k.Z - 1));
                MarkNeighborDirty((k.X, k.Z + 1));
            }
        }

        private void MarkNeighborDirty((int X, int Z) key)
        {
            if (chunks.ContainsKey(key)) dirty.Add(key);
        }

        // M2.5b polish: when the client store evicts cold chunks (Chebyshev-
        // furthest from camera) to stay under its cap, the renderer needs to
        // drop their meshes too — otherwise the GPU mesh outlives its source
        // grid and either renders stale data or leaks the MeshRef.
        private void OnColumnsEvicted(IReadOnlyList<(int X, int Z)> keys)
        {
            foreach (var k in keys)
            {
                if (chunks.TryGetValue(k, out var cm))
                {
                    if (cm.Ref != null) capi.Render.DeleteMesh(cm.Ref);
                    chunks.Remove(k);
                }
                dirty.Remove(k);
            }
        }

        private bool LoadShader()
        {
            shaderProg?.Dispose();
            shaderProg = capi.Shader.NewShaderProgram();
            shaderProg.VertexShader = capi.Shader.NewShader(EnumShaderType.VertexShader);
            shaderProg.FragmentShader = capi.Shader.NewShader(EnumShaderType.FragmentShader);
            shaderProg.VertexShader.Code = VertexShaderCode;
            shaderProg.FragmentShader.Code = FragmentShaderCode;
            capi.Shader.RegisterMemoryShaderProgram("voxellod", shaderProg);
            bool ok = shaderProg.Compile();
            capi.Logger.Notification("[TopoHorizon] VoxelLOD shader compile {0}", ok ? "OK" : "FAILED");
            return ok;
        }

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            EntityPlayer entity = capi.World?.Player?.Entity;
            if (entity == null || shaderProg == null) return;

            int pcx = (int)Math.Floor(entity.CameraPos.X / CS);
            int pcz = (int)Math.Floor(entity.CameraPos.Z / CS);

            if (!originSet)
            {
                originX = pcx * CS;
                originZ = pcz * CS;
                originSet = true;
            }

            // M2.7 inspect mode: walk the client's loaded chunks within
            // LodInspectRadius, extract them into LodColumnGrids on the
            // device, downsample to LodInspectDetail, and render the
            // resulting voxels on top of real chunks (LOD always wins the
            // depth test). The streamed path is suppressed while inspect
            // is on so the user sees a pure-LOD view of their surroundings.
            if (config.LodInspectMode)
            {
                RenderInspectFrame(entity, pcx, pcz);
                inspectWasOnLastFrame = true;
                return;
            }
            if (inspectWasOnLastFrame)
            {
                CleanupInspect();
                inspectWasOnLastFrame = false;
            }

            // Evict meshes outside the render radius (Chebyshev). The store may
            // hold them; only the GPU-resident mesh is dropped.
            _evict.Clear();
            foreach (var kv in chunks)
                if (Math.Max(Math.Abs(kv.Key.X - pcx), Math.Abs(kv.Key.Z - pcz)) > radiusChunks)
                    _evict.Add(kv.Key);
            foreach (var k in _evict)
            {
                if (chunks[k].Ref != null) capi.Render.DeleteMesh(chunks[k].Ref);
                chunks.Remove(k);
            }

            // Build up to N nearest-dirty chunks per frame. O(|dirty| * N) per
            // frame; |dirty| can be ~ ring size during initial sync. Refine
            // with a pri-queue if it becomes a hot spot (M2.5b material).
            int built = 0;
            while (built < MaxChunkMeshesPerFrame && dirty.Count > 0)
            {
                if (!TryPickNearestDirty(pcx, pcz, out var key)) break;
                dirty.Remove(key);
                int dist = Math.Max(Math.Abs(key.X - pcx), Math.Abs(key.Z - pcz));
                if (dist > radiusChunks) continue;   // out-of-range; skip mesh, leave evicted
                if (!store.TryGetColumn(key.X, key.Z, out var grid)) continue;
                BuildChunkMesh(key, grid);
                built++;
            }

            // Render.
            mvMat.Identity()
                 .Set(capi.Render.CameraMatrixOrigin)
                 .Translate(
                     (float)(originX - entity.CameraPos.X),
                     (float)(0      - entity.CameraPos.Y),
                     (float)(originZ - entity.CameraPos.Z));

            float[] proj = capi.Render.CurrentProjectionMatrix;
            MultiplyMat4(clipMat, proj, mvMat.Values);
            ExtractFrustumPlanes(clipMat);

            // M2.9: re-introduced near cutoff (config knob LodNearCutoffBlocks,
            // default 400; M2.8 had pinned it to 0). The CPU tile cull skips
            // tiles FULLY inside the near disc (every fragment would discard);
            // partial tiles render and the fragment stage trims them at the
            // disc boundary via the nearCutoff uniform.
            //
            // Why nonzero again: LOD is *for* distance, not the foreground.
            // With nearCutoff=0 the renderer drew LOD everywhere and leaned
            // entirely on the depth bias to keep it behind real chunks — but
            // stale inner-disc LOD (cached emitall data, or cuboid columns
            // that overshoot real water/cliffs by a block) then z-fights or
            // floats over real terrain right where the player is standing.
            // Discarding LOD fragments within LodNearCutoffBlocks makes LOD
            // genuinely invisible in the vicinity, which is the intent; real
            // chunks render there anyway. The cutoff (default 400) sits well
            // inside the real-chunk disc and below the fog-overlap band
            // (~0.85*viewDist), so the distant ring and the overlap band are
            // untouched. See doc/notes.lag-and-close-lod.md issue 2.
            int viewDist = ResolveViewDist();
            float nearCutoff = EffectiveNearCutoff(viewDist);
            float nearCutoffSq = nearCutoff * nearCutoff;
            float camX = (float)(entity.CameraPos.X - originX);
            float camZ = (float)(entity.CameraPos.Z - originZ);
            // XZ camera offset for the fragment-stage disc cull. Y is unused
            // (the disc is in XZ) so set to 0.
            float camOffX = (float)(originX - entity.CameraPos.X);
            float camOffZ = (float)(originZ - entity.CameraPos.Z);

            // M2.6b: live day-night brightness. DayLightStrength is ~1 at
            // noon, ~0 at midnight; MoonLightStrength fills in modestly so
            // moonlit terrain stays readable. Read each frame so the LOD
            // tracks the sky in sync with vanilla chunks.
            float dayBrightness = Math.Max(
                capi.World?.Calendar?.DayLightStrength ?? 1f,
                (capi.World?.Calendar?.MoonLightStrength ?? 0f) * 0.3f);
            // M2.6d: VS ambient fog — same uniforms the engine feeds to
            // standard.fsh / chunkopaque.vsh. Read live so weather changes
            // (rain, dawn, dusk, biome haze) take effect immediately.
            var fogColor = capi.Render.FogColor;
            float fogR = fogColor?.R ?? 0.7f;
            float fogG = fogColor?.G ?? 0.7f;
            float fogB = fogColor?.B ?? 0.8f;
            float fogMin = capi.Render.FogMin;
            float fogDensity = capi.Render.FogDensity;

            shaderProg.Use();
            capi.Render.GLEnableDepthTest();
            capi.Render.GLDepthMask(true);
            capi.Render.GlToggleBlend(false);
            shaderProg.UniformMatrix("projectionMatrix", proj);
            shaderProg.UniformMatrix("modelViewMatrix", mvMat.Values);
            shaderProg.Uniform("dayBrightness", dayBrightness);
            shaderProg.Uniform("fogColor", new Vec3f(fogR, fogG, fogB));
            shaderProg.Uniform("fogMin", fogMin);
            shaderProg.Uniform("fogDensity", fogDensity);
            shaderProg.Uniform("fogScale", 1f);
            shaderProg.Uniform("nearCutoff", nearCutoff);
            shaderProg.Uniform("seaLevel", 0f);
            shaderProg.Uniform("waterCutoff", 0f); // underwater cull is clipmap-only
            shaderProg.Uniform("cameraOffsetXZ", new Vec2f(camOffX, camOffZ));
            // M2.6e+: bias inversion threshold + smoothing band. At 0.85 *
            // viewDist real chunks are still opaque-textured, so M2 should
            // lose; past that they're mostly fog-colored, so M2 should win
            // and supply the actual distant terrain colors.
            // M2.8: top-only bias inversion. Sides + bottoms get a fixed
            // positive bias so the below-ground portion of LOD column sides
            // is hidden by the real-chunk terrain that would naturally
            // occlude it. dbg overdraw forces inspect-like always-win
            // behavior (negative bias for all faces, no distance gating)
            // so the user can see LOD where it exists without real-chunk
            // overlap.
            bool dbgOver = config.LodDbgOverdraw;
            shaderProg.Uniform("biasThreshold", dbgOver ? -1f : viewDist * 0.85f);
            shaderProg.Uniform("biasFadeWidth", dbgOver ? 1f : viewDist * 0.04f);
            shaderProg.Uniform("topOnlyBias", dbgOver ? 0.0f : 1.0f);
            shaderProg.Uniform("hideSides", config.LodDbgHideSides ? 1.0f : 0.0f);
            shaderProg.Uniform("flatShade", config.LodDbgFlatShade ? 1.0f : 0.0f);
            // M2.8 experiment: realOverLod=1 forces positive bias on every
            // LOD face, regardless of face type or distance. Real chunks
            // naturally win wherever they render. Pairs with the server's
            // /topohorizon emitall so LOD streams inside the disc for
            // comparison.
            shaderProg.Uniform("realOverLod", config.LodDbgRealOverLod ? 1.0f : 0.0f);
            int tileCulled = 0, frustumCulled = 0, drawn = 0;
            foreach (var kv in chunks)
            {
                var cm = kv.Value;
                if (cm.Ref == null) continue;
                float minx = (float)(kv.Key.X * CS - originX);
                float maxx = minx + CS;
                float minz = (float)(kv.Key.Z * CS - originZ);
                float maxz = minz + CS;
                if (TileInsideNearDisc(minx, minz, maxx, maxz, camX, camZ, nearCutoffSq)) { tileCulled++; continue; }
                if (!AabbInFrustum(minx, cm.MinY - 1f, minz, maxx, cm.MaxY + 1f, maxz)) { frustumCulled++; continue; }
                capi.Render.RenderMesh(cm.Ref);
                drawn++;
            }
            lastFrameTileCulled = tileCulled;
            lastFrameFrustumCulled = frustumCulled;
            lastFrameDrawn = drawn;
            shaderProg.Stop();
        }

        // M2.6e: true iff every corner of the tile's XZ footprint is inside
        // the near disc — every fragment would be discarded, so the tile can
        // be skipped entirely. Partial tiles (some inside, some outside) fall
        // through to RenderMesh and the fragment stage trims them at the
        // exact disc edge. Old behavior was "any corner inside" → entire tile
        // skipped, which left a viewDist+16 invisible gap at the seam.
        private static bool TileInsideNearDisc(float minx, float minz, float maxx, float maxz,
                                                float camX, float camZ, float ncSq)
        {
            float dx = Math.Max(Math.Abs(camX - minx), Math.Abs(maxx - camX));
            float dz = Math.Max(Math.Abs(camZ - minz), Math.Abs(maxz - camZ));
            return dx * dx + dz * dz < ncSq;
        }

        private bool TryPickNearestDirty(int pcx, int pcz, out (int X, int Z) best)
        {
            best = default;
            int bestDist = int.MaxValue;
            bool found = false;
            foreach (var k in dirty)
            {
                int d = Math.Max(Math.Abs(k.X - pcx), Math.Abs(k.Z - pcz));
                if (d < bestDist) { bestDist = d; best = k; found = true; }
            }
            return found;
        }

        private void BuildChunkMesh((int X, int Z) key, LodColumnGrid grid)
        {
            int minY = int.MaxValue, maxY = int.MinValue;
            foreach (var s in grid.Segments)
            {
                if (s.BottomY < minY) minY = s.BottomY;
                if (s.TopY > maxY) maxY = s.TopY;
            }
            if (minY > maxY) { minY = 0; maxY = 0; }

            // M2.6a: provide the 4 cardinal-direction neighbors so the mesher
            // can cull seam faces (cross-detail-aware). When the cardinal
            // neighbor is missing from the client store we now assume it's
            // covered (cull the wall) rather than emitting conservatively.
            // The mismatched-neighbor case is dominated by neighbors that
            // are inside the real-chunks disc (the server skips those, so
            // they never reach the client) — and there real chunks cover
            // the seam-facing geometry; emitting the LOD wall would
            // z-fight or visibly poke through. The minority case (chunks
            // at the LRU outer edge whose far neighbors are evicted) loses
            // its seam walls too, which makes distant LOD chunks read as
            // flat tops instead of full boxes — acceptable trade because
            // those chunks are far from the camera anyway.
            var neighbors = new LodNeighbors();
            var assumeCovered = new LodNeighborsAssumeCovered();
            assumeCovered.West = !store.TryGetColumn(key.X - 1, key.Z, out neighbors.West);
            assumeCovered.East = !store.TryGetColumn(key.X + 1, key.Z, out neighbors.East);
            assumeCovered.North = !store.TryGetColumn(key.X, key.Z - 1, out neighbors.North);
            assumeCovered.South = !store.TryGetColumn(key.X, key.Z + 1, out neighbors.South);

            // M2.6d: per-chunk Block.GetColor cache. GetColor reads pixels from
            // the texture atlas + applies the chunk's climate/season colormap,
            // so it has to run at least once per chunk per unique block id.
            // Sample at the chunk's center column at sea level so climate
            // varies as the player wanders across biomes.
            var localColor = new Dictionary<int, int>(8);
            int seaLevel = capi.World?.SeaLevel ?? 110;
            var centerPos = new BlockPos(key.X * CS + CS / 2, seaLevel, key.Z * CS + CS / 2);
            int ColorOfLocal(int blockId)
            {
                if (localColor.TryGetValue(blockId, out int cached)) return cached;
                cached = ColorFor(blockId, centerPos);
                localColor[blockId] = cached;
                return cached;
            }

            var mesh = LodColumnMesher.BuildMesh(grid, originX, originZ, ColorOfLocal, neighbors, assumeCovered);

            if (chunks.TryGetValue(key, out var old) && old.Ref != null)
                capi.Render.DeleteMesh(old.Ref);

            var cm = new ChunkMesh { MinY = minY, MaxY = maxY, Detail = grid.DetailLevel };
            if (mesh != null) cm.Ref = capi.Render.UploadMesh(mesh);
            chunks[key] = cm;  // store even if empty so we don't retry every frame
        }

        // --- M2.7 inspect mode ------------------------------------------------

        private void RenderInspectFrame(EntityPlayer entity, int pcx, int pcz)
        {
            int targetDetail = Math.Clamp(config.LodInspectDetail, 0, LodDetailLevels.MaxDetail);
            int radius = Math.Clamp(config.LodInspectRadius, 1, 64);

            // Detail level changed -> wipe meshes and re-mesh at new detail
            // (keep extracted detail-0 grids in the cache for the rebuild).
            if (targetDetail != inspectActiveDetail)
            {
                foreach (var cm in inspectChunks.Values)
                    if (cm.Ref != null) capi.Render.DeleteMesh(cm.Ref);
                inspectChunks.Clear();
                inspectActiveDetail = targetDetail;
                foreach (var k in inspectDetail0.Keys) inspectDirty.Add(k);
            }

            // Player crossed a chunk -> recompute which chunks should be in
            // the inspect radius. New chunks go to dirty; out-of-range ones
            // get evicted from both the mesh dict and the extract cache.
            if (pcx != inspectLastPcx || pcz != inspectLastPcz)
            {
                inspectLastPcx = pcx;
                inspectLastPcz = pcz;
                var toKeep = new HashSet<(int, int)>();
                for (int dz = -radius; dz <= radius; dz++)
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        var k = (pcx + dx, pcz + dz);
                        toKeep.Add(k);
                        if (!inspectChunks.ContainsKey(k)) inspectDirty.Add(k);
                    }
                var toEvict = new List<(int, int)>();
                foreach (var k in inspectChunks.Keys)
                    if (!toKeep.Contains(k)) toEvict.Add(k);
                foreach (var k in toEvict)
                {
                    if (inspectChunks[k].Ref != null) capi.Render.DeleteMesh(inspectChunks[k].Ref);
                    inspectChunks.Remove(k);
                    inspectDetail0.Remove(k);
                }
                foreach (var k in new List<(int, int)>(inspectDirty))
                    if (!toKeep.Contains(k)) inspectDirty.Remove(k);
            }

            // Extract + mesh dirty chunks (nearest-first, budgeted).
            int extracted = 0, meshed = 0;
            var nearestDirty = inspectDirty
                .OrderBy(k => Math.Max(Math.Abs(k.X - pcx), Math.Abs(k.Z - pcz)))
                .ToList();
            foreach (var key in nearestDirty)
            {
                if (extracted >= MaxInspectExtractsPerFrame && meshed >= MaxInspectMeshesPerFrame) break;

                if (!inspectDetail0.TryGetValue(key, out var d0))
                {
                    if (extracted >= MaxInspectExtractsPerFrame) continue;
                    d0 = ExtractClientChunk(key.X, key.Z);
                    if (d0 == null) continue;  // chunk not yet loaded; retry next frame
                    inspectDetail0[key] = d0;
                    extracted++;
                }

                if (meshed >= MaxInspectMeshesPerFrame) continue;
                var targetGrid = targetDetail > 0
                    ? LodColumnDownsampler.DownsampleTo(d0, targetDetail)
                    : d0;
                BuildInspectChunkMesh(key, targetGrid);
                inspectDirty.Remove(key);
                meshed++;
            }

            // Render. Same shader as the streamed path; biasThreshold=-1
            // forces the smoothstep in the vertex stage to always pick
            // negative bias (LOD wins the depth test), so the LOD voxels
            // are visible covering the real chunks underneath.
            mvMat.Identity()
                 .Set(capi.Render.CameraMatrixOrigin)
                 .Translate(
                     (float)(originX - entity.CameraPos.X),
                     (float)(0      - entity.CameraPos.Y),
                     (float)(originZ - entity.CameraPos.Z));

            float[] proj = capi.Render.CurrentProjectionMatrix;
            MultiplyMat4(clipMat, proj, mvMat.Values);
            ExtractFrustumPlanes(clipMat);

            float dayBrightness = Math.Max(
                capi.World?.Calendar?.DayLightStrength ?? 1f,
                (capi.World?.Calendar?.MoonLightStrength ?? 0f) * 0.3f);
            var fogColor = capi.Render.FogColor;
            float fogR = fogColor?.R ?? 0.7f;
            float fogG = fogColor?.G ?? 0.7f;
            float fogB = fogColor?.B ?? 0.8f;
            float fogMin = capi.Render.FogMin;
            float fogDensity = capi.Render.FogDensity;
            float camOffX = (float)(originX - entity.CameraPos.X);
            float camOffZ = (float)(originZ - entity.CameraPos.Z);

            shaderProg.Use();
            capi.Render.GLEnableDepthTest();
            capi.Render.GLDepthMask(true);
            capi.Render.GlToggleBlend(false);
            shaderProg.UniformMatrix("projectionMatrix", proj);
            shaderProg.UniformMatrix("modelViewMatrix", mvMat.Values);
            shaderProg.Uniform("dayBrightness", dayBrightness);
            shaderProg.Uniform("fogColor", new Vec3f(fogR, fogG, fogB));
            shaderProg.Uniform("fogMin", fogMin);
            shaderProg.Uniform("fogDensity", fogDensity);
            shaderProg.Uniform("fogScale", 1f);
            shaderProg.Uniform("nearCutoff", 0f);
            shaderProg.Uniform("seaLevel", 0f);
            shaderProg.Uniform("waterCutoff", 0f); // underwater cull is clipmap-only
            shaderProg.Uniform("cameraOffsetXZ", new Vec2f(camOffX, camOffZ));
            shaderProg.Uniform("biasThreshold", -1f);
            shaderProg.Uniform("biasFadeWidth", 1f);
            // Inspect mode: ignore per-vertex face type, apply the (forced
            // always-negative) bias to all faces so LOD wins over real
            // chunks uniformly. The whole point of inspect mode is to
            // judge LOD voxel quality on top of real chunks; we don't want
            // real terrain to occlude any side of the cuboid here.
            shaderProg.Uniform("topOnlyBias", 0.0f);
            // Debug toggles do not apply in inspect mode (we want the
            // honest LOD view; debug shading would confuse inspection).
            shaderProg.Uniform("hideSides", 0.0f);
            shaderProg.Uniform("flatShade", 0.0f);
            shaderProg.Uniform("realOverLod", 0.0f);

            int drawn = 0, frustumCulled = 0;
            foreach (var kv in inspectChunks)
            {
                var cm = kv.Value;
                if (cm.Ref == null) continue;
                float minx = (float)(kv.Key.X * CS - originX);
                float maxx = minx + CS;
                float minz = (float)(kv.Key.Z * CS - originZ);
                float maxz = minz + CS;
                if (!AabbInFrustum(minx, cm.MinY - 1f, minz, maxx, cm.MaxY + 1f, maxz)) { frustumCulled++; continue; }
                capi.Render.RenderMesh(cm.Ref);
                drawn++;
            }
            lastFrameDrawn = drawn;
            lastFrameFrustumCulled = frustumCulled;
            lastFrameTileCulled = 0;
            shaderProg.Stop();
        }

        private void BuildInspectChunkMesh((int X, int Z) key, LodColumnGrid grid)
        {
            int minY = int.MaxValue, maxY = int.MinValue;
            foreach (var s in grid.Segments)
            {
                if (s.BottomY < minY) minY = s.BottomY;
                if (s.TopY > maxY) maxY = s.TopY;
            }
            if (minY > maxY) { minY = 0; maxY = 0; }

            // Cross-chunk neighbors come from the inspect cache. Downsample
            // each neighbor's detail-0 grid to match the meshed chunk's
            // detail level so SolidInRect can do its cross-detail coverage
            // check correctly.
            int detail = grid.DetailLevel;
            var neighbors = new LodNeighbors();
            var assumeCovered = new LodNeighborsAssumeCovered();
            assumeCovered.West = !TryGetInspectNeighborAtDetail(key.X - 1, key.Z, detail, out neighbors.West);
            assumeCovered.East = !TryGetInspectNeighborAtDetail(key.X + 1, key.Z, detail, out neighbors.East);
            assumeCovered.North = !TryGetInspectNeighborAtDetail(key.X, key.Z - 1, detail, out neighbors.North);
            assumeCovered.South = !TryGetInspectNeighborAtDetail(key.X, key.Z + 1, detail, out neighbors.South);

            var localColor = new Dictionary<int, int>(8);
            int seaLevel = capi.World?.SeaLevel ?? 110;
            var centerPos = new BlockPos(key.X * CS + CS / 2, seaLevel, key.Z * CS + CS / 2);
            int ColorOfLocal(int blockId)
            {
                if (localColor.TryGetValue(blockId, out int cached)) return cached;
                cached = ColorFor(blockId, centerPos);
                localColor[blockId] = cached;
                return cached;
            }

            var mesh = LodColumnMesher.BuildMesh(grid, originX, originZ, ColorOfLocal, neighbors, assumeCovered);

            if (inspectChunks.TryGetValue(key, out var old) && old.Ref != null)
                capi.Render.DeleteMesh(old.Ref);

            var cm = new ChunkMesh { MinY = minY, MaxY = maxY, Detail = detail };
            if (mesh != null) cm.Ref = capi.Render.UploadMesh(mesh);
            inspectChunks[key] = cm;
        }

        private bool TryGetInspectNeighborAtDetail(int cx, int cz, int targetDetail, out LodColumnGrid grid)
        {
            if (!inspectDetail0.TryGetValue((cx, cz), out var d0))
            {
                grid = null;
                return false;
            }
            grid = targetDetail > 0 ? LodColumnDownsampler.DownsampleTo(d0, targetDetail) : d0;
            return true;
        }

        // Build a detail-0 grid from the client's already-loaded chunks at
        // (cx, cz). Returns null if no sub-chunk of the column is loaded
        // (the client hasn't streamed the chunk yet); the caller leaves the
        // entry in the dirty set so we retry on the next frame.
        private LodColumnGrid ExtractClientChunk(int cx, int cz)
        {
            int sizeY = capi.World.BlockAccessor.MapSizeY / CS;
            var column = new IWorldChunk[sizeY];
            bool anyLoaded = false;
            for (int cy = 0; cy < sizeY; cy++)
            {
                column[cy] = capi.World.BlockAccessor.GetChunk(cx, cy, cz);
                if (column[cy] != null) anyLoaded = true;
            }
            if (!anyLoaded) return null;
            return LodColumnExtractor.Extract(column, cx, cz);
        }

        private void CleanupInspect()
        {
            foreach (var cm in inspectChunks.Values)
                if (cm.Ref != null) capi.Render.DeleteMesh(cm.Ref);
            inspectChunks.Clear();
            inspectDetail0.Clear();
            inspectDirty.Clear();
            inspectActiveDetail = int.MinValue;
            inspectLastPcx = int.MinValue;
            inspectLastPcz = int.MinValue;
        }

        // M2.6d: blockId -> packed 0xRRGGBB using VS's own world-map color
        // (Block.GetColor) — the texture-averaged + climate-tinted pixel value
        // the engine uses for the in-game map. Falls back to the M1 material
        // palette for blocks GetColor doesn't resolve. The result is then
        // shaded per-face by the mesher and lit per-fragment by the shader.
        private int ColorFor(int blockId, BlockPos pos)
        {
            var block = capi.World?.GetBlock(blockId);
            if (block != null)
            {
                int rgba = block.GetColor(capi, pos);  // RGBA-as-int: R in low byte
                // Reject the GetColor zero-fallback for textureless blocks
                // (returns 0 = transparent black). Use palette in that case.
                if ((rgba & 0xFFFFFF) != 0)
                {
                    int r = rgba & 0xFF;
                    int g = (rgba >> 8) & 0xFF;
                    int b = (rgba >> 16) & 0xFF;
                    return (r << 16) | (g << 8) | b;
                }
            }
            return PaletteFor(block?.BlockMaterial ?? EnumBlockMaterial.Air);
        }

        private static int PaletteFor(EnumBlockMaterial mat)
        {
            switch (mat)
            {
                case EnumBlockMaterial.Soil:    return 0x825F3C;
                case EnumBlockMaterial.Gravel:  return 0x6E5F50;
                case EnumBlockMaterial.Sand:    return 0xD2C391;
                case EnumBlockMaterial.Wood:    return 0x6E4B2D;
                case EnumBlockMaterial.Leaves:  return 0x3C6428;
                case EnumBlockMaterial.Stone:   return 0x828282;
                case EnumBlockMaterial.Ore:     return 0x5A5A5A;
                case EnumBlockMaterial.Liquid:  return 0x3264B4;
                case EnumBlockMaterial.Lava:    return 0xDC501E;
                case EnumBlockMaterial.Snow:    return 0xF0F5FA;
                case EnumBlockMaterial.Ice:     return 0xBEDCF0;
                case EnumBlockMaterial.Metal:   return 0xAAAAAF;
                case EnumBlockMaterial.Mantle:  return 0x501E1E;
                case EnumBlockMaterial.Plant:   return 0x4B822D;
                case EnumBlockMaterial.Glass:   return 0xBEDCF0;
                case EnumBlockMaterial.Ceramic: return 0xA58273;
                case EnumBlockMaterial.Cloth:   return 0xC8B48C;
                case EnumBlockMaterial.Brick:   return 0xA55037;
                case EnumBlockMaterial.Fire:    return 0xF06E32;
                default:                        return 0xC800C8;  // missing-mapping magenta
            }
        }

        private static void MultiplyMat4(float[] outM, float[] a, float[] b)
        {
            for (int c = 0; c < 4; c++)
                for (int r = 0; r < 4; r++)
                    outM[c * 4 + r] =
                        a[0 * 4 + r] * b[c * 4 + 0] +
                        a[1 * 4 + r] * b[c * 4 + 1] +
                        a[2 * 4 + r] * b[c * 4 + 2] +
                        a[3 * 4 + r] * b[c * 4 + 3];
        }

        private void ExtractFrustumPlanes(float[] m)
        {
            SetPlane(0, m[3] + m[0], m[7] + m[4], m[11] + m[8],  m[15] + m[12]);
            SetPlane(1, m[3] - m[0], m[7] - m[4], m[11] - m[8],  m[15] - m[12]);
            SetPlane(2, m[3] + m[1], m[7] + m[5], m[11] + m[9],  m[15] + m[13]);
            SetPlane(3, m[3] - m[1], m[7] - m[5], m[11] - m[9],  m[15] - m[13]);
            SetPlane(4, m[3] + m[2], m[7] + m[6], m[11] + m[10], m[15] + m[14]);
            SetPlane(5, m[3] - m[2], m[7] - m[6], m[11] - m[10], m[15] - m[14]);
        }

        private void SetPlane(int i, float a, float b, float c, float d)
        {
            frustumPlanes[i * 4 + 0] = a; frustumPlanes[i * 4 + 1] = b;
            frustumPlanes[i * 4 + 2] = c; frustumPlanes[i * 4 + 3] = d;
        }

        private bool AabbInFrustum(float minx, float miny, float minz, float maxx, float maxy, float maxz)
        {
            for (int i = 0; i < 6; i++)
            {
                float a = frustumPlanes[i * 4 + 0], b = frustumPlanes[i * 4 + 1];
                float c = frustumPlanes[i * 4 + 2], d = frustumPlanes[i * 4 + 3];
                if (a * a + b * b + c * c < 1e-6f) continue;  // degenerate far plane (infinite-far projection)
                float px = a >= 0 ? maxx : minx;
                float py = b >= 0 ? maxy : miny;
                float pz = c >= 0 ? maxz : minz;
                if (a * px + b * py + c * pz + d < 0) return false;
            }
            return true;
        }

        /// <summary>
        /// Diagnostic: snapshot of view distance, store size, distance bands,
        /// and the nearest stored chunks with their would-be-culled flag. Used
        /// by /topohorizon vstat to verify whether near-player LOD artifacts
        /// are a cull bug, a sending bug, or visual misreading.
        /// </summary>
        // LastApprovedViewDistance is 0 in the common case where the server's
        // approved value matches ClientSettings.ViewDistance, because VS's
        // ClientWorldPlayerData.UpdateFromPacket short-circuits the update
        // when (mode.ViewDistance == ClientSettings.ViewDistance) — verified
        // in the VintagestoryLib decompile. The field never gets written, so
        // it stays at its 0 default. DesiredViewDistance carries the real
        // value. Take the max with a sane floor so the disc cull works
        // regardless of which signal is live.
        private int ResolveViewDist()
        {
            int approved = capi.World.Player.WorldData?.LastApprovedViewDistance ?? 0;
            int desired = capi.World.Player.WorldData?.DesiredViewDistance ?? 0;
            int vd = Math.Max(approved, desired);
            return vd > 0 ? vd : 256;
        }

        // M2.11 dead-band guard: the configured near cutoff (default 400) hides
        // LOD close to the camera so it doesn't z-fight/float over real terrain.
        // But at small view distances that fixed value can exceed where real
        // chunks stop, leaving a ring with neither real chunks nor visible LOD.
        // Never hide LOD past the seam (the real-chunk edge ≈ viewDist, minus
        // the fog-overlap band the server emits into), so LOD is visible right
        // where real chunks end regardless of view distance. At normal/large
        // view distances seam ≫ 400, so the configured value is used unchanged.
        private float EffectiveNearCutoff(int viewDist)
        {
            float nc = Math.Max(0f, config.LodNearCutoffBlocks);
            float seamBlocks = viewDist - Math.Max(0f, config.LodFogOverlapBlocks);
            if (seamBlocks > 0f && seamBlocks < nc) nc = seamBlocks;
            return nc;
        }

        public string DumpStats()
        {
            EntityPlayer entity = capi.World?.Player?.Entity;
            if (entity == null) return "[vstat] no player entity";

            int approvedVD = capi.World.Player.WorldData?.LastApprovedViewDistance ?? -1;
            int desiredViewDist = capi.World.Player.WorldData?.DesiredViewDistance ?? -1;
            int viewDist = ResolveViewDist();
            // Match the actual render-side cull (config-driven nearCutoff,
            // dead-band-clamped to the seam — see EffectiveNearCutoff).
            float nearCutoff = EffectiveNearCutoff(viewDist);
            float ncSq = nearCutoff * nearCutoff;
            int pcx = (int)Math.Floor(entity.CameraPos.X / CS);
            int pcz = (int)Math.Floor(entity.CameraPos.Z / CS);
            float camWorldX = (float)entity.CameraPos.X;
            float camWorldZ = (float)entity.CameraPos.Z;

            var sb = new StringBuilder();
            sb.AppendFormat("[vstat] player chunk ({0},{1}) camPos ({2:F0},{3:F0})\n",
                pcx, pcz, camWorldX, camWorldZ);
            sb.AppendFormat("[vstat] viewDist={0} (approved={1} desired={2}) nearCutoff={3:F0} blocks\n",
                viewDist, approvedVD, desiredViewDist, nearCutoff);
            sb.AppendFormat("[vstat] store: {0} chunks  meshed: {1}  dirty: {2}\n",
                store.ColumnCount, chunks.Count, dirty.Count);
            sb.AppendFormat("[vstat] cache: {0}\n", store.CacheStats());
            sb.AppendFormat("[vstat] last frame: drawn={0}  tileCulled={1}  frustumCulled={2}\n",
                lastFrameDrawn, lastFrameTileCulled, lastFrameFrustumCulled);

            // Distance-band histogram (chunk-Chebyshev to player).
            int[] bands = new int[8];
            int[] bandEdges = { 1, 2, 3, 4, 8, 16, 32, int.MaxValue };
            string[] bandLabels = { "0", "1", "2", "3", "4-7", "8-15", "16-31", "32+" };
            (int X, int Z) nearestKey = default;
            int nearestCheb = int.MaxValue;
            foreach (var kv in store.Columns)
            {
                int cheb = Math.Max(Math.Abs(kv.Key.X - pcx), Math.Abs(kv.Key.Z - pcz));
                for (int b = 0; b < bands.Length; b++)
                    if (cheb < bandEdges[b]) { bands[b]++; break; }
                if (cheb < nearestCheb) { nearestCheb = cheb; nearestKey = kv.Key; }
            }
            sb.Append("[vstat] store-bands (cheb chunks):");
            for (int b = 0; b < bands.Length; b++) sb.AppendFormat(" {0}={1}", bandLabels[b], bands[b]);
            sb.Append("\n");

            // Boundary-ring (cheb 30-34) quadrant histogram: if one
            // quadrant has many fewer chunks than the others, the gap is
            // directional and points at a bias in either the server's
            // emit logic or the client LRU's tied-eviction order.
            int qN = 0, qS = 0, qE = 0, qW = 0;  // cardinal-ish strips
            int qNE = 0, qSE = 0, qSW = 0, qNW = 0;  // diagonal quadrants
            foreach (var kv in store.Columns)
            {
                int dx = kv.Key.X - pcx;
                int dz = kv.Key.Z - pcz;
                int cheb = Math.Max(Math.Abs(dx), Math.Abs(dz));
                if (cheb < 30 || cheb > 34) continue;
                // cardinal-ish: the smaller axis is within 4 of zero;
                // anything else is a diagonal quadrant.
                if (Math.Abs(dz) <= 4 && dx > 0) qE++;
                else if (Math.Abs(dz) <= 4 && dx < 0) qW++;
                else if (Math.Abs(dx) <= 4 && dz > 0) qS++;
                else if (Math.Abs(dx) <= 4 && dz < 0) qN++;
                else if (dx > 0 && dz > 0) qSE++;
                else if (dx > 0 && dz < 0) qNE++;
                else if (dx < 0 && dz > 0) qSW++;
                else if (dx < 0 && dz < 0) qNW++;
            }
            sb.AppendFormat("[vstat] cheb 30-34 by quadrant: N={0} S={1} E={2} W={3}  NE={4} SE={5} SW={6} NW={7}\n",
                qN, qS, qE, qW, qNE, qSE, qSW, qNW);

            // Nearest stored chunks by NEAREST-corner distance (block units),
            // with both the all-corners-inside cull (what the render path
            // actually uses post-M2.6e) and the nearest-distance for
            // context. Increased to 24 entries so the cardinal-cheb-32+
            // chunks past the disc are visible alongside the diagonal
            // cheb-22-25 chunks that hug the disc edge.
            var nearest = new List<((int X, int Z) K, float NearDist, float FarDist, int Cheb)>(store.ColumnCount);
            foreach (var kv in store.Columns)
            {
                float minx = (float)(kv.Key.X * CS);
                float maxx = minx + CS;
                float minz = (float)(kv.Key.Z * CS);
                float maxz = minz + CS;
                float ndx = Math.Max(0f, Math.Max(camWorldX - maxx, minx - camWorldX));
                float ndz = Math.Max(0f, Math.Max(camWorldZ - maxz, minz - camWorldZ));
                float fdx = Math.Max(Math.Abs(camWorldX - minx), Math.Abs(maxx - camWorldX));
                float fdz = Math.Max(Math.Abs(camWorldZ - minz), Math.Abs(maxz - camWorldZ));
                int cheb = Math.Max(Math.Abs(kv.Key.X - pcx), Math.Abs(kv.Key.Z - pcz));
                nearest.Add((kv.Key, (float)Math.Sqrt(ndx * ndx + ndz * ndz), (float)Math.Sqrt(fdx * fdx + fdz * fdz), cheb));
            }
            nearest.Sort((a, b) => a.NearDist.CompareTo(b.NearDist));
            int show = Math.Min(60, nearest.Count);
            sb.AppendFormat("[vstat] nearest {0} stored chunks (sorted by near-block-distance):\n", show);
            for (int i = 0; i < show; i++)
            {
                var (key, near, far, cheb) = nearest[i];
                bool meshed = chunks.ContainsKey(key);
                int detail = chunks.TryGetValue(key, out var cm) ? cm.Detail : -1;
                // tileCulled = farthest corner inside disc; matches the
                // actual render path (was previously using nearest-corner,
                // which gave misleading cull=Y on chunks the renderer was
                // happily drawing).
                bool tileCulled = far * far < ncSq;
                sb.AppendFormat("  ({0,5},{1,5}) cheb={2,3} near={3,5:F0} far={4,5:F0}  meshed={5}{6}  tileCull={7}\n",
                    key.X, key.Z, cheb, near, far,
                    meshed ? "Y" : "n", meshed ? $" d{detail}" : "  ",
                    tileCulled ? "Y" : "n");
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            if (store != null)
            {
                store.ColumnsUpdated -= OnColumnsUpdated;
                store.ColumnsEvicted -= OnColumnsEvicted;
            }
            foreach (var kv in chunks)
                if (kv.Value.Ref != null) capi.Render.DeleteMesh(kv.Value.Ref);
            chunks.Clear();
            CleanupInspect();
            shaderProg?.Dispose();
            shaderProg = null;
        }

        // M2.6b lighting: location=2 carries the per-vertex packed light
        // (5 bits sky, 5 bits block, matching VS's MaxLightLevel=32). The
        // vertex stage normalizes both into the 0..1 range; the fragment
        // stage picks the brighter of sky*day vs block, with a small
        // ambient floor so distant terrain never crushes to pure black at
        // night.
        //
        // M2.6d fog: matches VS's standard distance-fog (cloudmap.fsh
        // getFogLevel) modulo the height-based flatFog term — close enough
        // that the LOD blends into vanilla chunks at the seam in typical
        // conditions. View-space depth is the same as camera-relative world
        // distance (rotation invariant), so length(viewPos.xyz) is fine.
        internal const string VertexShaderCode = @"
#version 330 core
layout(location = 0) in vec3 vertex;
layout(location = 1) in vec4 color;
layout(location = 2) in uint flags;
uniform mat4 projectionMatrix;
uniform mat4 modelViewMatrix;
// XZ translation from the renderer's mesh origin to the camera position
// (origin - cameraPos). Lets the fragment stage recover the camera-relative
// XZ world distance for the M2.6e seam-disc discard; rotation-invariant, so
// pitch/yaw don't shift the cull boundary.
uniform vec2 cameraOffsetXZ;
// Distance-dependent depth-bias control. biasThreshold is roughly where
// real chunks transition from opaque-and-textured to opaque-but-fog-colored
// (~0.85 * viewDist); biasFadeWidth smooths the sign flip around that
// distance so the seam doesn't z-fight at exactly the threshold.
uniform float biasThreshold;
uniform float biasFadeWidth;
// M2.8: when 1, apply the distance-bias inversion only to top faces
// (per-vertex face-type field, flags bits 10-11). Sides and bottoms
// get a fixed positive bias so real chunks naturally occlude their
// below-ground portion. When 0 (inspect mode and dbg over), all faces
// get the bias inversion so LOD wins unconditionally.
uniform float topOnlyBias;
// M2.8 experiment: when 1, every LOD face uses a fixed positive bias
// so real chunks ALWAYS win the depth test where they exist. Pairs
// with the server emitall override so LOD streams inside the disc
// for visualization, and real chunks render on top.
uniform float realOverLod;
// Debug demo-lod (.topohorizon demo-lod): a fixed negative NDC push so the demo
// LOD draws ON TOP of the real terrain near the player (the normal distance bias
// makes LOD lose up close). 0 for the normal horizon render; ~0.0008 for the demo
// pass. Applied after the distance bias so it dominates it. ASCII only.
uniform float lodDepthPush;
// R36 dynamic hillshade: live sun direction (world, normalized) and strength.
// The surface normal is packed per-vertex into flags bits 13-28 (8-bit signed
// nx,nz); ny is reconstructed here and shaded by N.L against the live sun, so the
// far hills light with the real time of day instead of a baked fixed-NW Lambert.
// slopeShade 0 (e.g. uniform unset on the legacy voxel path) = no hillshade.
uniform vec3 sunDir;
uniform float slopeShade;
out float vSlope;
out float vSlopeMag;   // debug: |horizontal normal| = decoded slope steepness
out vec4 vColor;
out float vSky;
out float vBlock;
out float vDepth;
out float vXZDist;
// Absolute world Y of the vertex (the mesher writes segment BottomY/TopY
// straight into vertex.y), used by the fragment stage's underwater cull.
out float vWorldY;
// 1.0 when this vertex belongs to a water column (flags bit 12, set by the
// mesher when the column's top block is liquid) -- the underwater cull uses
// this instead of an elevation test so it works for upland water too.
out float vWaterCol;
// M2.8 debug visualization: per-vertex face type info passed to
// fragment for hide-sides discard and flat-shade un-darkening.
out float vIsTop;
out float vShadeFactor;
// Origin-relative world XZ (vertex.xz) for the world-edge box fade/cull in the fsh.
out vec2 vOriginRelXZ;
void main() {
    vec4 viewPos = modelViewMatrix * vec4(vertex, 1.0);
    vec4 clipPos = projectionMatrix * viewPos;
    vec2 worldRelXZ = vertex.xz + cameraOffsetXZ;
    float xzDist = length(worldRelXZ);
    // Depth bias: the LOD must LOSE to real terrain everywhere real terrain
    // exists (positive bias, hidden behind real chunks). It is neutralized past
    // the real edge by biasFar (below), so beyond the loaded disc it renders at
    // its true depth.
    //
    // R26: this used to be a distance-varying topBias = mix(1, -1, smoothstep(..))
    // that let the LOD WIN (negative bias) in the ring ~[0.85,1.0]*viewDist, to
    // cover real chunks that VS faded toward the fog/sky colour near the disc edge.
    // But since R4f we patch chunkopaque so real chunks render OPAQUE to their edge
    // -- there is no fog-fade left to cover -- so that win was obsolete and actively
    // harmful: in that ring the coarse LOD drew OVER the real terrain (masking the
    // real trees -> the clearing), and the bias zero-crossing at ~0.85*viewDist
    // put LOD and real at equal depth -> z-fight shimmer. Always lose instead.
    float topBias  = 1.0;
    float sideBias = 1.0;
    // 2-bit face-type field in flags bits 10-11: 0=bottom 1=NS 2=EW 3=top.
    uint faceType = (flags >> 10u) & 0x3u;
    float isTop = (faceType == 3u) ? 1.0 : 0.0;
    float shadeFactor =
        (faceType == 0u) ? 0.45 :
        (faceType == 1u) ? 0.80 :
        (faceType == 2u) ? 0.65 : 1.0;
    vIsTop = isTop;
    vShadeFactor = shadeFactor;
    // R36 dynamic hillshade: decode the packed surface normal (bits 13-28; only
    // surface top faces carry one, others decode to flat -> 1.0) and shade vs the
    // live sun. Normalize by sun height so flats stay 1.0; fade out below ~9 deg so
    // night terrain goes flat-ambient instead of inverting.
    int nxR = int((flags >> 13u) & 0xFFu); if (nxR > 127) nxR -= 256;
    int nzR = int((flags >> 21u) & 0xFFu); if (nzR > 127) nzR -= 256;
    float snx = float(nxR) / 127.0;
    float snz = float(nzR) / 127.0;
    float sny = sqrt(max(0.0, 1.0 - snx * snx - snz * snz));
    float sunUp = sunDir.y;
    float lambert = max(0.0, snx * sunDir.x + sny * sunUp + snz * sunDir.z);
    // RELATIVE modulation around 1.0: flat ground (lambert == sunUp) stays exactly 1.0
    // at ANY sun height, and the deviation is bounded by the slope's facing toward/away
    // from the sun -- NOT amplified by 1/sunUp. That avoids the harsh two-tone banding
    // at low sun (which read as squashed/flat). gain sets the contrast; clamp caps it.
    float relSlope = clamp(1.0 + (lambert - sunUp) * 1.5, 0.6, 1.35);
    // Fade ONLY as the sun crosses below the horizon (night), not when merely low.
    float dayFade = smoothstep(-0.05, 0.02, sunUp);
    vSlope = 1.0 + (relSlope - 1.0) * slopeShade * dayFade;
    vSlopeMag = length(vec2(snx, snz));
    float useTopForAll = 1.0 - topOnlyBias;
    float pickTop  = max(isTop, useTopForAll);
    float biasMul  = mix(sideBias, topBias, pickTop);
    // realOverLod=1 forces ALL faces to positive bias (sideBias=+1.0),
    // overriding whatever the top/side branches chose. LOD always loses
    // to real chunks at the same depth wherever they exist.
    biasMul = mix(biasMul, sideBias, realOverLod);
    // R23: the +/-0.0001 bias only matters in the LOD<->real-chunk overlap band
    // (out to ~viewDist) -- beyond the loaded disc there are no real chunks to
    // order against. Out there the natural far NDC is already ~0.99999, so the
    // positive SIDE bias (+1) would push it past 1.0 and the GPU clips those riser
    // faces, leaving gaps that show sky through distant hills (worse head-on, since
    // NDC works on along-axis depth). Fade the bias to 0 just past the disc so far
    // geometry keeps its natural sub-1.0 depth. viewDist = biasThreshold / 0.85.
    float viewDistApprox = biasThreshold / 0.85;
    float biasFar = 1.0 - smoothstep(viewDistApprox, viewDistApprox * 1.15, xzDist);
    biasMul *= biasFar;
    clipPos.z += clipPos.w * biasMul * 0.0001;
    // R22: no NDC clamp here. The old min(clipPos.z, w * 0.99999) flattened any
    // geometry past NDC 0.99999 onto the far plane, and with the engine's tiny near
    // plane that threshold is reached ~15 km out -- far short of the R21 extended
    // far plane -- so distant LOD got sliced onto a view-perpendicular grey plane
    // (worse the more head-on you looked, since the far plane cuts by along-axis
    // depth). The finite extended far plane now clips correctly; far tops carry
    // NEGATIVE bias (pulled toward the camera, away from the far plane), so nothing
    // the bias touches can cross it. ASCII only.
    clipPos.z -= clipPos.w * lodDepthPush;   // demo-lod: force-on-top (0 normally)
    gl_Position = clipPos;
    vColor  = color;
    vSky    = float(flags & 0x1Fu) / 31.0;
    vBlock  = float((flags >> 5) & 0x1Fu) / 31.0;
    vDepth  = length(viewPos.xyz);
    vXZDist = xzDist;
    vWorldY = vertex.y;
    vWaterCol = float((flags >> 12) & 1u);
    vOriginRelXZ = vertex.xz;
}
";

        internal const string FragmentShaderCode = @"
#version 330 core
in vec4 vColor;
in float vSky;
in float vBlock;
in float vDepth;
in float vXZDist;
in float vWorldY;
in float vWaterCol;
in float vIsTop;
in float vShadeFactor;
in float vSlope;   // R36 dynamic hillshade multiplier (live sun N.L; 1.0 = flat)
in float vSlopeMag;
// R36 hillshade debug: 0=off, 1=decoded slope steepness (greyscale; black=flat ->
// is the normal reaching the shader?), 2=final vSlope multiplier (sun shading).
uniform float dbgHillshade;
in vec2 vOriginRelXZ;
uniform float dayBrightness;
uniform vec3 fogColor;
uniform float fogMin;
uniform float fogDensity;
uniform float fogScale;
uniform float nearCutoff;
// R27 far-depth decouple: upper distance cutoff for the NEAR/seam pass. When the
// two-pass split is on, the near pass (engine projection) discards beyond this so
// the far pass (pushed-out near plane, better precision) takes over there. 0 = off
// (single pass renders all distances). Pairs with nearCutoff as the lower bound.
uniform float farCutoff;
// Underwater cull: discard LOD fragments at/below sea level for
// vXZDist < waterCutoff, so the transparent real water in the overlap ring
// reveals the real full-res lakebed/water instead of the coarse LOD (which
// otherwise reads as x-ray tunnels + a lighter water-surface ring). 0 = off.
uniform float seaLevel;
uniform float waterCutoff;
// M2.8 debug toggles. hideSides=1 discards non-top fragments so only the
// LOD tops are visible (helps isolate whether a visual artifact comes
// from side geometry). flatShade=1 divides out the mesher's directional
// shading factor (top=1.0, NS=0.80, EW=0.65, bottom=0.45) so all faces
// render at top-face brightness (helps isolate whether a webby pattern
// is shading or actual height-step geometry).
uniform float hideSides;
uniform float flatShade;
// R32 snow-whitening: blend the LOD toward snowColor above snowLine (ramp over
// snowBand), mostly on top faces, never on water. snowStrength 0 = off. Driven by
// uniforms so the admin can tune/disable it live (no shader reload).
uniform float snowStrength;
uniform float snowLine;
uniform float snowBand;
uniform vec3 snowColor;
// Aerial perspective (atmospheric distance tint). When aerialStrength > 0 the
// flat fog blend above is replaced by a physically-motivated single-scatter
// haze: per-channel Rayleigh extinction (aerialBeta, blue >> red) extinguishes
// the terrain's own light and fills in bluish airlight (aerialAirColor) as a
// graduated function of the TRUE, unclamped slant range -- so distant terrain
// goes blue-grey and softens with distance the way real hills do (no 250 m
// clamp). aerialHeightFalloff makes haze pool low so summits poke through.
uniform float aerialStrength;      // 0 = legacy flat fog; 1 = pure aerial
uniform float aerialDensity;       // optical density per block
uniform vec3 aerialBeta;           // per-channel extinction ratio (R<G<B)
uniform vec3 aerialAirColor;       // inscattered airlight (~horizon sky colour)
uniform float aerialHeightFalloff; // density falloff per block of altitude (0=uniform)
uniform float aerialBaseY;         // altitude of full density
uniform float camY;                // camera world Y, for the true slant path length
// World-edge fade/cull (bounded-world horizon). worldEdgeOn 0 = off. Fragments
// outside an axis-aligned world box (origin-relative) are discarded -- culling the
// hard edge wall where the heightmap ends; within worldEdgeFade blocks of the box
// edge the colour ramps to aerialAirColor so terrain DISSOLVES into the horizon
// haze instead of showing a wall. worldEdgeFade 0 = hard cut, no dissolve.
uniform float worldEdgeOn;
uniform vec2 worldEdgeMin;          // box min XZ, relative to the mesh origin
uniform vec2 worldEdgeMax;          // box max XZ, relative to the mesh origin
uniform float worldEdgeFade;        // dissolve margin in blocks (0 = hard cut)
out vec4 outColor;
void main() {
    // M2.6e: trim the LOD ring exactly at the real-chunk disc edge. The
    // CPU tile cull only skips tiles wholly inside the disc; partial tiles
    // reach the fragment stage and get cut here, so the seam has no gap
    // and no overlap.
    if (vXZDist < nearCutoff) discard;
    // R27: near/seam pass stops at farCutoff; the far pass renders beyond it.
    if (farCutoff > 0.0 && vXZDist > farCutoff) discard;
    // Underwater cull: in the overlap ring the real (transparent) water covers the
    // LOD, so the LOD water tints it (the triangular overlap patches). Drop LOD
    // WATER COLUMNS there (vWaterCol, mesher bit 12) and let the real water/lakebed
    // show through instead. This is by water-column tag, not elevation, so it works
    // for upland lakes/rivers (the old seaLevel test missed water a few blocks
    // above sea level). vWorldY/seaLevel are kept available but no longer gate it.
    if (waterCutoff > 0.0 && vWaterCol > 0.5 && vXZDist < waterCutoff) discard;
    // M2.8 dbg sides: drop non-top fragments when hideSides is on.
    if (hideSides > 0.5 && vIsTop < 0.5) discard;
    // R36 hillshade debug views (bypass all lighting/fog so we see the raw signal).
    if (dbgHillshade > 1.5) { outColor = vec4(vec3(clamp((vSlope - 0.55) / 0.8, 0.0, 1.0)), 1.0); return; }
    if (dbgHillshade > 0.5) { outColor = vec4(vec3(clamp(vSlopeMag * 4.0, 0.0, 1.0)), 1.0); return; }
    // LOD-ring chunks are generated via PeekChunkColumn(Terrain), which
    // skips NeighbourSunLightFlood, so every captured (sky, block) light
    // pair comes through as (0, 0). Treat all-zero data as unflooded,
    // assume sky-exposed rather than pitch black; otherwise the entire
    // LOD ring dims to ambient floor and fog washes it to fogColor. Real
    // captured light (the in-loaded-chunks case) still applies normally.
    float skyEff = (vSky < 0.02 && vBlock < 0.02) ? 1.0 : vSky;
    float lit = max(skyEff * dayBrightness, vBlock);
    lit = max(lit, 0.05);  // ambient floor so night terrain stays readable
    vec3 litRgb = vColor.rgb * lit;
    // M2.8 dbg flat: divide out per-face shading factor so all faces
    // render at top brightness. Exact inverse since the mesher baked the
    // factor into vColor at mesh time.
    float undark = mix(1.0, 1.0 / vShadeFactor, flatShade);
    litRgb *= undark;
    // R36 dynamic hillshade: brighten sun-facing slopes / darken shadowed ones
    // (computed in the vsh against the live sun). 1.0 on flats and at night.
    litRgb *= vSlope;
    // R32 snow-whitening: snow settles above the snowline, mostly on top faces,
    // never on water. Blend toward snowColor*lit so it dims with day/night like the
    // terrain. vWorldY is the fragment's absolute world height.
    if (snowStrength > 0.0) {
        float snowT = snowStrength * smoothstep(snowLine, snowLine + snowBand, vWorldY);
        snowT *= mix(0.3, 1.0, vIsTop);    // sides catch less snow than tops
        snowT *= (1.0 - vWaterCol);        // no snow on water columns
        litRgb = mix(litRgb, snowColor * lit, clamp(snowT, 0.0, 1.0));
    }
    // VS's getFogLevel: distance-fog clamped at 250 blocks (asymptote past
    // that), plus a flat fogMin offset.
    float clampedDepth = min(250.0, vDepth);
    float distanceFog = 1.0 - 1.0 / exp(clampedDepth * fogDensity);
    float fog = clamp((distanceFog + fogMin) * fogScale, 0.0, 1.0);
    vec3 flatRgb = mix(litRgb, fogColor, fog);   // legacy flat-fog path (unchanged)

    // Aerial perspective: single-scatter haze over the TRUE slant range (no
    // 250 m clamp). Per-channel transmittance T = exp(-beta*dist*density);
    // out = litRgb*T + airlight*(1-T). Blue's larger beta means the terrain's
    // own colour fades fastest in blue while bluish airlight fills in -- a
    // green-brown hill at distance turns blue-grey, graduated with range.
    float dy = vWorldY - camY;
    float dist = sqrt(vXZDist * vXZDist + dy * dy);
    float avgY = 0.5 * (vWorldY + camY);
    float densH = exp(-max(0.0, avgY - aerialBaseY) * aerialHeightFalloff);
    vec3 trans = exp(-aerialBeta * (dist * aerialDensity * densH));
    vec3 aerialRgb = litRgb * trans + aerialAirColor * (1.0 - trans);

    vec3 finalRgb = mix(flatRgb, aerialRgb, aerialStrength);
    // World-edge fade/cull. edgeDist = blocks inside the nearest box edge (negative
    // = outside). Outside -> discard the bounded-world edge wall. Within the fade
    // margin -> ramp toward the horizon airlight so the edge dissolves, no hard wall.
    if (worldEdgeOn > 0.5) {
        float edgeDist = min(min(vOriginRelXZ.x - worldEdgeMin.x, worldEdgeMax.x - vOriginRelXZ.x),
                             min(vOriginRelXZ.y - worldEdgeMin.y, worldEdgeMax.y - vOriginRelXZ.y));
        if (edgeDist < 0.0) discard;
        if (worldEdgeFade > 0.0) {
            float t = clamp(edgeDist / worldEdgeFade, 0.0, 1.0);
            finalRgb = mix(aerialAirColor, finalRgb, t);
        }
    }
    outColor = vec4(finalRgb, 1.0);
}
";
    }
}
