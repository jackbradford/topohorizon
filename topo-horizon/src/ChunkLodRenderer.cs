using System;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace TopoHorizon
{
    /// <summary>
    /// Phase 2 renderer: builds a single triangle mesh from the per-chunk
    /// LOD summaries received over the network into HorizonClientStoreMod.
    /// Rebuilt whenever a new batch arrives. Per-chunk 4x4 grid; no
    /// inter-chunk stitching in v1 (visible 7-block gaps at chunk borders
    /// — fix in a Phase 2 polish pass).
    ///
    /// Render protocol mirrors HorizonRenderer (camera-relative MV, depth
    /// bias to lose to real chunks, far-plane clamp, near fade-in).
    /// </summary>
    public class ChunkLodRenderer : IRenderer
    {
        private const int N = LodSummary.SamplesPerAxis;
        private const int InChunkBase = 4;
        private const int InChunkStep = 8;

        private readonly ICoreClientAPI capi;
        private readonly HorizonClientStoreMod store;

        // Mesh origin: vertices are stored as (worldX - originX, Y, worldZ -
        // originZ) so the values stay near 0 instead of 500_000+. This is
        // load-bearing — fp32 on the GPU loses several blocks of precision
        // when subtracting two large camera-relative coords, which breaks
        // length(viewPos.xz) and therefore the near-camera discard. Phase 0
        // uses the same trick (heightmap origin). Origin is set on first
        // arrival of summaries and stays put — Portland fits in ±15 km of
        // its centre, well within fp32's usable range.
        private double originX;
        private double originZ;
        private bool originSet;

        private MeshRef meshRef;
        private IShaderProgram shaderProg;
        private readonly Matrixf mvMat = new Matrixf();
        private bool dirty = true;

        // Throttle whole-mesh rebuilds: during LOD-ring fill the server can
        // push batches several times per second, and the current renderer
        // does a full DeleteMesh + UploadMesh on every batch. Sustained
        // delete/upload churn correlated with amdgpu TCP page faults
        // (driver use-after-free between in-flight draw and buffer free)
        // and eventually a full SMU/MES lockup that took the system down on
        // 2026-05-27 — see doc/planning.full-lod-horizon.md. Coalesce to at
        // most one rebuild per RebuildThrottleSeconds. The first batch
        // rebuilds immediately (timeSinceRebuild starts at +inf).
        // Per-tile MeshRef refactor is the proper fix; this is a fast
        // mitigation. Hard-coded for now; promote to HorizonConfig in
        // Phase 6 if the value needs tuning.
        private const float RebuildThrottleSeconds = 1.0f;
        private float timeSinceRebuild = float.PositiveInfinity;

        public double RenderOrder => 0.35;
        public int RenderRange => 9999;

        public ChunkLodRenderer(ICoreClientAPI capi, HorizonClientStoreMod store)
        {
            this.capi = capi;
            this.store = store;

            capi.Event.ReloadShader += LoadShader;
            LoadShader();

            store.SummaryUpdated += _ => dirty = true;
        }

        private bool LoadShader()
        {
            shaderProg?.Dispose();
            shaderProg = capi.Shader.NewShaderProgram();
            shaderProg.VertexShader = capi.Shader.NewShader(EnumShaderType.VertexShader);
            shaderProg.FragmentShader = capi.Shader.NewShader(EnumShaderType.FragmentShader);
            shaderProg.VertexShader.Code = VertexShaderCode;
            shaderProg.FragmentShader.Code = FragmentShaderCode;
            capi.Shader.RegisterMemoryShaderProgram("chunklod", shaderProg);
            bool ok = shaderProg.Compile();
            capi.Logger.Notification("[TopoHorizon] ChunkLOD shader compile {0}", ok ? "OK" : "FAILED");
            return ok;
        }

        private void RebuildMesh()
        {
            int chunkCount = store.Count;
            if (chunkCount == 0)
            {
                if (meshRef != null) { capi.Render.DeleteMesh(meshRef); meshRef = null; }
                return;
            }

            // Pick a mesh origin once: the first chunk's world position rounded
            // to a chunk boundary. Stable across rebuilds so existing vertex
            // values remain valid; sized to keep relative coords in the ±20 km
            // range where fp32 is well-behaved.
            if (!originSet)
            {
                foreach (var kvp in store.Map)
                {
                    originX = kvp.Key.X * 32;
                    originZ = kvp.Key.Z * 32;
                    break;
                }
                originSet = true;
                capi.Logger.Notification(
                    "[TopoHorizon] ChunkLodRenderer v2 (precision-fix) mesh origin set to ({0:F0}, {1:F0})",
                    originX, originZ);
            }

            // Sample positions globally form a uniform 8-block grid offset by
            // 4 (positions ..4, 12, 20, 28, 36, 44, ...). We can index a
            // sample by (globalSampleX, globalSampleZ) = (chunkX*N + sampleX,
            // chunkZ*N + sampleZ) and triangulate the global grid as one
            // continuous mesh — adjacent chunks' edge samples become triangle
            // corners just like internal ones, with no per-chunk fan
            // discontinuity. Cells with any corner missing (edge of loaded
            // area) just don't emit triangles; the alpha-fade hides those.
            int vertsPerChunk = N * N;
            int totalVerts = chunkCount * vertsPerChunk;
            // Worst-case index count: every vertex is the lower-left corner of
            // a cell. 2 tris * 3 indices = 6 per cell. Real count is lower
            // because actual edge vertices have no upper/right neighbor; we
            // set IndicesCount to the real count after the grid walk.
            int maxIndices = totalVerts * 6;

            var mesh = new MeshData(totalVerts, maxIndices, withNormals: false, withUv: false, withRgba: true, withFlags: false)
            {
                xyz = new float[totalVerts * 3],
                Rgba = new byte[totalVerts * 4],
                Indices = new int[maxIndices],
                VerticesCount = totalVerts,
                IndicesCount = 0,
            };

            // (globalSampleX, globalSampleZ) -> vertex index in mesh arrays.
            var vertexAt = new System.Collections.Generic.Dictionary<(int gx, int gz), int>(totalVerts);

            int vi = 0;
            foreach (var kvp in store.Map)
            {
                int cx = kvp.Key.X;
                int cz = kvp.Key.Z;
                var summary = kvp.Value;

                // Defense against pre-existing bogus heights persisted by an
                // older build before the server-side filter landed. Anything
                // above this cap (well above any reasonable MapSizeY) is a
                // RainHeightMap underflow sentinel; substitute the chunk's
                // mean valid height so it doesn't render as a sky spike.
                int heightCap = 4096;
                int chunkValid = 0;
                int chunkSum = 0;
                for (int s = 0; s < N * N; s++)
                {
                    if (summary.Heights[s] < heightCap) { chunkValid++; chunkSum += summary.Heights[s]; }
                }
                int chunkFallback = chunkValid > 0 ? chunkSum / chunkValid : 128;

                for (int sz = 0; sz < N; sz++)
                {
                    int worldZ = cz * 32 + InChunkBase + sz * InChunkStep;
                    int gz = cz * N + sz;
                    for (int sx = 0; sx < N; sx++)
                    {
                        int worldX = cx * 32 + InChunkBase + sx * InChunkStep;
                        int gx = cx * N + sx;
                        int s = sz * N + sx;
                        int y = summary.Heights[s] < heightCap ? summary.Heights[s] : chunkFallback;
                        int blockId = summary.SurfaceBlockIds[s];

                        // Store origin-relative — keeps values near 0 for fp32 GPU math.
                        mesh.xyz[vi * 3 + 0] = (float)(worldX - originX);
                        mesh.xyz[vi * 3 + 1] = y;
                        mesh.xyz[vi * 3 + 2] = (float)(worldZ - originZ);

                        ColorFor(blockId, out byte r, out byte g, out byte b);
                        mesh.Rgba[vi * 4 + 0] = r;
                        mesh.Rgba[vi * 4 + 1] = g;
                        mesh.Rgba[vi * 4 + 2] = b;
                        mesh.Rgba[vi * 4 + 3] = 255;

                        vertexAt[(gx, gz)] = vi;
                        vi++;
                    }
                }
            }

            // Second pass: triangulate by global grid. For each populated
            // sample, treat it as the (gx, gz) corner of a cell and emit two
            // triangles if all four corners exist in the dictionary.
            int ii = 0;
            foreach (var entry in vertexAt)
            {
                int gx = entry.Key.gx;
                int gz = entry.Key.gz;
                int i00 = entry.Value;
                if (vertexAt.TryGetValue((gx + 1, gz), out int i10)
                    && vertexAt.TryGetValue((gx, gz + 1), out int i01)
                    && vertexAt.TryGetValue((gx + 1, gz + 1), out int i11))
                {
                    mesh.Indices[ii++] = i00;
                    mesh.Indices[ii++] = i10;
                    mesh.Indices[ii++] = i01;
                    mesh.Indices[ii++] = i10;
                    mesh.Indices[ii++] = i11;
                    mesh.Indices[ii++] = i01;
                }
            }
            mesh.IndicesCount = ii;

            if (meshRef != null) capi.Render.DeleteMesh(meshRef);
            meshRef = capi.Render.UploadMesh(mesh);
            dirty = false;

            capi.Logger.Notification(
                "[TopoHorizon] ChunkLOD mesh rebuilt: {0} chunks, {1} verts, {2} tris (global-grid triangulation)",
                chunkCount, totalVerts, ii / 3);
        }

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            timeSinceRebuild += deltaTime;
            if (dirty && timeSinceRebuild >= RebuildThrottleSeconds)
            {
                RebuildMesh();
                timeSinceRebuild = 0f;
            }
            if (meshRef == null || shaderProg == null) return;

            EntityPlayer entity = capi.World?.Player?.Entity;
            if (entity == null) return;

            // Vertices are stored origin-relative. Translate by
            // (origin - cam) so the GPU receives small camera-relative
            // values; the (large - large) subtraction happens here in
            // doubles, not on the GPU in fp32.
            mvMat.Identity()
                 .Set(capi.Render.CameraMatrixOrigin)
                 .Translate(
                     (float)(originX - entity.CameraPos.X),
                     (float)(0      - entity.CameraPos.Y),
                     (float)(originZ - entity.CameraPos.Z));

            shaderProg.Use();
            capi.Render.GLEnableDepthTest();
            capi.Render.GLDepthMask(true);
            capi.Render.GlToggleBlend(true);
            shaderProg.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
            shaderProg.UniformMatrix("modelViewMatrix", mvMat.Values);
            capi.Render.RenderMesh(meshRef);
            shaderProg.Stop();
        }

        public void Dispose()
        {
            if (meshRef != null) { capi.Render.DeleteMesh(meshRef); meshRef = null; }
            shaderProg?.Dispose();
            shaderProg = null;
        }

        /// <summary>
        /// Maps a block id to an approximate surface color via the block's
        /// EnumBlockMaterial. Crude but covers the common cases (soil, grass,
        /// stone, water, wood, leaves, sand, snow, ...). Refine to texture-
        /// averaged colors in a later pass if needed.
        /// </summary>
        private void ColorFor(int blockId, out byte r, out byte g, out byte b)
        {
            var block = capi.World.GetBlock(blockId);
            EnumBlockMaterial mat = block?.BlockMaterial ?? EnumBlockMaterial.Air;
            switch (mat)
            {
                case EnumBlockMaterial.Soil:    r = 130; g =  95; b =  60; break;
                case EnumBlockMaterial.Gravel:  r = 110; g =  95; b =  80; break;
                case EnumBlockMaterial.Sand:    r = 210; g = 195; b = 145; break;
                case EnumBlockMaterial.Wood:    r = 110; g =  75; b =  45; break;
                case EnumBlockMaterial.Leaves:  r =  60; g = 100; b =  40; break;
                case EnumBlockMaterial.Stone:   r = 130; g = 130; b = 130; break;
                case EnumBlockMaterial.Ore:     r =  90; g =  90; b =  90; break;
                case EnumBlockMaterial.Liquid:  r =  50; g = 100; b = 180; break;
                case EnumBlockMaterial.Lava:    r = 220; g =  80; b =  30; break;
                case EnumBlockMaterial.Snow:    r = 240; g = 245; b = 250; break;
                case EnumBlockMaterial.Ice:     r = 190; g = 220; b = 240; break;
                case EnumBlockMaterial.Metal:   r = 170; g = 170; b = 175; break;
                case EnumBlockMaterial.Mantle:  r =  80; g =  30; b =  30; break;
                case EnumBlockMaterial.Plant:   r =  75; g = 130; b =  45; break;
                case EnumBlockMaterial.Glass:   r = 190; g = 220; b = 240; break;
                case EnumBlockMaterial.Ceramic: r = 165; g = 130; b = 115; break;
                case EnumBlockMaterial.Cloth:   r = 200; g = 180; b = 140; break;
                case EnumBlockMaterial.Brick:   r = 165; g =  80; b =  55; break;
                case EnumBlockMaterial.Fire:    r = 240; g = 110; b =  50; break;
                default:                        r = 200; g =   0; b = 200; break;  // missing-mapping magenta
            }
        }

        // Vertex shader: depth bias + far-plane clamp identical to
        // HorizonRenderer (see doc/notes.custom-mesh-rendering.md). Pass per-
        // vertex color and camera distance through to the fragment shader.
        private const string VertexShaderCode = @"
#version 330 core
layout(location = 0) in vec3 vertex;
layout(location = 1) in vec4 color;
uniform mat4 projectionMatrix;
uniform mat4 modelViewMatrix;
out vec4 vColor;
out float vCameraDist;
void main() {
    vec4 viewPos = modelViewMatrix * vec4(vertex, 1.0);
    vec4 clipPos = projectionMatrix * viewPos;
    clipPos.z += clipPos.w * 0.0001;
    clipPos.z = min(clipPos.z, clipPos.w * 0.99999);
    gl_Position = clipPos;
    vColor = color;
    vCameraDist = length(viewPos.xz);
}
";

        private const string FragmentShaderCode = @"
#version 330 core
in vec4 vColor;
in float vCameraDist;
out vec4 outColor;

const float nearCutoff = 256.0;
const float fadeIn     = 512.0;

void main() {
    if (vCameraDist < nearCutoff) discard;
    float alpha = smoothstep(nearCutoff, nearCutoff + fadeIn, vCameraDist) * vColor.a;
    outColor = vec4(vColor.rgb, alpha);
}
";
    }
}
