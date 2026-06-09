using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace TopoHorizon
{
    /// <summary>
    /// M3/P4c — clipmap node renderer. Each frame it computes the desired node
    /// set with <see cref="LodClipmapPlan"/> (seam-anchored rings around the
    /// camera), fetches those nodes from a <see cref="LodNodePyramid"/>, meshes
    /// them as cuboid columns (<see cref="LodColumnMesher"/>), and draws them with
    /// the world-space protocol from <see cref="VoxelLodRenderer"/>.
    ///
    /// **Tile-batching (R2).** Nodes are grouped into world-aligned BatchBits²-node
    /// tiles per level and combined into ONE mesh per tile → draw calls drop from
    /// per-node (~2000) to per-tile (~tens).
    ///
    /// **Per-node mesh cache (R3).** Each node's CPU mesh is built once and cached
    /// (keyed by node + its 4 neighbors' resident state, since neighbor culling
    /// depends on them). A tile (re)build re-stitches cached node meshes instead of
    /// re-running BuildMesh, so movement — which churns tile membership as the plan
    /// shifts — only meshes genuinely-new leading-edge terrain; everything else is
    /// a cheap AddMeshData stitch + one upload. The mesh budget now caps cache-MISS
    /// meshings/frame; a separate cap bounds tile uploads/frame.
    ///
    /// **Disc-matched seam (R2).** Real chunks fade as a Euclidean disc but the
    /// clipmap hole is a Chebyshev square; the seam is /√2 so the square fits the
    /// disc and the near-cutoff is a Euclidean disc at the real-opaque edge — LOD
    /// hides under opaque real and fills everything beyond, corners included.
    /// </summary>
    public class ClipmapLodRenderer : IRenderer
    {
        private const int BatchBits = 3;                // 8×8 nodes per tile mesh
        private const int MaxTileBuildsPerFrame = 12;   // tile (re)stitch + upload cap/frame
        private const int NodeCacheCap = 12000;         // cached node CPU meshes
        private static readonly float DiagChunk = 32f * 1.41421356f;   // 32·√2

        private readonly ICoreClientAPI capi;
        private readonly HorizonConfig config;
        private readonly LodNodePyramid pyramid;
        private readonly int maxLevel;
        private readonly int ringWidthNodes;

        private double originX, originZ;
        private bool originSet;
        private long frameCounter;

        private IShaderProgram shaderProg;
        private readonly Matrixf mvMat = new Matrixf();
        private readonly float[] clipMat = new float[16];
        private readonly float[] frustumPlanes = new float[24];

        // One combined mesh per (tileX, tileZ, level) world-aligned tile.
        private sealed class Tile
        {
            public MeshRef Ref;
            public int MinY, MaxY, Level;
            public float MinX, MaxX, MinZ, MaxZ;
            public readonly HashSet<(int X, int Z)> BuiltFrom = new();
        }
        private readonly Dictionary<(int TX, int TZ, int L), Tile> tiles = new();

        // Per-node CPU mesh cache. Keyed by node; invalidated when a neighbor's
        // resident state changes (neighbor culling depends on it).
        private sealed class NodeMesh
        {
            public MeshData Mesh;          // null = all-air node
            public int MinY, MaxY;
            public bool W, E, N, S;        // neighbor-resident state at build time
            public long LastUsed;
        }
        private readonly Dictionary<(int X, int Z, int L), NodeMesh> nodeCache = new();

        private readonly List<ClipmapNode> plan = new();
        private readonly Dictionary<(int TX, int TZ, int L), List<(int X, int Z)>> desired = new();
        private readonly List<(int X, int Z)> _resident = new();
        private readonly List<(int TX, int TZ, int L)> _evict = new();
        private int[] rings;
        private int ringsSeam = -1;

        private int lastFrameDrawn, lastFrameCulled, lastFramePending, lastTiles;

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
            capi.Event.ReloadShader += LoadShader;
            LoadShader();
        }

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            EntityPlayer entity = capi.World?.Player?.Entity;
            if (entity == null || shaderProg == null || pyramid == null) return;
            frameCounter++;

            int pcx = (int)Math.Floor(entity.CameraPos.X / 32.0);
            int pcz = (int)Math.Floor(entity.CameraPos.Z / 32.0);
            if (!originSet) { originX = pcx * 32.0; originZ = pcz * 32.0; originSet = true; }

            int viewDist = ResolveViewDist();
            int seamBlocks = Math.Max(32, viewDist - Math.Max(0, config.LodFogOverlapBlocks));
            int seam = Math.Max(1, (int)(seamBlocks / DiagChunk));   // /√2 — fit the cheb square inside the real disc

            if (rings == null || seam != ringsSeam)
            {
                rings = LodClipmapPlan.SeamAnchoredRings(seam, ringWidthNodes, maxLevel);
                ringsSeam = seam;
            }

            plan.Clear();
            LodClipmapPlan.Compute(pcx, pcz, seam, rings, plan);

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

            // Evict tiles no longer wanted; prune emptied desired keys.
            _evict.Clear();
            foreach (var kv in tiles)
                if (!desired.TryGetValue(kv.Key, out var l) || l.Count == 0) _evict.Add(kv.Key);
            foreach (var k in _evict)
            {
                if (tiles[k].Ref != null) capi.Render.DeleteMesh(tiles[k].Ref);
                tiles.Remove(k);
            }
            _evict.Clear();
            foreach (var kv in desired) if (kv.Value.Count == 0) _evict.Add(kv.Key);
            foreach (var k in _evict) desired.Remove(k);

            // Build / rebuild tiles. Budget caps cache-MISS meshings (config) and
            // tile uploads (const) per frame; cached re-stitches are cheap.
            int meshBudget = Math.Max(1, config.LodClipmapMeshBudgetPerFrame);
            int builtMeshes = 0, builtTiles = 0, pending = 0;
            foreach (var kv in desired)
            {
                var key = kv.Key;
                var members = kv.Value;

                TileAabbXZ(key, out float minx, out float minz, out float maxx, out float maxz);
                if (TileInsideNearDisc(minx, minz, maxx, maxz, camX, camZ, nearCutoffSq)) continue;

                _resident.Clear();
                foreach (var m in members)
                {
                    if (pyramid.TryGetIfResident(m.X, m.Z, key.L, out var g) && g != null) _resident.Add(m);
                    else { if (pyramid.Has(m.X, m.Z, key.L)) pyramid.ScheduleLoad(m.X, m.Z, key.L); pending++; }
                }
                if (_resident.Count == 0) continue;

                bool have = tiles.TryGetValue(key, out var tile);
                bool changed = !have || tile.Ref == null || !SameSet(tile.BuiltFrom, _resident);
                if (!changed) continue;
                if (builtTiles >= MaxTileBuildsPerFrame || builtMeshes >= meshBudget) { pending += _resident.Count; continue; }
                if (!have) { tile = new Tile { Level = key.L }; tiles[key] = tile; }
                builtMeshes += BuildTile(tile, key, _resident);
                builtTiles++;
            }

            EvictNodeCache();

            // --- render (mirrors VoxelLodRenderer's protocol) ---
            mvMat.Identity()
                 .Set(capi.Render.CameraMatrixOrigin)
                 .Translate((float)(originX - entity.CameraPos.X),
                            (float)(0 - entity.CameraPos.Y),
                            (float)(originZ - entity.CameraPos.Z));
            float[] proj = capi.Render.CurrentProjectionMatrix;
            MultiplyMat4(clipMat, proj, mvMat.Values);
            ExtractFrustumPlanes(clipMat);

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
            shaderProg.Uniform("nearCutoff", nearCutoff);
            shaderProg.Uniform("cameraOffsetXZ",
                new Vec2f((float)(originX - entity.CameraPos.X), (float)(originZ - entity.CameraPos.Z)));
            shaderProg.Uniform("biasThreshold", viewDist * 0.85f);
            shaderProg.Uniform("biasFadeWidth", viewDist * 0.04f);
            shaderProg.Uniform("topOnlyBias", 1.0f);
            shaderProg.Uniform("hideSides", 0.0f);
            shaderProg.Uniform("flatShade", 0.0f);
            shaderProg.Uniform("realOverLod", 0.0f);

            int drawn = 0, culled = 0;
            foreach (var kv in tiles)
            {
                var t = kv.Value;
                if (t.Ref == null) continue;
                if (TileInsideNearDisc(t.MinX, t.MinZ, t.MaxX, t.MaxZ, camX, camZ, nearCutoffSq)) { culled++; continue; }
                if (!AabbInFrustum(t.MinX, t.MinY - 1f, t.MinZ, t.MaxX, t.MaxY + 1f, t.MaxZ)) { culled++; continue; }
                capi.Render.RenderMesh(t.Ref);
                drawn++;
            }
            shaderProg.Stop();
            lastFrameDrawn = drawn; lastFrameCulled = culled; lastFramePending = pending; lastTiles = tiles.Count;
        }

        // Stitch a tile from cached node meshes (building cache misses). Returns
        // the number of nodes that had to be meshed this call (cache misses).
        private int BuildTile(Tile tile, (int TX, int TZ, int L) key, List<(int X, int Z)> resident)
        {
            if (tile.Ref != null) { capi.Render.DeleteMesh(tile.Ref); tile.Ref = null; }
            int L = key.L;

            int seaLevel = capi.World?.SeaLevel ?? 110;
            TileAabbXZ(key, out tile.MinX, out tile.MinZ, out tile.MaxX, out tile.MaxZ);
            var centerPos = new BlockPos(
                (int)((tile.MinX + tile.MaxX) * 0.5 + originX), seaLevel,
                (int)((tile.MinZ + tile.MaxZ) * 0.5 + originZ));
            var colorCache = new Dictionary<int, int>(16);
            int ColorOfLocal(int blockId)
            {
                if (colorCache.TryGetValue(blockId, out int c)) return c;
                c = ColorFor(blockId, centerPos); colorCache[blockId] = c; return c;
            }

            var combined = new MeshData(8192, 12288, false, false, true, true);
            int minY = int.MaxValue, maxY = int.MinValue, misses = 0;
            foreach (var m in resident)
            {
                var nm = GetOrBuildNodeMesh(m.X, m.Z, L, ColorOfLocal, out bool built);
                if (built) misses++;
                if (nm == null) continue;
                if (nm.Mesh != null && nm.Mesh.VerticesCount > 0) combined.AddMeshData(nm.Mesh);
                if (nm.MinY < minY) minY = nm.MinY;
                if (nm.MaxY > maxY) maxY = nm.MaxY;
            }
            if (minY > maxY) { minY = 0; maxY = 0; }
            tile.MinY = minY; tile.MaxY = maxY; tile.Level = L;

            tile.BuiltFrom.Clear();
            foreach (var m in resident) tile.BuiltFrom.Add(m);
            tile.Ref = combined.VerticesCount > 0 ? capi.Render.UploadMesh(combined) : null;
            return misses;
        }

        // Cached per-node CPU mesh; rebuilt only if a neighbor's resident state
        // changed since last build (neighbor culling depends on the 4 neighbors).
        private NodeMesh GetOrBuildNodeMesh(int x, int z, int L, System.Func<int, int> colorOf, out bool built)
        {
            built = false;
            bool w = pyramid.TryGetIfResident(x - 1, z, L, out var gW);
            bool e = pyramid.TryGetIfResident(x + 1, z, L, out var gE);
            bool n = pyramid.TryGetIfResident(x, z - 1, L, out var gN);
            bool s = pyramid.TryGetIfResident(x, z + 1, L, out var gS);

            if (nodeCache.TryGetValue((x, z, L), out var nm) && nm.W == w && nm.E == e && nm.N == n && nm.S == s)
            {
                nm.LastUsed = frameCounter;
                return nm;
            }
            if (!pyramid.TryGetIfResident(x, z, L, out var grid) || grid == null) return null;

            var nb = new LodNeighbors { West = gW, East = gE, North = gN, South = gS };
            var mesh = LodColumnMesher.BuildMesh(grid, originX, originZ, colorOf, nb);
            int minY = int.MaxValue, maxY = int.MinValue;
            foreach (var seg in grid.Segments) { if (seg.BottomY < minY) minY = seg.BottomY; if (seg.TopY > maxY) maxY = seg.TopY; }
            if (minY > maxY) { minY = 0; maxY = 0; }

            nm = new NodeMesh
            {
                Mesh = (mesh != null && mesh.VerticesCount > 0) ? mesh : null,
                MinY = minY, MaxY = maxY, W = w, E = e, N = n, S = s, LastUsed = frameCounter,
            };
            nodeCache[(x, z, L)] = nm;
            built = true;
            return nm;
        }

        private void EvictNodeCache()
        {
            if (nodeCache.Count <= NodeCacheCap) return;
            // Drop entries not used this frame, oldest first, until back under cap.
            var stale = new List<KeyValuePair<(int, int, int), NodeMesh>>(nodeCache.Count);
            foreach (var kv in nodeCache) if (kv.Value.LastUsed != frameCounter) stale.Add(kv);
            stale.Sort((a, b) => a.Value.LastUsed.CompareTo(b.Value.LastUsed));
            int remove = nodeCache.Count - NodeCacheCap;
            for (int i = 0; i < stale.Count && remove > 0; i++, remove--) nodeCache.Remove(stale[i].Key);
        }

        // Origin-relative XZ AABB of a whole tile cell (BatchBits² nodes at level L).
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
            => $"[clipmap] tiles={lastTiles} drawn={lastFrameDrawn} culled={lastFrameCulled} "
             + $"pending={lastFramePending} nodeCache={nodeCache.Count} rings(seam={ringsSeam})="
             + $"[{(rings == null ? "" : string.Join(",", rings))}]";

        public void Dispose()
        {
            capi.Event.ReloadShader -= LoadShader;
            foreach (var kv in tiles) if (kv.Value.Ref != null) capi.Render.DeleteMesh(kv.Value.Ref);
            tiles.Clear();
            nodeCache.Clear();
            pyramid?.Shutdown();
            shaderProg?.Dispose();
            shaderProg = null;
        }

        // --- reused GL helpers (same as VoxelLodRenderer) --------------------

        private int ResolveViewDist()
        {
            int approved = capi.World.Player.WorldData?.LastApprovedViewDistance ?? 0;
            int desired = capi.World.Player.WorldData?.DesiredViewDistance ?? 0;
            int vd = Math.Max(approved, desired);
            return vd > 0 ? vd : 256;
        }

        // Euclidean disc at the real-opaque edge (viewDist - fog overlap): LOD is
        // culled where opaque real chunks render (avoids z-fight) and shown beyond
        // — matching the real disc in all directions, corners included.
        private float EffectiveNearCutoff(int viewDist)
            => Math.Max(32f, viewDist - Math.Max(0f, config.LodFogOverlapBlocks));

        private static bool TileInsideNearDisc(float minx, float minz, float maxx, float maxz,
                                               float camX, float camZ, float ncSq)
        {
            float dx = Math.Max(Math.Abs(camX - minx), Math.Abs(maxx - camX));
            float dz = Math.Max(Math.Abs(camZ - minz), Math.Abs(maxz - camZ));
            return dx * dx + dz * dz < ncSq;
        }

        private int ColorFor(int blockId, BlockPos pos)
        {
            var block = capi.World?.GetBlock(blockId);
            if (block != null)
            {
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
            return ok;
        }
    }
}
