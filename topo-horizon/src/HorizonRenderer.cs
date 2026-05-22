using System;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace TopoHorizon
{
    /// <summary>
    /// Builds a coarse triangle mesh from the heightmap at construction time
    /// and draws it every Opaque-stage frame. Uses a custom GLSL shader so
    /// we don't fight VS's standard shader's expectations (textures, lighting
    /// uniforms, etc.) — the shader takes vertex position only and computes
    /// an elevation-gradient color in the fragment stage.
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
        private IShaderProgram shaderProg;
        private int vertexCount;
        private int triangleCount;
        private int frameCount;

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

            capi.Event.ReloadShader += LoadShader;
            LoadShader();
            BuildAndUploadMesh();
        }

        private bool LoadShader()
        {
            shaderProg?.Dispose();
            shaderProg = capi.Shader.NewShaderProgram();
            shaderProg.VertexShader = capi.Shader.NewShader(EnumShaderType.VertexShader);
            shaderProg.FragmentShader = capi.Shader.NewShader(EnumShaderType.FragmentShader);
            shaderProg.VertexShader.Code = VertexShaderCode;
            shaderProg.FragmentShader.Code = FragmentShaderCode;
            capi.Shader.RegisterMemoryShaderProgram("topohorizon", shaderProg);
            bool ok = shaderProg.Compile();
            capi.Logger.Notification("[TopoHorizon] Shader compile {0}", ok ? "OK" : "FAILED");
            return ok;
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
                Indices = new int[totalIndices],
                VerticesCount = totalVerts,
                IndicesCount = totalIndices,
            };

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
                    // CCW winding when viewed from +Y (above), so back-face
                    // culling won't hide the mesh from a camera looking down.
                    mesh.Indices[ii++] = i0;
                    mesh.Indices[ii++] = i1;
                    mesh.Indices[ii++] = i2;
                    mesh.Indices[ii++] = i1;
                    mesh.Indices[ii++] = i3;
                    mesh.Indices[ii++] = i2;
                }
            }

            meshRef = capi.Render.UploadMesh(mesh);

            capi.Logger.Notification(
                "[TopoHorizon] Mesh: {0}×{1} verts ({2} total, {3} tris) " +
                "at {4} m/vertex, origin ({5},{6}), seaLevel={7}",
                vw, vh, totalVerts, triangleCount,
                spacing, worldOriginX, worldOriginZ, seaLevelBlock);
        }

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            if (meshRef == null || shaderProg == null) return;

            frameCount++;
            if (frameCount <= 3)
            {
                var p = capi.World.Player?.Entity?.Pos;
                capi.Logger.Notification(
                    "[TopoHorizon] OnRenderFrame #{0} stage={1} player=({2:F0},{3:F0},{4:F0})",
                    frameCount, stage,
                    p?.X ?? 0, p?.Y ?? 0, p?.Z ?? 0);
            }

            IRenderAPI rpi = capi.Render;

            float[] modelMat = Mat4f.Create();
            Mat4f.Translate(modelMat, modelMat, worldOriginX, 0, worldOriginZ);

            float[] viewMatrix = new float[16];
            for (int i = 0; i < 16; i++) viewMatrix[i] = (float)rpi.CameraMatrixOrigin[i];

            float[] projMatrix = new float[16];
            for (int i = 0; i < 16; i++) projMatrix[i] = (float)rpi.CurrentProjectionMatrix[i];

            float[] mvp = Mat4f.Create();
            Mat4f.Mul(mvp, projMatrix, viewMatrix);
            Mat4f.Mul(mvp, mvp, modelMat);

            try
            {
                IShaderProgram curShader = rpi.CurrentActiveShader;
                curShader?.Stop();

                shaderProg.Use();
                rpi.GlToggleBlend(true);
                shaderProg.UniformMatrix("mvpMatrix", mvp);
                shaderProg.Uniform("seaLevelBlock", (float)seaLevelBlock);
                rpi.RenderMesh(meshRef);
                shaderProg.Stop();

                curShader?.Use();
            }
            catch (Exception ex)
            {
                if (frameCount == 1)
                    capi.Logger.Error("[TopoHorizon] Render exception: {0}", ex.Message);
            }
        }

        public void Dispose()
        {
            if (meshRef != null)
            {
                capi.Render.DeleteMesh(meshRef);
                meshRef = null;
            }
            shaderProg?.Dispose();
            shaderProg = null;
        }

        // DEBUG vertex shader: emits a fixed clip-space triangle that
        // covers most of the screen, regardless of input vertex data.
        // If we don't see magenta after this, our shader pipeline isn't
        // being used at all by VS for this mesh.
        private const string VertexShaderCode = @"
#version 330 core
layout(location = 0) in vec3 vertex;
uniform mat4 mvpMatrix;
out float vY;
void main() {
    int i = gl_VertexID % 3;
    if (i == 0) gl_Position = vec4(-0.8, -0.8, 0.0, 1.0);
    else if (i == 1) gl_Position = vec4(0.8, -0.8, 0.0, 1.0);
    else gl_Position = vec4(0.0, 0.8, 0.0, 1.0);
    vY = vertex.y;
}
";

        // NOTE: shader source is parsed as bytes by VS's GLSL compiler — keep
        // it strict ASCII. Multi-byte UTF-8 chars in comments break parsing
        // ("unexpected end of file" because the comment never terminates).
        // DEBUG: solid magenta. If we see magenta anywhere in the world,
        // the mesh is rendering and the previous invisibility was a color
        // issue. If we see nothing, the mesh isn't producing visible
        // pixels at all (MVP/position bug).
        private const string FragmentShaderCode = @"
#version 330 core
in float vY;
uniform float seaLevelBlock;
out vec4 outColor;
void main() {
    outColor = vec4(1.0, 0.0, 1.0, 1.0);
}
";
    }
}
