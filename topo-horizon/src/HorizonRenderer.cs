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
        //
        // Vertex shader applies natural perspective depth + two adjustments:
        //
        //  1. A uniform +bias on clip-space z, so LOD geometry always sits
        //     slightly behind chunks at the same world position. Without this,
        //     LOD vertices and chunk surfaces at identical world coords write
        //     identical depth and z-fight (the bug where the eastern shore got
        //     occluded by LOD across the river: chunks at ~500m had natural
        //     depth ~0.9998 and the previous blanket z=0.999*w override gave
        //     LOD a smaller (closer) depth, so LOD won).
        //
        //  2. A min-clamp at 0.99999*w so geometry beyond the original far
        //     plane (the chunks' far-plane is sized for chunk render distance,
        //     a few km; our LOD extends 20km) is forced just inside the far
        //     plane instead of being clipped. Without this, distant peaks
        //     shrink as you look at them directly (view-space depth maxes when
        //     looking on-axis, more of the peak gets far-clipped).
        //
        // Within the original frustum, depth is natural, so LOD self-occludes
        // correctly (near LOD covers far LOD). Beyond the original frustum all
        // LOD shares depth = 0.99999 and z-fights internally; that's tolerable
        // because nothing else renders out there.
        private const string VertexShaderCode = @"
#version 330 core
layout(location = 0) in vec3 vertex;
uniform mat4 projectionMatrix;
uniform mat4 modelViewMatrix;
out float vY;
out float vCameraDist;
void main() {
    vec4 viewPos = modelViewMatrix * vec4(vertex, 1.0);
    vec4 clipPos = projectionMatrix * viewPos;
    clipPos.z += clipPos.w * 0.0001;
    clipPos.z = min(clipPos.z, clipPos.w * 0.99999);
    gl_Position = clipPos;
    vY = vertex.y;
    vCameraDist = length(viewPos.xz);
}
";

        // Fragment shader: elevation-gradient color, discard fragments inside
        // a near-camera ring so the real chunk terrain takes over (no z-fight).
        // Soft fade-in across the next stretch keeps the seam from being a
        // hard line.
        private const string FragmentShaderCode = @"
#version 330 core
in float vY;
in float vCameraDist;
uniform float seaLevelBlock;
out vec4 outColor;

const float nearCutoff = 256.0;
const float fadeIn     = 512.0;

void main() {
    if (vCameraDist < nearCutoff) discard;

    float elev = clamp((vY - seaLevelBlock) / 200.0, 0.0, 1.0);
    vec3 lowColor  = vec3(0.20, 0.45, 0.18);
    vec3 midColor  = vec3(0.50, 0.42, 0.22);
    vec3 highColor = vec3(0.92, 0.94, 0.98);
    vec3 c = (elev < 0.5)
        ? mix(lowColor,  midColor,  elev * 2.0)
        : mix(midColor,  highColor, (elev - 0.5) * 2.0);

    float alpha = smoothstep(nearCutoff, nearCutoff + fadeIn, vCameraDist);
    outColor = vec4(c, alpha);
}
";
    }
}
