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
    /// each as cuboid columns (<see cref="LodColumnMesher"/>), and draws them
    /// with the proven world-space protocol borrowed from
    /// <see cref="VoxelLodRenderer"/> (origin-relative verts, frustum cull incl.
    /// the degenerate-far-plane skip, day/fog uniforms, the cuboid shader).
    ///
    /// **Node source (P4c v1): local disk.** The pyramid is read straight off
    /// the server's on-disk save dir (<c>HorizonConfig.LodClipmapNodesPath</c>)
    /// via read-only <see cref="LodColumnStore"/>/<see cref="LodNodeStore"/> —
    /// no server streaming needed on the single-box dev setup (the node files
    /// are world-readable). P4b will add a streamed node source for multiplayer.
    ///
    /// **Known v1 limitations (refinements tracked in the M3 plan):**
    /// - One MeshRef per node (no tile-batching yet) → many draw calls at large
    ///   radius; frustum cull trims to the visible cone. Tile-batch later.
    /// - No skirts → cracks possible at level boundaries. Add skirts later.
    /// - Depth uses the inherited z-clamp (far LOD flattens) → P5 custom
    ///   far-projection fixes distant LOD-vs-LOD occlusion.
    /// </summary>
    public class ClipmapLodRenderer : IRenderer
    {
        private const int MaxNodeMeshesPerFrame = 8;   // build budget (tiny VBOs)

        private readonly ICoreClientAPI capi;
        private readonly HorizonConfig config;
        private readonly LodNodePyramid pyramid;
        private readonly int maxLevel;
        private readonly int ringWidthNodes;

        private double originX, originZ;
        private bool originSet;

        private IShaderProgram shaderProg;
        private readonly Matrixf mvMat = new Matrixf();
        private readonly float[] clipMat = new float[16];
        private readonly float[] frustumPlanes = new float[24];

        private sealed class NodeMesh
        {
            public MeshRef Ref;
            public int MinY, MaxY;
            public int Level;
        }
        private readonly Dictionary<(int X, int Z, int L), NodeMesh> meshes = new();
        private readonly List<ClipmapNode> plan = new();
        private readonly HashSet<(int X, int Z, int L)> planSet = new();
        private readonly List<(int X, int Z, int L)> _evict = new();
        private int[] rings;        // recomputed when the seam changes
        private int ringsSeam = -1;

        private int lastFrameDrawn, lastFrameCulled, lastFramePending;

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

            int pcx = (int)Math.Floor(entity.CameraPos.X / 32.0);
            int pcz = (int)Math.Floor(entity.CameraPos.Z / 32.0);
            if (!originSet) { originX = pcx * 32.0; originZ = pcz * 32.0; originSet = true; }

            int viewDist = ResolveViewDist();
            // R1: anchor the seam INSIDE the real-chunk edge by the fog-overlap, so
            // detail-0 underlaps the real chunks instead of butting against their
            // exposed edge wall — removes the hard cliff at the handoff (the LOD is
            // already present, behind/under the last real chunks, fog-blending in).
            int seamBlocks = Math.Max(32, viewDist - Math.Max(0, config.LodFogOverlapBlocks));
            int seam = Math.Max(1, seamBlocks / 32);

            // Recompute the ring radii only when the seam changes.
            if (rings == null || seam != ringsSeam)
            {
                rings = LodClipmapPlan.SeamAnchoredRings(seam, ringWidthNodes, maxLevel);
                ringsSeam = seam;
            }

            // Desired node set for this camera.
            plan.Clear(); planSet.Clear();
            LodClipmapPlan.Compute(pcx, pcz, seam, rings, plan);
            foreach (var n in plan) planSet.Add((n.NodeX, n.NodeZ, n.Level));

            // Evict meshes no longer in the plan.
            _evict.Clear();
            foreach (var kv in meshes) if (!planSet.Contains(kv.Key)) _evict.Add(kv.Key);
            foreach (var k in _evict)
            {
                if (meshes[k].Ref != null) capi.Render.DeleteMesh(meshes[k].Ref);
                meshes.Remove(k);
            }

            // Build up to budget missing nodes (nearest-first); request the rest.
            int built = 0, pending = 0;
            // plan is emitted finest-level-first inner→outer, which is already
            // roughly nearest-first, so a single forward pass under budget is fine.
            foreach (var n in plan)
            {
                var key = (n.NodeX, n.NodeZ, n.Level);
                if (meshes.ContainsKey(key)) continue;
                if (built < MaxNodeMeshesPerFrame
                    && pyramid.TryGetIfResident(n.NodeX, n.NodeZ, n.Level, out var grid) && grid != null)
                {
                    BuildNodeMesh(key, grid);
                    built++;
                }
                else
                {
                    if (pyramid.Has(n.NodeX, n.NodeZ, n.Level)) pyramid.ScheduleLoad(n.NodeX, n.NodeZ, n.Level);
                    pending++;
                }
            }

            // --- render (mirrors VoxelLodRenderer's protocol) ---
            mvMat.Identity()
                 .Set(capi.Render.CameraMatrixOrigin)
                 .Translate((float)(originX - entity.CameraPos.X),
                            (float)(0 - entity.CameraPos.Y),
                            (float)(originZ - entity.CameraPos.Z));
            float[] proj = capi.Render.CurrentProjectionMatrix;
            MultiplyMat4(clipMat, proj, mvMat.Values);
            ExtractFrustumPlanes(clipMat);

            float nearCutoff = EffectiveNearCutoff(viewDist);
            float nearCutoffSq = nearCutoff * nearCutoff;
            float camX = (float)(entity.CameraPos.X - originX);
            float camZ = (float)(entity.CameraPos.Z - originZ);
            float camOffX = (float)(originX - entity.CameraPos.X);
            float camOffZ = (float)(originZ - entity.CameraPos.Z);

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
            shaderProg.Uniform("cameraOffsetXZ", new Vec2f(camOffX, camOffZ));
            shaderProg.Uniform("biasThreshold", viewDist * 0.85f);
            shaderProg.Uniform("biasFadeWidth", viewDist * 0.04f);
            shaderProg.Uniform("topOnlyBias", 1.0f);
            shaderProg.Uniform("hideSides", 0.0f);
            shaderProg.Uniform("flatShade", 0.0f);
            shaderProg.Uniform("realOverLod", 0.0f);

            int drawn = 0, culled = 0;
            foreach (var kv in meshes)
            {
                var nm = kv.Value;
                if (nm.Ref == null) continue;
                int span = LodNodePyramid.NodeSpanBlocks(kv.Key.L);
                float minx = (float)(LodNodePyramid.NodeOriginBlock(kv.Key.X, kv.Key.L) - originX);
                float maxx = minx + span;
                float minz = (float)(LodNodePyramid.NodeOriginBlock(kv.Key.Z, kv.Key.L) - originZ);
                float maxz = minz + span;
                if (TileInsideNearDisc(minx, minz, maxx, maxz, camX, camZ, nearCutoffSq)) { culled++; continue; }
                if (!AabbInFrustum(minx, nm.MinY - 1f, minz, maxx, nm.MaxY + 1f, maxz)) { culled++; continue; }
                capi.Render.RenderMesh(nm.Ref);
                drawn++;
            }
            shaderProg.Stop();
            lastFrameDrawn = drawn; lastFrameCulled = culled; lastFramePending = pending;
        }

        private void BuildNodeMesh((int X, int Z, int L) key, LodColumnGrid grid)
        {
            int minY = int.MaxValue, maxY = int.MinValue;
            foreach (var s in grid.Segments) { if (s.BottomY < minY) minY = s.BottomY; if (s.TopY > maxY) maxY = s.TopY; }
            if (minY > maxY) { minY = 0; maxY = 0; }

            var localColor = new Dictionary<int, int>(8);
            int seaLevel = capi.World?.SeaLevel ?? 110;
            int span = LodNodePyramid.NodeSpanBlocks(key.L);
            var centerPos = new BlockPos(
                LodNodePyramid.NodeOriginBlock(key.X, key.L) + span / 2, seaLevel,
                LodNodePyramid.NodeOriginBlock(key.Z, key.L) + span / 2);
            int ColorOfLocal(int blockId)
            {
                if (localColor.TryGetValue(blockId, out int c)) return c;
                c = ColorFor(blockId, centerPos); localColor[blockId] = c; return c;
            }

            // R1: cross-node neighbor culling. Pass the 4 same-level neighbor grids
            // so a boundary wall is culled wherever the neighbor column covers it —
            // this is what kills the per-node-boundary z-fighting ("static/stripy")
            // and the grid of false vertical faces ("distant cliffs"). Not-yet-
            // resident / out-of-plan neighbors stay null → the mesher conservatively
            // emits the wall; LodColumnMesher.SolidInRect is coverage-checked, so
            // there are no false see-through gaps regardless of build order, and the
            // columns are full-depth (floor near bedrock) so they self-skirt — no
            // separate skirt geometry is needed (it would sit buried underground).
            LodNeighbors nb = default;
            pyramid.TryGetIfResident(key.X - 1, key.Z, key.L, out nb.West);
            pyramid.TryGetIfResident(key.X + 1, key.Z, key.L, out nb.East);
            pyramid.TryGetIfResident(key.X, key.Z - 1, key.L, out nb.North);
            pyramid.TryGetIfResident(key.X, key.Z + 1, key.L, out nb.South);
            var mesh = LodColumnMesher.BuildMesh(grid, originX, originZ, ColorOfLocal, nb);

            if (meshes.TryGetValue(key, out var old) && old.Ref != null) capi.Render.DeleteMesh(old.Ref);
            var nm = new NodeMesh { MinY = minY, MaxY = maxY, Level = key.L };
            if (mesh != null) nm.Ref = capi.Render.UploadMesh(mesh);
            meshes[key] = nm;   // store even if empty so we don't retry every frame
        }

        public string DumpStats()
            => $"[clipmap] meshed={meshes.Count} drawn={lastFrameDrawn} culled={lastFrameCulled} "
             + $"pending={lastFramePending} rings(seam={ringsSeam})=[{(rings == null ? "" : string.Join(",", rings))}]";

        public void Dispose()
        {
            capi.Event.ReloadShader -= LoadShader;
            foreach (var kv in meshes) if (kv.Value.Ref != null) capi.Render.DeleteMesh(kv.Value.Ref);
            meshes.Clear();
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

        private float EffectiveNearCutoff(int viewDist)
        {
            float nc = Math.Max(0f, config.LodNearCutoffBlocks);
            float seamBlocks = viewDist - Math.Max(0f, config.LodFogOverlapBlocks);
            if (seamBlocks > 0f && seamBlocks < nc) nc = seamBlocks;
            return nc;
        }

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
