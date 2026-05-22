using System;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace TopoHorizon
{
    /// <summary>
    /// Builds a coarse triangle mesh from the heightmap at construction time
    /// and draws it every Opaque-stage frame. Render protocol mirrors the
    /// engine's own WireframeCube (decompiled VintagestoryLib WireframeCube.cs:54-75):
    /// separate projectionMatrix + modelViewMatrix uniforms, camera-relative
    /// translate, explicit depth+blend state.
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
        private readonly Matrixf mvMat = new Matrixf();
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

            // Tell the ctor we don't want Uv/Rgba/Flags either — keeps the VAO
            // to just attribute slot 0 (xyz) matching our custom shader.
            var mesh = new MeshData(totalVerts, totalIndices, false, false, false, false)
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
                "[TopoHorizon] Mesh: {0}x{1} verts ({2} total, {3} tris) " +
                "at {4} m/vertex, origin ({5},{6}), seaLevel={7}",
                vw, vh, totalVerts, triangleCount,
                spacing, worldOriginX, worldOriginZ, seaLevelBlock);
        }

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            if (meshRef == null || shaderProg == null) return;
            EntityPlayer entity = capi.World?.Player?.Entity;
            if (entity == null) return;

            frameCount++;
            if (frameCount <= 3)
            {
                capi.Logger.Notification(
                    "[TopoHorizon] OnRenderFrame #{0} stage={1} cameraPos=({2:F0},{3:F0},{4:F0})",
                    frameCount, stage,
                    entity.CameraPos.X, entity.CameraPos.Y, entity.CameraPos.Z);
            }

            mvMat.Identity()
                 .Set(capi.Render.CameraMatrixOrigin)
                 .Translate(
                     worldOriginX - entity.CameraPos.X,
                     -entity.CameraPos.Y,
                     worldOriginZ - entity.CameraPos.Z);

            shaderProg.Use();
            capi.Render.GLEnableDepthTest();
            capi.Render.GLDepthMask(true);
            capi.Render.GlToggleBlend(true);
            shaderProg.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
            shaderProg.UniformMatrix("modelViewMatrix", mvMat.Values);
            shaderProg.Uniform("seaLevelBlock", (float)seaLevelBlock);
            capi.Render.RenderMesh(meshRef);
            shaderProg.Stop();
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

        // NOTE: shader source is parsed as bytes by VS's GLSL compiler -- keep
        // it strict ASCII. Multi-byte UTF-8 chars in comments break parsing
        // ("unexpected end of file" because the comment never terminates).
        private const string VertexShaderCode = @"
#version 330 core
layout(location = 0) in vec3 vertex;
uniform mat4 projectionMatrix;
uniform mat4 modelViewMatrix;
out float vY;
void main() {
    gl_Position = projectionMatrix * modelViewMatrix * vec4(vertex, 1.0);
    vY = vertex.y;
}
";

        // DEBUG: solid magenta to prove the mesh draws in world space.
        // Once we see magenta hills, swap in the real elevation-gradient color.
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
