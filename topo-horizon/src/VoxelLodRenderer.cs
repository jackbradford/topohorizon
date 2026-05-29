using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace TopoHorizon
{
    /// <summary>
    /// M2.3 near-field proof of the DH-faithful voxel renderer. Client-extracts
    /// loaded chunks within a small radius into <see cref="LodColumnGrid"/>s
    /// (M2.2 extractor), meshes them as cuboids with hidden-face culling (M2.3
    /// mesher), and draws them with the proven M1 render protocol (origin-
    /// relative verts, frustum cull incl. the degenerate-far-plane skip).
    ///
    /// This deliberately renders ON TOP of the real chunks (small negative
    /// depth bias) and ignores the near cutoff, so the blocky voxel result —
    /// overhangs, cliffs, cave mouths — is directly visible for validation. It
    /// is NOT the final pipeline: M2.5 streams distant column grids from the
    /// server and renders them past the real-chunk edge. Self-contained
    /// (duplicates the matrix/frustum helpers from ChunkLodRenderer) so the
    /// stable M1 renderer is untouched; unify when M1 is retired.
    ///
    /// Enabled via config DataSource="voxel". Radius is hard-bounded for GPU
    /// safety (face culling + small radius + per-frame mesh budget).
    /// </summary>
    public class VoxelLodRenderer : IRenderer
    {
        private const int CS = LodColumnExtractor.CS;       // 32
        private const int MaxChunkMeshesPerFrame = 2;

        private readonly ICoreClientAPI capi;
        private readonly int radiusChunks;

        private double originX, originZ;
        private bool originSet;

        private IShaderProgram shaderProg;
        private readonly Matrixf mvMat = new Matrixf();
        private readonly float[] clipMat = new float[16];
        private readonly float[] frustumPlanes = new float[24];

        // Detail selection by chunk-distance (Chebyshev): the inner
        // DetailZeroRings render at detail 0 (full), then every RingsPerLevel
        // chunks the level coarsens by one, capped at MaxDetail. This is what
        // keeps geometry bounded as the radius grows.
        private const int DetailZeroRings = 2;
        private const int RingsPerLevel = 4;
        private const int MaxDetail = 4;

        private sealed class ChunkMesh
        {
            public MeshRef Ref;
            public int MinY, MaxY;
            public int Detail;
        }
        private readonly Dictionary<(int X, int Z), ChunkMesh> chunks = new();

        public double RenderOrder => 0.35;
        public int RenderRange => 9999;

        public VoxelLodRenderer(ICoreClientAPI capi, int radiusChunks)
        {
            this.capi = capi;
            this.radiusChunks = Math.Max(1, radiusChunks);
            capi.Event.ReloadShader += LoadShader;
            LoadShader();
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

            // Evict chunk meshes outside the radius (Chebyshev).
            _evict.Clear();
            foreach (var kv in chunks)
                if (Math.Max(Math.Abs(kv.Key.X - pcx), Math.Abs(kv.Key.Z - pcz)) > radiusChunks)
                    _evict.Add(kv.Key);
            foreach (var k in _evict)
            {
                if (chunks[k].Ref != null) capi.Render.DeleteMesh(chunks[k].Ref);
                chunks.Remove(k);
            }

            // (Re)mesh up to a budget of chunks in radius that are missing or
            // whose distance-based detail level has changed.
            int built = 0;
            for (int dz = -radiusChunks; dz <= radiusChunks && built < MaxChunkMeshesPerFrame; dz++)
            {
                for (int dx = -radiusChunks; dx <= radiusChunks && built < MaxChunkMeshesPerFrame; dx++)
                {
                    int d = Math.Max(Math.Abs(dx), Math.Abs(dz));
                    int detail = DetailForDistance(d);
                    var key = (pcx + dx, pcz + dz);
                    if (chunks.TryGetValue(key, out var existing) && existing.Detail == detail) continue;
                    if (TryBuildChunk(key.Item1, key.Item2, detail)) built++;
                }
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

            shaderProg.Use();
            capi.Render.GLEnableDepthTest();
            capi.Render.GLDepthMask(true);
            capi.Render.GlToggleBlend(false);
            shaderProg.UniformMatrix("projectionMatrix", proj);
            shaderProg.UniformMatrix("modelViewMatrix", mvMat.Values);
            foreach (var kv in chunks)
            {
                var cm = kv.Value;
                if (cm.Ref == null) continue;
                float minx = (float)(kv.Key.X * CS - originX);
                float maxx = minx + CS;
                float minz = (float)(kv.Key.Z * CS - originZ);
                float maxz = minz + CS;
                if (!AabbInFrustum(minx, cm.MinY - 1f, minz, maxx, cm.MaxY + 1f, maxz)) continue;
                capi.Render.RenderMesh(cm.Ref);
            }
            shaderProg.Stop();
        }

        private readonly List<(int X, int Z)> _evict = new();

        private static int DetailForDistance(int d)
        {
            if (d <= DetailZeroRings) return 0;
            int lvl = 1 + (d - DetailZeroRings - 1) / RingsPerLevel;
            return Math.Min(lvl, MaxDetail);
        }

        private bool TryBuildChunk(int cx, int cz, int detail)
        {
            var column = GetClientColumn(cx, cz);
            if (column == null) return false;

            var grid = LodColumnExtractor.Extract(column, cx, cz);
            if (detail > 0) grid = LodColumnDownsampler.DownsampleTo(grid, detail);

            int minY = int.MaxValue, maxY = int.MinValue;
            foreach (var s in grid.Segments)
            {
                if (s.BottomY < minY) minY = s.BottomY;
                if (s.TopY > maxY) maxY = s.TopY;
            }
            if (minY > maxY) { minY = 0; maxY = 0; }

            var mesh = LodColumnMesher.BuildMesh(grid, originX, originZ, ColorOf);

            // Replace any existing mesh (e.g. rebuilding at a new detail level).
            if (chunks.TryGetValue((cx, cz), out var old) && old.Ref != null)
                capi.Render.DeleteMesh(old.Ref);

            var cm = new ChunkMesh { MinY = minY, MaxY = maxY, Detail = detail };
            if (mesh != null) cm.Ref = capi.Render.UploadMesh(mesh);
            chunks[(cx, cz)] = cm;  // store even if empty so we don't retry every frame
            return true;
        }

        private IWorldChunk[] GetClientColumn(int cx, int cz)
        {
            var ba = capi.World.BlockAccessor;
            int subCount = ba.MapSizeY / CS;
            var col = new IWorldChunk[subCount];
            bool any = false;
            for (int cy = 0; cy < subCount; cy++)
            {
                col[cy] = ba.GetChunk(cx, cy, cz);
                if (col[cy] != null) any = true;
            }
            return any ? col : null;
        }

        // blockId -> packed 0xRRGGBB via the M1 material palette.
        private int ColorOf(int blockId)
        {
            var block = capi.World.GetBlock(blockId);
            EnumBlockMaterial mat = block?.BlockMaterial ?? EnumBlockMaterial.Air;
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

        public void Dispose()
        {
            foreach (var kv in chunks)
                if (kv.Value.Ref != null) capi.Render.DeleteMesh(kv.Value.Ref);
            chunks.Clear();
            shaderProg?.Dispose();
            shaderProg = null;
        }

        // Negative depth bias makes the proof boxes win the depth tie against
        // the coplanar real chunks, so the voxel result overlays (and is
        // clearly visible). No near cutoff — we want to see the near boxes.
        private const string VertexShaderCode = @"
#version 330 core
layout(location = 0) in vec3 vertex;
layout(location = 1) in vec4 color;
uniform mat4 projectionMatrix;
uniform mat4 modelViewMatrix;
out vec4 vColor;
void main() {
    vec4 viewPos = modelViewMatrix * vec4(vertex, 1.0);
    vec4 clipPos = projectionMatrix * viewPos;
    clipPos.z -= clipPos.w * 0.0001;
    gl_Position = clipPos;
    vColor = color;
}
";

        private const string FragmentShaderCode = @"
#version 330 core
in vec4 vColor;
out vec4 outColor;
void main() { outColor = vec4(vColor.rgb, 1.0); }
";
    }
}
