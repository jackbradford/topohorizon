using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace TopoHorizon
{
    /// <summary>
    /// A bisect probe — clones the engine's WireframeCube pattern verbatim
    /// (see decompiled VintagestoryLib WireframeCube.cs:54-75). If THIS draws
    /// but HorizonRenderer's terrain mesh does not, we know the failure is
    /// in our mesh/shader construction, not in the IRenderer plumbing. If
    /// THIS also fails to appear, the failure is upstream (ModSystem registration,
    /// data path, or some environment-level VS issue).
    ///
    /// Positions a 20-block wireframe cube floating 30 blocks in front of and
    /// 5 blocks above the player on every frame, so it's guaranteed in-frustum.
    /// </summary>
    public class DebugCubeRenderer : IRenderer
    {
        private readonly ICoreClientAPI capi;
        private MeshRef cubeRef;
        private readonly Matrixf mvMat = new Matrixf();
        private int frameCount;

        public double RenderOrder => 0.5;
        public int RenderRange => 9999;

        public DebugCubeRenderer(ICoreClientAPI capi)
        {
            this.capi = capi;

            MeshData cube = LineMeshUtil.GetCube(ColorUtil.WhiteArgb);
            cube.Flags = new int[cube.VerticesCount];
            for (int i = 0; i < cube.Flags.Length; i++) cube.Flags[i] = 256;
            cubeRef = capi.Render.UploadMesh(cube);

            capi.Logger.Notification(
                "[TopoHorizon DebugCube] Uploaded cube mesh: {0} verts, {1} indices",
                cube.VerticesCount, cube.IndicesCount);
        }

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            if (cubeRef == null) return;

            EntityPlayer entity = capi.World?.Player?.Entity;
            if (entity == null) return;

            frameCount++;
            if (frameCount <= 3)
            {
                capi.Logger.Notification(
                    "[TopoHorizon DebugCube] OnRenderFrame #{0} stage={1} cameraPos=({2:F0},{3:F0},{4:F0})",
                    frameCount, stage,
                    entity.CameraPos.X, entity.CameraPos.Y, entity.CameraPos.Z);
            }

            double posx = entity.Pos.X;
            double posy = entity.Pos.Y + 5;
            double posz = entity.Pos.Z + 30;
            float scale = 10f;

            mvMat.Identity()
                 .Set(capi.Render.CameraMatrixOrigin)
                 .Translate(posx - entity.CameraPos.X, posy - entity.CameraPos.Y, posz - entity.CameraPos.Z)
                 .Scale(scale, scale, scale);

            IShaderProgram program = capi.Shader.GetProgram(25); // Wireframe
            program.Use();
            capi.Render.LineWidth = 3f;
            capi.Render.GLEnableDepthTest();
            capi.Render.GLDepthMask(false);
            capi.Render.GlToggleBlend(true);
            program.Uniform("origin", new Vec3f(0f, 0f, 0f));
            program.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
            program.UniformMatrix("modelViewMatrix", mvMat.Values);
            program.Uniform("colorIn", new Vec4f(1f, 0f, 1f, 1f));
            capi.Render.RenderMesh(cubeRef);
            program.Stop();
            capi.Render.LineWidth = 1.6f;
            capi.Render.GLDepthMask(true);
        }

        public void Dispose()
        {
            if (cubeRef != null)
            {
                capi.Render.DeleteMesh(cubeRef);
                cubeRef = null;
            }
        }
    }
}
