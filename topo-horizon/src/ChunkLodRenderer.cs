using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace TopoHorizon
{
    /// <summary>
    /// Per-tile LOD renderer. The store of per-chunk summaries is partitioned
    /// into TileSize×TileSize-chunk tiles, each with its own MeshRef. A chunk
    /// update touches at most 4 tiles (own + W/S/SW neighbors when on a tile
    /// boundary), each tile rebuild is a tiny VBO instead of the whole world.
    /// Replaces the previous whole-mesh rebuild that crashed the amdgpu
    /// driver during long LOD-ring fills (2026-05-27 incident).
    ///
    /// Global-grid stitching from b50db01 is preserved: each tile additionally
    /// pulls in its N/E/NE skirt chunks, so cells crossing a tile boundary are
    /// emitted by the tile to the SW with no visible gap.
    ///
    /// Render protocol unchanged from v2 — camera-relative MV (origin-relative
    /// vertices to keep fp32 well-behaved), depth bias, far-plane clamp,
    /// near fade-in. See doc/notes.custom-mesh-rendering.md.
    /// </summary>
    public class ChunkLodRenderer : IRenderer
    {
        private const int N = LodSummary.SamplesPerAxis;     // 4
        private const int InChunkBase = 4;
        private const int InChunkStep = 8;

        // 16 chunks/axis = 256 chunks/tile. At full Phase 5 LOD radius (256),
        // ~1024 tiles, each ~4k verts (~50 KB VBO) — well below any size the
        // amdgpu MES has trouble freeing while a draw is in flight.
        private const int TileSize = 16;

        private const int HeightCap = 4096;

        // Per-frame rebuild budget. With server-side budget at 10 chunks/sec
        // and each chunk dirtying up to 4 tiles, worst case is 40 dirty tiles
        // per second. At 60 fps that's <1 rebuild/frame on average — this cap
        // just bounds spike behavior during initial flood.
        private const int MaxTileRebuildsPerFrame = 4;

        private readonly ICoreClientAPI capi;
        private readonly HorizonClientStoreMod store;

        // Mesh-wide origin: tile vertices are stored as (worldX - originX, Y,
        // worldZ - originZ) so fp32 GPU math stays well-behaved. Set once on
        // first arrival of any summary and stays put — Portland fits within
        // ±20 km of the chosen origin.
        private double originX;
        private double originZ;
        private bool originSet;

        private IShaderProgram shaderProg;
        private readonly Matrixf mvMat = new Matrixf();

        // Frustum culling scratch (reused per frame): clip = proj·modelView in
        // the renderer's origin-relative vertex space, then 6 planes
        // (a,b,c,d) where a point is inside iff a*x+b*y+c*z+d >= 0.
        // Re-enabled 2026-05-28 after `.frustumtest` validated the planes
        // (point dead-ahead inside all 6; symmetric L/R; far plane degenerate
        // but harmless under VS's infinite-far projection). static readonly so
        // toggling it doesn't trip CS0162.
        private static readonly bool FrustumCullEnabled = true;
        private readonly float[] clipMat = new float[16];
        private readonly float[] frustumPlanes = new float[24];

        // Set by the `.frustumtest` chat command; serviced next Opaque frame
        // (where proj/mv are the world matrices, not the GUI ortho).
        private bool frustumTestRequested;
        public void RequestFrustumTest() => frustumTestRequested = true;

        // Resident working set: keep tile VBOs only within LodChunkRadius of
        // the camera (from HorizonConfig, should match the server's value).
        // Re-evaluated when the camera crosses a tile boundary (lastWsTX/TZ).
        private readonly int lodRenderRadiusChunks;
        private int lastWsTX = int.MinValue, lastWsTZ = int.MinValue;

        private class TileEntry
        {
            public int TX, TZ;
            public MeshRef Ref;
            public bool Dirty;
            public int MinY, MaxY;  // sampled height bounds, for the cull AABB
        }

        private readonly Dictionary<(int TX, int TZ), TileEntry> tiles = new();

        public double RenderOrder => 0.35;
        public int RenderRange => 9999;

        public ChunkLodRenderer(ICoreClientAPI capi, HorizonClientStoreMod store, int lodChunkRadius)
        {
            this.capi = capi;
            this.store = store;
            this.lodRenderRadiusChunks = lodChunkRadius;

            capi.Event.ReloadShader += LoadShader;
            LoadShader();

            store.SummaryUpdated += OnSummaryUpdated;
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

        private void OnSummaryUpdated(IReadOnlyList<(int X, int Z)> keys)
        {
            foreach (var (cx, cz) in keys) MarkDirty(cx, cz);
        }

        private void MarkDirty(int cx, int cz)
        {
            int tx = ChunkToTile(cx);
            int tz = ChunkToTile(cz);
            GetOrCreate(tx, tz).Dirty = true;

            // If the chunk sits on its tile's W or S boundary chunk row, it
            // also belongs to the next-door tile's E/N skirt — that tile's
            // boundary cells reach into our chunk for their NE corners.
            bool onWest  = Mod(cx, TileSize) == 0;
            bool onSouth = Mod(cz, TileSize) == 0;
            if (onWest)             GetOrCreate(tx - 1, tz).Dirty = true;
            if (onSouth)            GetOrCreate(tx, tz - 1).Dirty = true;
            if (onWest && onSouth)  GetOrCreate(tx - 1, tz - 1).Dirty = true;
        }

        private TileEntry GetOrCreate(int tx, int tz)
        {
            var key = (tx, tz);
            if (!tiles.TryGetValue(key, out var tile))
            {
                tile = new TileEntry { TX = tx, TZ = tz, Dirty = true };
                tiles[key] = tile;
            }
            return tile;
        }

        // Floor-divide so negative chunk coords (south/west of world origin)
        // map to the correct tile.
        private static int ChunkToTile(int c) =>
            c >= 0 ? c / TileSize : -((-c + TileSize - 1) / TileSize);

        private static int Mod(int a, int b)
        {
            int r = a % b;
            return r < 0 ? r + b : r;
        }

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            // Set the mesh-wide origin the first time we have any data — must
            // happen before any tile rebuild since vertex coords are
            // origin-relative.
            if (!originSet && store.Count > 0)
            {
                foreach (var kvp in store.Map)
                {
                    originX = kvp.Key.X * 32;
                    originZ = kvp.Key.Z * 32;
                    break;
                }
                originSet = true;
                capi.Logger.Notification(
                    "[TopoHorizon] ChunkLodRenderer v3 (per-tile) mesh origin set to ({0:F0}, {1:F0})",
                    originX, originZ);
            }
            if (!originSet) return;

            EntityPlayer entity = capi.World?.Player?.Entity;
            if (entity == null) return;

            // Bound the resident tile set to LodChunkRadius around the camera:
            // evict far tiles' VBOs, bring near ones back in. Only when the
            // camera crosses a tile boundary (cheap, avoids per-frame churn).
            int ptx = ChunkToTile((int)Math.Floor(entity.CameraPos.X / 32.0));
            int ptz = ChunkToTile((int)Math.Floor(entity.CameraPos.Z / 32.0));
            if (ptx != lastWsTX || ptz != lastWsTZ)
            {
                UpdateWorkingSet(ptx, ptz);
                lastWsTX = ptx;
                lastWsTZ = ptz;
            }

            int rebuilt = 0;
            foreach (var tile in tiles.Values)
            {
                if (!tile.Dirty) continue;
                RebuildTile(tile);
                rebuilt++;
                if (rebuilt >= MaxTileRebuildsPerFrame) break;
            }

            if (shaderProg == null) return;

            mvMat.Identity()
                 .Set(capi.Render.CameraMatrixOrigin)
                 .Translate(
                     (float)(originX - entity.CameraPos.X),
                     (float)(0      - entity.CameraPos.Y),
                     (float)(originZ - entity.CameraPos.Z));

            // Cutoff tracks the server-approved view distance: the LOD fades
            // to opaque right at the real-chunk edge, with a small overlap
            // band (hidden behind real chunks by the depth bias). This circle
            // matches VS's circular (Euclidean) real-chunk coverage and the
            // server's circular ring-skip — no dead band in any direction.
            // Read live every frame (NOT cached at connect) so changing view
            // distance mid-session retunes the boundary immediately.
            const float FadeBand = 48f;
            int viewDist = capi.World.Player.WorldData?.LastApprovedViewDistance ?? 256;
            float nearCutoff = Math.Max(viewDist - FadeBand, 64f);

            // Frustum planes in the same origin-relative vertex space the
            // tiles use, extracted from clip = projection·modelView.
            float[] proj = capi.Render.CurrentProjectionMatrix;
            if (FrustumCullEnabled || frustumTestRequested)
            {
                MultiplyMat4(clipMat, proj, mvMat.Values);
                ExtractFrustumPlanes(clipMat);
            }
            if (frustumTestRequested)
            {
                frustumTestRequested = false;
                RunFrustumTestReport(proj, nearCutoff);
            }

            shaderProg.Use();
            capi.Render.GLEnableDepthTest();
            capi.Render.GLDepthMask(true);
            capi.Render.GlToggleBlend(true);
            shaderProg.UniformMatrix("projectionMatrix", proj);
            shaderProg.UniformMatrix("modelViewMatrix", mvMat.Values);
            shaderProg.Uniform("nearCutoff", nearCutoff);
            shaderProg.Uniform("fadeBand", FadeBand);
            float nearCutoffSq = nearCutoff * nearCutoff;
            foreach (var tile in tiles.Values)
            {
                if (tile.Ref == null) continue;

                // Tile AABB in vertex space. +32 on the max edges covers the
                // N/E/NE skirt chunk; ±1 on Y pads the sampled height range.
                float minx = (float)(tile.TX * TileSize * 32 - originX);
                float maxx = (float)((tile.TX + 1) * TileSize * 32 + 32 - originX);
                float minz = (float)(tile.TZ * TileSize * 32 - originZ);
                float maxz = (float)((tile.TZ + 1) * TileSize * 32 + 32 - originZ);
                float miny = tile.MinY - 1f, maxy = tile.MaxY + 1f;
                if (FrustumCullEnabled && !AabbInFrustum(minx, miny, minz, maxx, maxy, maxz)) continue;

                // Cull-don't-discard: if the whole tile is inside the near
                // disc, every fragment would hit the shader's `discard`. Skip
                // the draw entirely. Tiles straddling the boundary still draw
                // and let the fragment test handle the partial edge.
                if (TileInsideNearDisc(minx, miny, minz, maxx, maxy, maxz, nearCutoffSq)) continue;

                capi.Render.RenderMesh(tile.Ref);
            }
            shaderProg.Stop();
        }

        // True iff the tile's entire geometry has view-space xz-distance below
        // the cutoff (== the shader's discard region). length(viewPos.xz) is
        // convex, so its max over the AABB is attained at a corner; testing
        // the 8 corners is therefore a safe upper bound — we never skip a tile
        // that has a visible fragment. Mirrors the vertex shader's metric
        // (viewPos = modelView · vertex; vCameraDist = length(viewPos.xz)).
        private bool TileInsideNearDisc(float minx, float miny, float minz, float maxx, float maxy, float maxz, float nearCutoffSq)
        {
            float[] m = mvMat.Values;
            float maxSq = 0f;
            for (int ci = 0; ci < 8; ci++)
            {
                float x = (ci & 1) == 0 ? minx : maxx;
                float y = (ci & 2) == 0 ? miny : maxy;
                float z = (ci & 4) == 0 ? minz : maxz;
                float vx = m[0] * x + m[4] * y + m[8] * z + m[12];
                float vz = m[2] * x + m[6] * y + m[10] * z + m[14];
                float dSq = vx * vx + vz * vz;
                if (dSq > maxSq) maxSq = dSq;
            }
            return maxSq < nearCutoffSq;
        }

        // outM = a * b, both column-major (OpenGL) float[16].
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

        // Gribb–Hartmann plane extraction (column-major). Each plane is
        // row3 ± rowK of the clip matrix; a point is inside iff
        // a*x + b*y + c*z + d >= 0. Matches VS's own CalcFrustumEquations.
        private void ExtractFrustumPlanes(float[] m)
        {
            SetPlane(0, m[3] + m[0], m[7] + m[4], m[11] + m[8],  m[15] + m[12]); // left
            SetPlane(1, m[3] - m[0], m[7] - m[4], m[11] - m[8],  m[15] - m[12]); // right
            SetPlane(2, m[3] + m[1], m[7] + m[5], m[11] + m[9],  m[15] + m[13]); // bottom
            SetPlane(3, m[3] - m[1], m[7] - m[5], m[11] - m[9],  m[15] - m[13]); // top
            SetPlane(4, m[3] + m[2], m[7] + m[6], m[11] + m[10], m[15] + m[14]); // near
            SetPlane(5, m[3] - m[2], m[7] - m[6], m[11] - m[10], m[15] - m[14]); // far
        }

        private void SetPlane(int i, float a, float b, float c, float d)
        {
            frustumPlanes[i * 4 + 0] = a;
            frustumPlanes[i * 4 + 1] = b;
            frustumPlanes[i * 4 + 2] = c;
            frustumPlanes[i * 4 + 3] = d;
        }

        // Conservative AABB-vs-frustum: cull only if the box is fully outside
        // some plane (tested via the box's positive vertex). May keep a few
        // boxes that straddle frustum corners — harmless.
        private bool AabbInFrustum(float minx, float miny, float minz, float maxx, float maxy, float maxz)
        {
            for (int i = 0; i < 6; i++)
            {
                float a = frustumPlanes[i * 4 + 0];
                float b = frustumPlanes[i * 4 + 1];
                float c = frustumPlanes[i * 4 + 2];
                float d = frustumPlanes[i * 4 + 3];
                // Skip degenerate planes (near-zero normal = no constraint).
                // VS's infinite-far projection yields a far plane that should
                // be (0,0,0,d); fp rounding leaves a ~1e-8 normal which, dotted
                // against tile coords up to ±16k, flips the sign and wrongly
                // culls distant tiles (worse as the camera turns). Real planes
                // have |normal|² ~ O(1), so this threshold only drops the
                // garbage far plane. Distance is already bounded by eviction.
                if (a * a + b * b + c * c < 1e-6f) continue;
                float px = a >= 0 ? maxx : minx;
                float py = b >= 0 ? maxy : miny;
                float pz = c >= 0 ? maxz : minz;
                if (a * px + b * py + c * pz + d < 0) return false;
            }
            return true;
        }

        // Diagnostic for the disabled frustum cull. Tests a point 100 blocks
        // straight ahead of the camera (guaranteed in view) against the 6
        // planes; if any signed distance is negative, that plane is wrong.
        // Reuses the exact proj/mv/planes the renderer computes this frame.
        private void RunFrustumTestReport(float[] proj, float nearCutoff)
        {
            // Tile cull breakdown for this frame — shows whether frustum
            // culling keeps the on-screen tiles (drawn) vs removes off-screen
            // ones (frustumCulled), so we can tell correct culling from
            // over-culling without breaking the render.
            float ncSq = nearCutoff * nearCutoff;
            int total = 0, fcull = 0, ncull = 0, drawn = 0;
            foreach (var tile in tiles.Values)
            {
                if (tile.Ref == null) continue;
                total++;
                float tminx = (float)(tile.TX * TileSize * 32 - originX);
                float tmaxx = (float)((tile.TX + 1) * TileSize * 32 + 32 - originX);
                float tminz = (float)(tile.TZ * TileSize * 32 - originZ);
                float tmaxz = (float)((tile.TZ + 1) * TileSize * 32 + 32 - originZ);
                float tminy = tile.MinY - 1f, tmaxy = tile.MaxY + 1f;
                if (!AabbInFrustum(tminx, tminy, tminz, tmaxx, tmaxy, tmaxz)) { fcull++; continue; }
                if (TileInsideNearDisc(tminx, tminy, tminz, tmaxx, tmaxy, tmaxz, ncSq)) { ncull++; continue; }
                drawn++;
            }
            capi.ShowChatMessage(string.Format(
                "[frustumtest] tiles: total={0} frustumCulled={1} nearCulled={2} drawn={3}",
                total, fcull, ncull, drawn));

            float[] m = mvMat.Values;
            // Camera forward in vertex space = -(third row of the mv rotation).
            float fx = -m[2], fy = -m[6], fz = -m[10];
            var cam = capi.World.Player.Entity.CameraPos;
            float cvx = (float)(cam.X - originX);
            float cvy = (float)cam.Y;
            float cvz = (float)(cam.Z - originZ);
            const float d = 100f;
            float px = cvx + d * fx, py = cvy + d * fy, pz = cvz + d * fz;

            capi.ShowChatMessage(string.Format(
                "[frustumtest] camVtx=({0:F1},{1:F1},{2:F1}) fwd=({3:F3},{4:F3},{5:F3})",
                cvx, cvy, cvz, fx, fy, fz));

            string[] names = { "L", "R", "B", "T", "N", "F" };
            var sb = new System.Text.StringBuilder("[frustumtest] dist@fwd100 (inside if>=0): ");
            bool allInside = true;
            for (int i = 0; i < 6; i++)
            {
                float a = frustumPlanes[i * 4 + 0];
                float b = frustumPlanes[i * 4 + 1];
                float c = frustumPlanes[i * 4 + 2];
                float pd = frustumPlanes[i * 4 + 3];
                float dist = a * px + b * py + c * pz + pd;
                if (dist < 0) allInside = false;
                sb.AppendFormat("{0}={1:F1} ", names[i], dist);
            }
            capi.ShowChatMessage(sb.ToString());
            capi.ShowChatMessage("[frustumtest] in-view point inside all planes? " + allInside);

            // Test the actual tile ~D blocks dead-ahead — the thing that
            // "vanishes" — and report each plane's positive-vertex distance.
            // A negative one names the plane wrongly culling an in-view tile.
            const float D = 2000f;
            int ttx = ChunkToTile((int)Math.Floor((cam.X + D * fx) / 32.0));
            int ttz = ChunkToTile((int)Math.Floor((cam.Z + D * fz) / 32.0));
            float amnx = (float)(ttx * TileSize * 32 - originX);
            float amxx = (float)((ttx + 1) * TileSize * 32 + 32 - originX);
            float amnz = (float)(ttz * TileSize * 32 - originZ);
            float amxz = (float)((ttz + 1) * TileSize * 32 + 32 - originZ);
            float amny = (float)cam.Y - 40f, amxy = (float)cam.Y + 40f;
            bool present = tiles.TryGetValue((ttx, ttz), out var lookTile) && lookTile.Ref != null;
            if (present) { amny = lookTile.MinY - 1f; amxy = lookTile.MaxY + 1f; }

            var sb2 = new System.Text.StringBuilder(string.Format(
                "[frustumtest] lookTile@{0}b ({1},{2}) hasMesh={3} posVtxDist: ", D, ttx, ttz, present));
            for (int i = 0; i < 6; i++)
            {
                float a = frustumPlanes[i * 4 + 0];
                float b = frustumPlanes[i * 4 + 1];
                float c = frustumPlanes[i * 4 + 2];
                float pd = frustumPlanes[i * 4 + 3];
                float vpx = a >= 0 ? amxx : amnx;
                float vpy = b >= 0 ? amxy : amny;
                float vpz = c >= 0 ? amxz : amnz;
                sb2.AppendFormat("{0}={1:F1} ", names[i], a * vpx + b * vpy + c * vpz + pd);
            }
            sb2.Append("culled=").Append(!AabbInFrustum(amnx, amny, amnz, amxx, amxy, amxz));
            capi.ShowChatMessage(sb2.ToString());

            capi.ShowChatMessage("[frustumtest] proj=[" +
                string.Join(",", Array.ConvertAll(proj, v => v.ToString("F3"))) + "]");
        }

        // Evict tile VBOs beyond the LOD radius and re-queue ones that come
        // back into range, bounding resident GPU memory to a window around
        // the camera regardless of how large the stored region is. TileEntry
        // objects (and the client-side summaries they read) are kept — only
        // the GPU mesh is freed — so a re-entering tile just rebuilds.
        // Hysteresis: evict a little beyond the resident radius so a camera
        // hovering on a boundary doesn't thrash build/free.
        private void UpdateWorkingSet(int ptx, int ptz)
        {
            int residentTiles = (lodRenderRadiusChunks + TileSize - 1) / TileSize + 1;
            int evictTiles = residentTiles + 2;
            foreach (var tile in tiles.Values)
            {
                int d = Math.Max(Math.Abs(tile.TX - ptx), Math.Abs(tile.TZ - ptz));
                if (d > evictTiles)
                {
                    if (tile.Ref != null) { capi.Render.DeleteMesh(tile.Ref); tile.Ref = null; }
                    tile.Dirty = false;  // don't rebuild while out of range
                }
                else if (d <= residentTiles && tile.Ref == null && !tile.Dirty)
                {
                    tile.Dirty = true;   // bring back into the working set
                }
            }
        }

        private void RebuildTile(TileEntry tile)
        {
            // Walk body chunks plus 1-chunk N/E/NE skirt. Skirt provides the
            // NE corner samples for cells whose SW corner sits on the body's
            // upper/right edge — preserves global-grid stitching across tile
            // boundaries.
            int bodyChunkX0 = tile.TX * TileSize;
            int bodyChunkX1 = bodyChunkX0 + TileSize;
            int bodyChunkZ0 = tile.TZ * TileSize;
            int bodyChunkZ1 = bodyChunkZ0 + TileSize;

            var verts   = new List<float>(TileSize * TileSize * N * N * 3);
            var colors  = new List<byte>(TileSize * TileSize * N * N * 4);
            var vertexAt = new Dictionary<(int gx, int gz), int>();
            int tileMinY = int.MaxValue, tileMaxY = int.MinValue;

            for (int cx = bodyChunkX0; cx <= bodyChunkX1; cx++)
            {
                for (int cz = bodyChunkZ0; cz <= bodyChunkZ1; cz++)
                {
                    if (!store.TryGet(cx, cz, out var summary)) continue;

                    int chunkFallback = ComputeChunkFallback(summary);
                    for (int sz = 0; sz < N; sz++)
                    {
                        int worldZ = cz * 32 + InChunkBase + sz * InChunkStep;
                        int gz = cz * N + sz;
                        for (int sx = 0; sx < N; sx++)
                        {
                            int s = sz * N + sx;
                            int worldX = cx * 32 + InChunkBase + sx * InChunkStep;
                            int gx = cx * N + sx;
                            int y = summary.Heights[s] < HeightCap ? summary.Heights[s] : chunkFallback;
                            int blockId = summary.SurfaceBlockIds[s];
                            if (y < tileMinY) tileMinY = y;
                            if (y > tileMaxY) tileMaxY = y;

                            int idx = verts.Count / 3;
                            verts.Add((float)(worldX - originX));
                            verts.Add(y);
                            verts.Add((float)(worldZ - originZ));

                            ColorFor(blockId, out byte r, out byte g, out byte b);
                            colors.Add(r); colors.Add(g); colors.Add(b); colors.Add(255);

                            vertexAt[(gx, gz)] = idx;
                        }
                    }
                }
            }

            // Cells whose SW corner (gx, gz) maps to a body chunk emit
            // triangles. Skirt-only cells (SW corner in the skirt chunks)
            // belong to the next-door tile and are skipped here.
            int bodyGx0 = bodyChunkX0 * N;
            int bodyGx1 = bodyChunkX1 * N;
            int bodyGz0 = bodyChunkZ0 * N;
            int bodyGz1 = bodyChunkZ1 * N;

            var indices = new List<int>(vertexAt.Count * 6);
            foreach (var (key, i00) in vertexAt)
            {
                var (gx, gz) = key;
                if (gx < bodyGx0 || gx >= bodyGx1 || gz < bodyGz0 || gz >= bodyGz1) continue;
                if (!vertexAt.TryGetValue((gx + 1, gz),     out int i10)) continue;
                if (!vertexAt.TryGetValue((gx,     gz + 1), out int i01)) continue;
                if (!vertexAt.TryGetValue((gx + 1, gz + 1), out int i11)) continue;
                indices.Add(i00); indices.Add(i10); indices.Add(i01);
                indices.Add(i10); indices.Add(i11); indices.Add(i01);
            }

            if (vertexAt.Count == 0 || indices.Count == 0)
            {
                if (tile.Ref != null) { capi.Render.DeleteMesh(tile.Ref); tile.Ref = null; }
                tile.Dirty = false;
                return;
            }

            int vertCount = verts.Count / 3;
            var mesh = new MeshData(vertCount, indices.Count, withNormals: false, withUv: false, withRgba: true, withFlags: false)
            {
                xyz = verts.ToArray(),
                Rgba = colors.ToArray(),
                Indices = indices.ToArray(),
                VerticesCount = vertCount,
                IndicesCount = indices.Count,
            };

            tile.MinY = tileMinY;
            tile.MaxY = tileMaxY;

            if (tile.Ref != null) capi.Render.DeleteMesh(tile.Ref);
            tile.Ref = capi.Render.UploadMesh(mesh);
            tile.Dirty = false;
        }

        private int ComputeChunkFallback(LodSummary summary)
        {
            int valid = 0, sum = 0;
            for (int s = 0; s < N * N; s++)
            {
                if (summary.Heights[s] < HeightCap) { valid++; sum += summary.Heights[s]; }
            }
            return valid > 0 ? sum / valid : 128;
        }

        public void Dispose()
        {
            foreach (var tile in tiles.Values)
            {
                if (tile.Ref != null) { capi.Render.DeleteMesh(tile.Ref); tile.Ref = null; }
            }
            tiles.Clear();
            shaderProg?.Dispose();
            shaderProg = null;
        }

        /// <summary>
        /// Maps a block id to an approximate surface color via the block's
        /// EnumBlockMaterial. Crude but covers the common cases.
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

// Driven per-frame from the player's server-approved view distance so the
// LOD turns opaque right where real chunks stop, instead of a fixed radius
// that leaves a dead band in the medium distance. See incident-01 doc.
uniform float nearCutoff;
uniform float fadeBand;

void main() {
    if (vCameraDist < nearCutoff) discard;
    float alpha = smoothstep(nearCutoff, nearCutoff + fadeBand, vCameraDist) * vColor.a;
    outColor = vec4(vColor.rgb, alpha);
}
";
    }
}
