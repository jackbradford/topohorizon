using System;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace TopoHorizon
{
    /// <summary>
    /// Builds a coarse triangle mesh from the heightmap at construction time
    /// and draws it every Opaque-stage frame. The mesh sits at the same
    /// world coordinates as the real chunks, so VS's depth buffer naturally
    /// occludes the LOD where real chunks have rendered already.
    /// </summary>
    public class HorizonRenderer : IRenderer
    {
        private readonly ICoreClientAPI capi;
        private readonly Heightmap map;
        private readonly int worldOriginX;
        private readonly int worldOriginZ;
        private readonly int seaLevelBlock;
        private readonly int vertM;
        private readonly int spacing;

        private MeshRef meshRef;
        private int vertexCount;
        private int triangleCount;

        // RenderOrder 0.35 puts us just before vanilla opaque world (around 0.36–0.4),
        // so real chunks draw on top of us via the depth buffer.
        public double RenderOrder => 0.35;
        public int RenderRange => 9999;

        public HorizonRenderer(ICoreClientAPI capi, Heightmap map, HorizonConfig config)
        {
            this.capi = capi;
            this.map = map;
            worldOriginX = config.WorldOriginXOverride ?? map.WorldOriginX;
            worldOriginZ = config.WorldOriginZOverride ?? map.WorldOriginZ;
            seaLevelBlock = config.SeaLevelBlockOverride ?? map.SeaLevelBlock;
            vertM = config.VerticalMetersPerBlockOverride ?? map.VerticalMetersPerBlock;
            spacing = Math.Max(1, config.VertexSpacingMeters);

            BuildAndUploadMesh();
        }

        private void BuildAndUploadMesh()
        {
            int vw = (map.Width  + spacing - 1) / spacing + 1;
            int vh = (map.Height + spacing - 1) / spacing + 1;
            int totalVerts = vw * vh;
            int totalIndices = (vw - 1) * (vh - 1) * 6;
            vertexCount = totalVerts;
            triangleCount = totalIndices / 3;

            var mesh = new MeshData(totalVerts, totalIndices, false)
            {
                xyz = new float[totalVerts * 3],
                Rgba = new byte[totalVerts * 4],
                Indices = new int[totalIndices],
                Flags = new int[totalVerts],
                VerticesCount = totalVerts,
                IndicesCount = totalIndices,
            };

            // Vertices in LOCAL coords (relative to worldOriginX/Z, 0). The
            // model matrix translates the whole mesh into world space.
            int vi = 0;
            for (int z = 0; z < vh; z++)
            {
                int pz = Math.Min(z * spacing, map.Height - 1);
                for (int x = 0; x < vw; x++)
                {
                    int px = Math.Min(x * spacing, map.Width - 1);
                    short meters = map.GetMetersAtPixel(px, pz);

                    float y = seaLevelBlock + (vertM > 0 ? meters / (float)vertM : meters);

                    mesh.xyz[vi * 3 + 0] = px;
                    mesh.xyz[vi * 3 + 1] = y;
                    mesh.xyz[vi * 3 + 2] = pz;

                    var (r, g, b) = ElevationColor(meters);
                    mesh.Rgba[vi * 4 + 0] = r;
                    mesh.Rgba[vi * 4 + 1] = g;
                    mesh.Rgba[vi * 4 + 2] = b;
                    mesh.Rgba[vi * 4 + 3] = 255;

                    // Flags = 0 (no special vertex flags). Some VS shaders
                    // read normals from this; we leave at zero and accept
                    // whatever default lighting falls out.
                    mesh.Flags[vi] = 0;

                    vi++;
                }
            }

            int ii = 0;
            for (int z = 0; z < vh - 1; z++)
            {
                for (int x = 0; x < vw - 1; x++)
                {
                    int i0 = z * vw + x;
                    int i1 = i0 + 1;
                    int i2 = i0 + vw;
                    int i3 = i2 + 1;
                    // Two triangles, CCW winding when viewed from above
                    mesh.Indices[ii++] = i0;
                    mesh.Indices[ii++] = i2;
                    mesh.Indices[ii++] = i1;
                    mesh.Indices[ii++] = i1;
                    mesh.Indices[ii++] = i2;
                    mesh.Indices[ii++] = i3;
                }
            }

            meshRef = capi.Render.UploadMesh(mesh);

            capi.Logger.Notification(
                "[TopoHorizon] Mesh: {0}×{1} verts ({2} total, {3} tris) " +
                "at {4} m/vertex, origin ({5},{6})",
                vw, vh, totalVerts, triangleCount,
                spacing, worldOriginX, worldOriginZ);
        }

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            if (meshRef == null) return;

            IRenderAPI rpi = capi.Render;

            // Build model matrix: translate vertices from local (mesh) space
            // into world space at (worldOriginX, 0, worldOriginZ).
            float[] modelMat = Mat4f.Create();
            Mat4f.Translate(modelMat, modelMat, worldOriginX, 0, worldOriginZ);

            float[] viewMatrix = new float[16];
            for (int i = 0; i < 16; i++) viewMatrix[i] = (float)rpi.CameraMatrixOrigin[i];

            IStandardShaderProgram prog = rpi.PreparedStandardShader(
                worldOriginX, 0, worldOriginZ);
            prog.ModelMatrix = modelMat;
            prog.ViewMatrix = viewMatrix;
            // No texture — mesh uses per-vertex Rgba only.
            prog.Tex2D = 0;
            prog.AlphaTest = 0.01f;

            rpi.RenderMesh(meshRef);
            prog.Stop();
        }

        public void Dispose()
        {
            if (meshRef != null)
            {
                capi.Render.DeleteMesh(meshRef);
                meshRef = null;
            }
        }

        /// <summary>
        /// Per-vertex color from elevation. Simple step gradient: water →
        /// lowland green → hills → mountain brown → alpine pale. Refine to
        /// biome-aware in a later pass.
        /// </summary>
        private static (byte r, byte g, byte b) ElevationColor(short m)
        {
            if (m <= 0)    return (60,  90,  150);   // water / nodata
            if (m < 30)    return (95,  125, 70);    // riparian / lowland
            if (m < 100)   return (80,  115, 55);    // green hills
            if (m < 250)   return (100, 95,  55);    // wooded mountain
            if (m < 400)   return (120, 95,  65);    // bare mountain
            return (185, 180, 195);                  // alpine / snow
        }
    }
}
