using System;
using System.Collections.Generic;
using Vintagestory.API.Client;

namespace TopoHorizon
{
    /// <summary>Cardinal-direction neighbor grids for cross-chunk seam stitching (M2.6a).</summary>
    public struct LodNeighbors
    {
        public LodColumnGrid West, East, North, South;
    }

    /// <summary>
    /// Per-direction override: when the corresponding neighbor in
    /// <see cref="LodNeighbors"/> is null, the mesher defaults to emitting
    /// the seam face (conservative — show the wall when we don't know what's
    /// on the other side). Set the matching field here to true to override
    /// that to "assume covered" instead (cull the wall). Used by the
    /// renderer for chunks at the LOD ring inner edge whose missing
    /// neighbors are inside the real-chunks disc, where real chunks render
    /// the seam-facing geometry and the LOD wall would just z-fight or
    /// poke through.
    /// </summary>
    public struct LodNeighborsAssumeCovered
    {
        public bool West, East, North, South;
    }

    /// <summary>
    /// M2.3: turns a <see cref="LodColumnGrid"/> into a cuboid mesh — the
    /// first DH-faithful (blocky, overhang-capable) geometry. Each segment is a
    /// box; hidden faces are culled:
    /// - top/bottom faces against the adjacent segment in the same column,
    /// - the 4 side faces against the neighbor column (emitted unless the
    ///   neighbor is solid across the whole [BottomY, TopY) range).
    /// Faces carry a flat directional-shaded color (top brightest) so the
    /// blocky form reads without normals. Vertices are origin-relative (fp32).
    /// Color comes from a caller-supplied blockId→packed-RGB function (the M1
    /// material palette, resolved client-side).
    ///
    /// **M2.6a — cross-chunk seam stitching.** The 4 cardinal neighbor grids
    /// (in <see cref="LodNeighbors"/>) are consulted when culling edge-column
    /// side faces. Without this, every chunk emits the full ring of side faces
    /// at its boundary, producing both z-fight against the neighbor's faces and
    /// visible seams where detail levels meet. The cross-grid coverage check
    /// is cross-detail-aware: a fine column culls its face only if **every**
    /// neighbor column whose footprint covers the face is solid across
    /// [BottomY, TopY); a coarse column culls its face only if **every** finer
    /// neighbor column whose footprint covers the face is solid. Conservative
    /// either way — if data is missing we emit (no false hide).
    /// </summary>
    public static class LodColumnMesher
    {
        // R1: softened from .45/.80/.65 — the old top-vs-side contrast turned every
        // LOD slope into a harsh light/dark "fishnet". Gentler factors keep enough
        // directional relief to read form without the net.
        private const float ShTop = 1.00f, ShBottom = 0.70f, ShNS = 0.92f, ShEW = 0.86f;

        public static MeshData BuildMesh(LodColumnGrid grid, double originX, double originZ, Func<int, int> colorOf)
            => BuildMesh(grid, originX, originZ, colorOf, default, default);

        public static MeshData BuildMesh(LodColumnGrid grid, double originX, double originZ, Func<int, int> colorOf, LodNeighbors neighbors)
            => BuildMesh(grid, originX, originZ, colorOf, neighbors, default);

        // Hillshade sun direction (NW azimuth, ~50 deg elevation), normalized.
        // North is -Z, west is -X. A surface normal facing this gets brightened;
        // facing away gets darkened. Flat ground's normal is (0,1,0), so flat
        // shading == SunDir.y (SunY) — we normalize against that so flats stay 1.0.
        private const float SunX = -0.455f, SunY = 0.766f, SunZ = -0.455f;
        // Clamp the per-column slope multiplier so a cliff can't blow out / crush.
        private const float SlopeMin = 0.55f, SlopeMax = 1.35f;

        public static MeshData BuildMesh(LodColumnGrid grid, double originX, double originZ, Func<int, int> colorOf, LodNeighbors neighbors, LodNeighborsAssumeCovered assumeCovered, Func<int, bool> isLiquid = null, float slopeShade = 0f, bool heightMesh = false, float ambientOcclusion = 0f, float fractionalHeight = 0f, Func<int, bool> isSoilSurface = null, int flattenSidesLevel = 99)
        {
            // R19 terrain-look prototype: a continuous triangulated surface instead
            // of the cuboid staircase (see BuildHeightMesh). Replaces tops AND sides.
            if (heightMesh)
                return BuildHeightMesh(grid, originX, originZ, colorOf, neighbors, isLiquid, slopeShade);

            var verts = new List<float>(4096);
            var cols = new List<byte>(4096);
            var flags = new List<int>(4096);  // M2.6b: per-vertex packed sky+block light
            var idx = new List<int>(6144);

            int N = grid.ColumnsPerEdge;
            int step = grid.BlockStep;
            int gox = grid.OriginBlockX, goz = grid.OriginBlockZ;

            for (int cz = 0; cz < N; cz++)
            {
                for (int cx = 0; cx < N; cx++)
                {
                    var segs = grid.Column(cx, cz);
                    if (segs.Length == 0) continue;

                    // Tag the whole column (bit 12) when its topmost block is a
                    // liquid — i.e. a water cell. The shader uses this to cull LOD
                    // water (surface + lakebed below) where real water covers it,
                    // independent of elevation (sea-level vs an upland lake/river).
                    int waterBit = (isLiquid != null && isLiquid(segs[segs.Length - 1].BlockId)) ? (1 << 12) : 0;

                    // R18 terrain-look: per-column hillshade. The LOD's top quads are
                    // all horizontal, so without this a sloped staircase reads as flat
                    // as level ground. Derive a fake surface normal from the column's
                    // neighbour surface heights and shade it by the sun direction,
                    // normalised so flat ground (normal up) stays at 1.0. Applied to
                    // top faces only (sides already carry directional relief). In-grid
                    // neighbours only; at the grid border we clamp to this column's own
                    // height (zero local gradient) -- a 1-column flat seam per node, a
                    // follow-up can read the neighbour grids for cross-node slope.
                    // R36 dynamic hillshade: pack the column's surface normal into the
                    // surface top-face flags (8-bit signed nx,nz in bits 13-28; ny is
                    // reconstructed shader-side) and shade it LIVE against the real sun,
                    // instead of baking a fixed-NW Lambert into the colour here. Flat
                    // ground (nx=nz=0) is left at 1.0 by the shader. In-grid neighbours
                    // only; the grid border clamps to this column's own height (a
                    // 1-column flat seam per node). Strength is the shader's slopeShade
                    // uniform now (the mesher slopeShade arg is no longer baked in).
                    // R36 dynamic hillshade (SHELVED, default OFF): only pack the surface
                    // normal when the feature is enabled (slopeShade > 0) -- the wide
                    // least-squares slope below is ~20 height lookups/column, not worth
                    // paying while disabled. Re-enable via LodSlopeShade in config + restart.
                    int normalBits = 0;
                    if (slopeShade > 0f)
                    {
                        // LEAST-SQUARES macro slope over a wide 1D stencil per axis
                        // (fractional heights). A narrow finite difference flatlines on the
                        // integer cubic terraces (mostly-zero -> speckled, no hillshade);
                        // fitting a line through ~2R+1 columns recovers the smooth hillside
                        // grade and stays continuous between columns. Cross-node aware;
                        // off-grid samples fall back to this column (zero local slope).
                        const int R = 5;
                        float h0 = SurfaceHeightFracAt(grid, neighbors, cx, cz);
                        if (h0 != float.MinValue)
                        {
                            float sxh = 0f, szh = 0f, sd2 = 0f;
                            for (int d = -R; d <= R; d++)
                            {
                                if (d == 0) continue;
                                float hx = SurfaceHeightFracAt(grid, neighbors, cx + d, cz);
                                float hz = SurfaceHeightFracAt(grid, neighbors, cx, cz + d);
                                if (hx == float.MinValue) hx = h0;
                                if (hz == float.MinValue) hz = h0;
                                sxh += d * hx; szh += d * hz; sd2 += d * d;
                            }
                            // slope = sum(d*h)/sum(d*d) in height-per-column -> per-block /step
                            float dhx = (sd2 > 0f ? sxh / sd2 : 0f) / step;
                            float dhz = (sd2 > 0f ? szh / sd2 : 0f) / step;
                            float nx = -dhx, ny = 1.0f, nz = -dhz;
                            float inv = 1.0f / (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);
                            nx *= inv; nz *= inv;
                            int nxQ = Math.Clamp((int)MathF.Round(nx * 127f), -127, 127);
                            int nzQ = Math.Clamp((int)MathF.Round(nz * 127f), -127, 127);
                            normalBits = ((nxQ & 0xFF) << 13) | ((nzQ & 0xFF) << 21);
                        }
                    }

                    int colWX = gox + cx * step;
                    int colWZ = goz + cz * step;
                    float x0 = (float)(colWX - originX);
                    float x1 = x0 + step;
                    float z0 = (float)(colWZ - originZ);
                    float z1 = z0 + step;

                    // R20 terrain-look: ambient occlusion. This is what makes a
                    // blocky staircase READ as cubes rather than flat slabs -- the
                    // shaded crease where a cell meets a taller neighbour. Per-corner
                    // AO on the surface top face (standard voxel 3-neighbour rule:
                    // darker where the two edge neighbours and/or the diagonal are
                    // taller), plus a vertical darkening on riser faces (their base
                    // sits against lower terrain). Neighbour surface heights via
                    // SurfaceHeightAt (cross-node aware). aoStrength 0 = old flat look.
                    int surfTop = segs[segs.Length - 1].TopY;
                    // Drape (riser de-pepper): on non-rock (grass/soil/sand/plant)
                    // surfaces, paint the side (riser) faces with the surface block's
                    // colour instead of the exposed subsurface (dirt/stone) so distant
                    // slopes read as solid ground, not a grey/black/white pepper. Skipped
                    // for bare rock so real cliffs still show their layered cross-section.
                    var surfSeg = segs[segs.Length - 1];
                    // Distant levels (DetailLevel >= flattenSidesLevel): collapse the column
                    // to its SURFACE appearance so it reads as one uniform surface-coloured
                    // mass, not a stack of grey-shaded subsurface risers. Force the drape
                    // (even over rock -- sub-pixel at range) and render the sides like a TOP
                    // face: surface colour, top brightness (no side-shade), no AO, surface
                    // light. flattenSidesLevel 99 = off (near levels keep real riser detail).
                    bool flatten = grid.DetailLevel >= flattenSidesLevel;
                    bool drape = flatten || (isSoilSurface != null && isSoilSurface(surfSeg.BlockId));
                    int surfaceRgb = drape ? ColorOfSeg(surfSeg, colorOf) : 0;
                    float sideShEW = flatten ? ShTop : ShEW;
                    float sideShNS = flatten ? ShTop : ShNS;
                    int flatSideLight = flatten ? ((surfSeg.SkyLight & 0x1F) | ((surfSeg.BlockLight & 0x1F) << 5)) : 0;
                    float aoNW = 1f, aoNE = 1f, aoSE = 1f, aoSW = 1f, aoBot = 1f;
                    if (ambientOcclusion > 0f)
                    {
                        int hW  = SurfaceHeightAt(grid, neighbors, cx - 1, cz);
                        int hE  = SurfaceHeightAt(grid, neighbors, cx + 1, cz);
                        int hN  = SurfaceHeightAt(grid, neighbors, cx,     cz - 1);
                        int hS  = SurfaceHeightAt(grid, neighbors, cx,     cz + 1);
                        int hNW = SurfaceHeightAt(grid, neighbors, cx - 1, cz - 1);
                        int hNE = SurfaceHeightAt(grid, neighbors, cx + 1, cz - 1);
                        int hSW = SurfaceHeightAt(grid, neighbors, cx - 1, cz + 1);
                        int hSE = SurfaceHeightAt(grid, neighbors, cx + 1, cz + 1);
                        aoNW = AoCorner(surfTop, hW, hN, hNW, ambientOcclusion); // (x0,z0)
                        aoNE = AoCorner(surfTop, hE, hN, hNE, ambientOcclusion); // (x1,z0)
                        aoSE = AoCorner(surfTop, hE, hS, hSE, ambientOcclusion); // (x1,z1)
                        aoSW = AoCorner(surfTop, hW, hS, hSW, ambientOcclusion); // (x0,z1)
                        aoBot = 1.0f - ambientOcclusion * 0.5f;
                    }
                    float sideAoB = flatten ? 1f : aoBot;

                    for (int i = 0; i < segs.Length; i++)
                    {
                        var s = segs[i];
                        int b = s.BottomY;
                        int t = s.TopY;
                        float bf = b, tf = t;
                        // R24: fractional surface top (lerped by fractionalHeight) so
                        // near-tie cells don't disagree by a whole block -- reduces the
                        // distant height shimmer while keeping flat tops. Surface seg only.
                        if (fractionalHeight > 0f && s.TopFrac > 0 && i == segs.Length - 1)
                        {
                            float fracTop = (t - 1) + s.TopFrac / 255f;
                            tf = t + (fracTop - t) * fractionalHeight;
                        }
                        int rgb = ColorOfSeg(s, colorOf);
                        int sideRgb = drape ? surfaceRgb : rgb;   // risers use the surface colour when draping
                        // Pack the segment's captured light into the vertex
                        // flags attribute (5 bits sky, 5 bits block — matches
                        // VS's MaxLightLevel of 32). The fragment shader
                        // mixes these with the day-brightness uniform so
                        // distant terrain dims at night like real chunks.
                        int lightPacked = (s.SkyLight & 0x1F) | ((s.BlockLight & 0x1F) << 5);

                        // M2.8: pack 2-bit face type into bits 10-11 of the
                        // per-vertex flags so the shader can:
                        //   (a) apply distance-bias inversion to tops only;
                        //   (b) un-darken sides in flat debug mode by dividing
                        //       out the per-face shading factor exactly.
                        // Encoding: 0=bottom, 1=NS side, 2=EW side, 3=top.
                        int lightFaceBot = lightPacked | (0 << 10) | waterBit;
                        int lightFaceNS  = lightPacked | (1 << 10) | waterBit;
                        int lightFaceEW  = lightPacked | (2 << 10) | waterBit;
                        int lightFaceTop = lightPacked | (3 << 10) | waterBit;
                        // Distant flatten: sides borrow the SURFACE light so they don't darken
                        // with the subsurface's captured light (which reads as grey at range).
                        int sideLightEW = flatten ? (flatSideLight | (2 << 10) | waterBit) : lightFaceEW;
                        int sideLightNS = flatten ? (flatSideLight | (1 << 10) | waterBit) : lightFaceNS;

                        // bottom — occluded by an adjacent segment directly below
                        if (!(i > 0 && segs[i - 1].TopY == b))
                            AddQuad(verts, cols, flags, idx, x0, bf, z0, x1, bf, z0, x1, bf, z1, x0, bf, z1, Shade(rgb, ShBottom), lightFaceBot);
                        // top — occluded by an adjacent segment directly above. The
                        // surface (topmost) top face carries per-corner AO; interior
                        // overhang tops (rare) stay flat (ao 1.0).
                        if (!(i < segs.Length - 1 && segs[i + 1].BottomY == t))
                        {
                            bool isSurface = i == segs.Length - 1;
                            AddQuadAO(verts, cols, flags, idx, x0, tf, z0, x1, tf, z0, x1, tf, z1, x0, tf, z1, Shade(rgb, ShTop), isSurface ? (lightFaceTop | normalBits) : lightFaceTop,
                                isSurface ? aoNW : 1f, isSurface ? aoNE : 1f, isSurface ? aoSE : 1f, isSurface ? aoSW : 1f);
                        }

                        // sides — in-grid for interior columns, the corresponding
                        // cardinal-neighbor grid for edge columns. SolidInRect
                        // handles cross-detail lookups uniformly. When the
                        // edge-column neighbor is null, default to "not
                        // covered" (emit), unless assumeCovered overrides
                        // (e.g., the missing neighbor is inside the real-
                        // chunks disc where the renderer trusts real chunks
                        // to render the seam-facing geometry). Riser AO: bottom two
                        // verts darkened (aoBot), top two left bright.
                        var westG = cx > 0 ? grid : neighbors.West;
                        if (!(westG == null ? assumeCovered.West : SolidInRect(westG, colWX - 1, colWX, colWZ, colWZ + step, b, t)))
                            AddQuadAO(verts, cols, flags, idx, x0, bf, z0, x0, bf, z1, x0, tf, z1, x0, tf, z0, Shade(sideRgb, sideShEW), sideLightEW, sideAoB, sideAoB, 1f, 1f); // west
                        var eastG = cx < N - 1 ? grid : neighbors.East;
                        if (!(eastG == null ? assumeCovered.East : SolidInRect(eastG, colWX + step, colWX + step + 1, colWZ, colWZ + step, b, t)))
                            AddQuadAO(verts, cols, flags, idx, x1, bf, z0, x1, bf, z1, x1, tf, z1, x1, tf, z0, Shade(sideRgb, sideShEW), sideLightEW, sideAoB, sideAoB, 1f, 1f); // east
                        var northG = cz > 0 ? grid : neighbors.North;
                        if (!(northG == null ? assumeCovered.North : SolidInRect(northG, colWX, colWX + step, colWZ - 1, colWZ, b, t)))
                            AddQuadAO(verts, cols, flags, idx, x0, bf, z0, x1, bf, z0, x1, tf, z0, x0, tf, z0, Shade(sideRgb, sideShNS), sideLightNS, sideAoB, sideAoB, 1f, 1f); // north
                        var southG = cz < N - 1 ? grid : neighbors.South;
                        if (!(southG == null ? assumeCovered.South : SolidInRect(southG, colWX, colWX + step, colWZ + step, colWZ + step + 1, b, t)))
                            AddQuadAO(verts, cols, flags, idx, x0, bf, z1, x1, bf, z1, x1, tf, z1, x0, tf, z1, Shade(sideRgb, sideShNS), sideLightNS, sideAoB, sideAoB, 1f, 1f); // south
                    }
                }
            }

            int vc = verts.Count / 3;
            if (vc == 0) return null;
            return new MeshData(vc, idx.Count, withNormals: false, withUv: false, withRgba: true, withFlags: true)
            {
                xyz = verts.ToArray(),
                Rgba = cols.ToArray(),
                Flags = flags.ToArray(),
                Indices = idx.ToArray(),
                VerticesCount = vc,
                IndicesCount = idx.Count,
            };
        }

        // Surface height (world Y of the topmost segment's exclusive TopY) of the
        // column at (cx, cz). int.MinValue if the column is empty (all air). Used by
        // the R18 hillshade to estimate a local slope from neighbouring heights.
        private static int SurfaceTopY(LodColumnGrid g, int cx, int cz)
        {
            var segs = g.Column(cx, cz);
            return segs.Length == 0 ? int.MinValue : segs[segs.Length - 1].TopY;
        }

        // Surface height of the column at grid-column index (gx, gz), reading the
        // cardinal neighbour grid (mapped by world coordinate, so cross-detail
        // levels work) when the index is outside [0, N). int.MinValue when the
        // column is air, the neighbour is absent, or the index is diagonally out
        // (no cardinal neighbour covers a node corner). Used by the height-mesh to
        // share corner heights across node boundaries so the surface is crack-free.
        private static int SurfaceHeightAt(LodColumnGrid g, LodNeighbors nb, int gx, int gz)
        {
            int N = g.ColumnsPerEdge;
            if (gx >= 0 && gx < N && gz >= 0 && gz < N) return SurfaceTopY(g, gx, gz);

            LodColumnGrid ng = null;
            if (gx < 0 && gz >= 0 && gz < N) ng = nb.West;
            else if (gx >= N && gz >= 0 && gz < N) ng = nb.East;
            else if (gz < 0 && gx >= 0 && gx < N) ng = nb.North;
            else if (gz >= N && gx >= 0 && gx < N) ng = nb.South;
            if (ng == null) return int.MinValue; // diagonal or missing neighbour

            int worldX = g.OriginBlockX + gx * g.BlockStep;
            int worldZ = g.OriginBlockZ + gz * g.BlockStep;
            int ncx = (worldX - ng.OriginBlockX) / ng.BlockStep;
            int ncz = (worldZ - ng.OriginBlockZ) / ng.BlockStep;
            if (ncx < 0 || ncx >= ng.ColumnsPerEdge || ncz < 0 || ncz >= ng.ColumnsPerEdge)
                return int.MinValue;
            return SurfaceTopY(ng, ncx, ncz);
        }

        // Like SurfaceHeightAt but returns the FRACTIONAL surface height (TopFrac
        // sub-block), as a float, cross-node aware. Used by the R36 hillshade normal:
        // differencing fractional heights over a wide stencil de-terraces the integer
        // cubic surface so gentle hillsides get a continuous slope. float.MinValue = no
        // column (diagonal/missing neighbour).
        private static float SurfaceHeightFracAt(LodColumnGrid g, LodNeighbors nb, int gx, int gz)
        {
            int N = g.ColumnsPerEdge;
            LodColumnGrid grid = g; int lx = gx, lz = gz;
            if (!(gx >= 0 && gx < N && gz >= 0 && gz < N))
            {
                LodColumnGrid ng = null;
                if (gx < 0 && gz >= 0 && gz < N) ng = nb.West;
                else if (gx >= N && gz >= 0 && gz < N) ng = nb.East;
                else if (gz < 0 && gx >= 0 && gx < N) ng = nb.North;
                else if (gz >= N && gx >= 0 && gx < N) ng = nb.South;
                if (ng == null) return float.MinValue;
                int worldX = g.OriginBlockX + gx * g.BlockStep;
                int worldZ = g.OriginBlockZ + gz * g.BlockStep;
                int ncx = (worldX - ng.OriginBlockX) / ng.BlockStep;
                int ncz = (worldZ - ng.OriginBlockZ) / ng.BlockStep;
                if (ncx < 0 || ncx >= ng.ColumnsPerEdge || ncz < 0 || ncz >= ng.ColumnsPerEdge)
                    return float.MinValue;
                grid = ng; lx = ncx; lz = ncz;
            }
            var segs = grid.Column(lx, lz);
            if (segs.Length == 0) return float.MinValue;
            var s = segs[segs.Length - 1];
            return s.TopFrac > 0 ? (s.TopY - 1) + s.TopFrac / 255f : s.TopY;
        }

        // R19 terrain-look prototype: render the LOD surface as a continuous
        // triangulated height-mesh instead of the cuboid flat-top + vertical-riser
        // staircase. Corner heights are SHARED between neighbouring columns (the
        // mean of the up-to-4 columns meeting at each lattice corner, reading the
        // cardinal neighbour grids at node edges), so the surface is crack-free and
        // a slope renders as an actual incline -- the fix for the "flat vertical
        // faces" the staircase produced (a cliff becomes a steep ramp, not a wall).
        // Per-vertex normals come from the SMOOTHED corner-height field (not the
        // quantised column heights -- the R18 mistake), giving clean Gouraud slope
        // shading. Uses the existing integer heights, so NO pyramid rebuild.
        // Prototype limitations, all deferred: no outer skirt (possible
        // under-see-through at a grazing angle along the region boundary); colour is
        // still per-column (block-id mode -- area-averaged albedo is the later,
        // rebuild-gated change); node CORNER lattice points (diagonal neighbours,
        // absent from LodNeighbors) clamp to in-node data.
        private static MeshData BuildHeightMesh(LodColumnGrid grid, double originX, double originZ, Func<int, int> colorOf, LodNeighbors neighbors, Func<int, bool> isLiquid, float slopeShade)
        {
            int N = grid.ColumnsPerEdge;
            int step = grid.BlockStep;
            int gox = grid.OriginBlockX, goz = grid.OriginBlockZ;

            // Corner heights for lattice points i,j in [-1 .. N+1] (the surface uses
            // [0..N]; the normal central-difference needs one extra ring). cH/cV are
            // indexed [cj*M + ci] with ci = i+1, cj = j+1.
            int M = N + 3;
            var cH = new float[M * M];
            var cV = new bool[M * M];
            for (int cj = 0; cj < M; cj++)
            {
                int j = cj - 1;
                for (int ci = 0; ci < M; ci++)
                {
                    int i = ci - 1;
                    int sum = 0, cnt = 0, h;
                    h = SurfaceHeightAt(grid, neighbors, i - 1, j - 1); if (h != int.MinValue) { sum += h; cnt++; }
                    h = SurfaceHeightAt(grid, neighbors, i,     j - 1); if (h != int.MinValue) { sum += h; cnt++; }
                    h = SurfaceHeightAt(grid, neighbors, i - 1, j    ); if (h != int.MinValue) { sum += h; cnt++; }
                    h = SurfaceHeightAt(grid, neighbors, i,     j    ); if (h != int.MinValue) { sum += h; cnt++; }
                    if (cnt > 0) { cH[cj * M + ci] = (float)sum / cnt; cV[cj * M + ci] = true; }
                }
            }

            var verts = new List<float>(4096);
            var cols = new List<byte>(4096);
            var flags = new List<int>(4096);
            var idx = new List<int>(6144);
            float inv2step = 1.0f / (2.0f * step);

            for (int cz = 0; cz < N; cz++)
            {
                for (int cx = 0; cx < N; cx++)
                {
                    var segs = grid.Column(cx, cz);
                    if (segs.Length == 0) continue;
                    var top = segs[segs.Length - 1];
                    int rgb = ColorOfSeg(top, colorOf);
                    int lightPacked = (top.SkyLight & 0x1F) | ((top.BlockLight & 0x1F) << 5);
                    int waterBit = (isLiquid != null && isLiquid(top.BlockId)) ? (1 << 12) : 0;
                    int light = lightPacked | (3 << 10) | waterBit; // face-type 3 = top

                    float x0 = (float)(gox + cx * step - originX);
                    float x1 = x0 + step;
                    float z0 = (float)(goz + cz * step - originZ);
                    float z1 = z0 + step;

                    // Quad over this column's footprint, winding to match the cuboid
                    // top face (upward-facing, not back-culled).
                    int baseIdx = verts.Count / 3;
                    EmitCorner(verts, cols, flags, cH, cV, M, cx,     cz,     x0, z0, rgb, light, inv2step, slopeShade);
                    EmitCorner(verts, cols, flags, cH, cV, M, cx + 1, cz,     x1, z0, rgb, light, inv2step, slopeShade);
                    EmitCorner(verts, cols, flags, cH, cV, M, cx + 1, cz + 1, x1, z1, rgb, light, inv2step, slopeShade);
                    EmitCorner(verts, cols, flags, cH, cV, M, cx,     cz + 1, x0, z1, rgb, light, inv2step, slopeShade);
                    idx.Add(baseIdx); idx.Add(baseIdx + 1); idx.Add(baseIdx + 2);
                    idx.Add(baseIdx); idx.Add(baseIdx + 2); idx.Add(baseIdx + 3);
                }
            }

            int vc = verts.Count / 3;
            if (vc == 0) return null;
            return new MeshData(vc, idx.Count, withNormals: false, withUv: false, withRgba: true, withFlags: true)
            {
                xyz = verts.ToArray(),
                Rgba = cols.ToArray(),
                Flags = flags.ToArray(),
                Indices = idx.ToArray(),
                VerticesCount = vc,
                IndicesCount = idx.Count,
            };
        }

        // Emit one height-mesh vertex at lattice corner (li, lj), world-relative XZ
        // (rx, rz). Height and a smooth normal come from the precomputed corner-height
        // field; the normal drives slope shading baked into the vertex colour (so the
        // shared LOD shader is unchanged -- still no geometric normals on the wire).
        private static void EmitCorner(List<float> verts, List<byte> cols, List<int> flags,
            float[] cH, bool[] cV, int M, int li, int lj, float rx, float rz, int rgb, int light, float inv2step, float slopeShade)
        {
            int ci = li + 1, cj = lj + 1;
            float y = cH[cj * M + ci];
            // Central-difference normal from the smoothed field; clamp to this
            // corner's height where a neighbour corner is missing (zero local slope).
            float hL = cV[cj * M + (ci - 1)] ? cH[cj * M + (ci - 1)] : y;
            float hR = cV[cj * M + (ci + 1)] ? cH[cj * M + (ci + 1)] : y;
            float hD = cV[(cj - 1) * M + ci] ? cH[(cj - 1) * M + ci] : y;
            float hU = cV[(cj + 1) * M + ci] ? cH[(cj + 1) * M + ci] : y;
            float nx = -(hR - hL) * inv2step;
            float nz = -(hU - hD) * inv2step;
            float ny = 1.0f;
            float invn = 1.0f / (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);
            float lambert = (nx * SunX + ny * SunY + nz * SunZ) * invn;
            if (lambert < 0f) lambert = 0f;
            float rel = lambert / SunY;          // flat ground -> 1.0
            if (rel < SlopeMin) rel = SlopeMin;
            else if (rel > SlopeMax) rel = SlopeMax;
            float factor = 1.0f + (rel - 1.0f) * slopeShade;
            int shaded = Shade(rgb, ShTop * factor);
            verts.Add(rx); verts.Add(y); verts.Add(rz);
            cols.Add((byte)((shaded >> 16) & 0xFF));
            cols.Add((byte)((shaded >> 8) & 0xFF));
            cols.Add((byte)(shaded & 0xFF));
            cols.Add(255);
            flags.Add(light);
        }

        // True if every column of `g` whose horizontal footprint intersects
        // [x_lo, x_hi) × [z_lo, z_hi) is solid across world Y [b, t). Null
        // grid, rect outside grid, or any uncovered column → false (emit
        // face). Used for both in-grid (g == grid) and cross-grid (cardinal
        // neighbor) coverage; handles cross-detail levels by querying every
        // overlapping column.
        private static bool SolidInRect(LodColumnGrid g, int x_lo, int x_hi, int z_lo, int z_hi, int b, int t)
        {
            if (g == null) return false;
            int s = g.BlockStep, ox = g.OriginBlockX, oz = g.OriginBlockZ, N = g.ColumnsPerEdge;
            int xLoIn = x_lo - ox, xHiIn = x_hi - 1 - ox;
            int zLoIn = z_lo - oz, zHiIn = z_hi - 1 - oz;
            if (xHiIn < 0 || zHiIn < 0) return false;
            int gridSpan = N * s;
            if (xLoIn >= gridSpan || zLoIn >= gridSpan) return false;
            int ncx0 = Math.Max(0, xLoIn / s);
            int ncx1 = Math.Min(N - 1, xHiIn / s);
            int ncz0 = Math.Max(0, zLoIn / s);
            int ncz1 = Math.Min(N - 1, zHiIn / s);
            if (ncx1 < ncx0 || ncz1 < ncz0) return false;
            for (int ncz = ncz0; ncz <= ncz1; ncz++)
                for (int ncx = ncx0; ncx <= ncx1; ncx++)
                    if (!ColumnCoversRange(g, ncx, ncz, b, t)) return false;
            return true;
        }

        // True if the column at (ncx, ncz) in `g` is solid across world Y [b, t).
        private static bool ColumnCoversRange(LodColumnGrid g, int ncx, int ncz, int b, int t)
        {
            var segs = g.Column(ncx, ncz);
            int y = b;
            for (int i = 0; i < segs.Length; i++)
            {
                var s = segs[i];
                if (s.TopY <= y) continue;       // below our range
                if (s.BottomY > y) return false; // air gap at y
                y = s.TopY;
                if (y >= t) return true;
            }
            return y >= t;
        }

        private static void AddQuad(
            List<float> v, List<byte> c, List<int> f, List<int> idx,
            float ax, float ay, float az, float bx, float by, float bz,
            float cx, float cy, float cz, float dx, float dy, float dz, int rgb, int light)
        {
            int baseIdx = v.Count / 3;
            byte r = (byte)((rgb >> 16) & 0xFF), g = (byte)((rgb >> 8) & 0xFF), bl = (byte)(rgb & 0xFF);
            void P(float x, float y, float z)
            {
                v.Add(x); v.Add(y); v.Add(z);
                c.Add(r); c.Add(g); c.Add(bl); c.Add(255);
                f.Add(light);
            }
            P(ax, ay, az); P(bx, by, bz); P(cx, cy, cz); P(dx, dy, dz);
            idx.Add(baseIdx); idx.Add(baseIdx + 1); idx.Add(baseIdx + 2);
            idx.Add(baseIdx); idx.Add(baseIdx + 2); idx.Add(baseIdx + 3);
        }

        // Standard voxel ambient-occlusion for one top-face corner. A neighbour
        // whose surface is strictly taller than this face occludes ambient light at
        // the corner. Both edge neighbours taller => fully dark (level 0); otherwise
        // level = 3 - (occluding neighbours). Returns a brightness multiplier in
        // [1 - strength, 1]. int.MinValue heights (air/missing) never occlude.
        private static float AoCorner(int top, int hSide1, int hSide2, int hDiag, float strength)
        {
            bool o1 = hSide1 > top, o2 = hSide2 > top, od = hDiag > top;
            int level = (o1 && o2) ? 0 : 3 - ((o1 ? 1 : 0) + (o2 ? 1 : 0) + (od ? 1 : 0));
            return 1.0f - strength * ((3 - level) / 3.0f);
        }

        // Like AddQuad, but applies a per-vertex AO brightness multiplier (the quad's
        // base rgb is already face-shaded; AO darkens each corner). ao all 1.0 ==
        // AddQuad output exactly, so the AO-off path is unchanged.
        private static void AddQuadAO(
            List<float> v, List<byte> c, List<int> f, List<int> idx,
            float ax, float ay, float az, float bx, float by, float bz,
            float cx, float cy, float cz, float dx, float dy, float dz,
            int rgb, int light, float ao0, float ao1, float ao2, float ao3)
        {
            int baseIdx = v.Count / 3;
            void P(float x, float y, float z, float ao)
            {
                int s = Shade(rgb, ao);
                v.Add(x); v.Add(y); v.Add(z);
                c.Add((byte)((s >> 16) & 0xFF)); c.Add((byte)((s >> 8) & 0xFF)); c.Add((byte)(s & 0xFF)); c.Add(255);
                f.Add(light);
            }
            P(ax, ay, az, ao0); P(bx, by, bz, ao1); P(cx, cy, cz, ao2); P(dx, dy, dz, ao3);
            idx.Add(baseIdx); idx.Add(baseIdx + 1); idx.Add(baseIdx + 2);
            idx.Add(baseIdx); idx.Add(baseIdx + 2); idx.Add(baseIdx + 3);
        }

        // R24: a segment's surface colour. Folded levels carry a 2nd block id + weight
        // (the anti-aliased blend); the client resolves BOTH from its own colour table
        // and mixes them, so distant material speckle (the fold's mode flips) smooths
        // out -- and water override / climate tint still apply since colours stay
        // client-resolved. Level-0 / pre-R24 segments (MixWeight 0) = the pure colour.
        private static int ColorOfSeg(in LodSegment s, Func<int, int> colorOf)
        {
            int c1 = colorOf(s.BlockId);
            int w = s.MixWeight;
            if (w == 0) return c1;
            int c2 = colorOf(s.BlockId2);
            int iw = 255 - w;
            int r = (((c1 >> 16) & 0xFF) * iw + ((c2 >> 16) & 0xFF) * w) / 255;
            int g = (((c1 >> 8) & 0xFF) * iw + ((c2 >> 8) & 0xFF) * w) / 255;
            int bl = ((c1 & 0xFF) * iw + (c2 & 0xFF) * w) / 255;
            return (r << 16) | (g << 8) | bl;
        }

        private static int Shade(int rgb, float f)
        {
            int r = Math.Min(255, (int)(((rgb >> 16) & 0xFF) * f));
            int g = Math.Min(255, (int)(((rgb >> 8) & 0xFF) * f));
            int b = Math.Min(255, (int)((rgb & 0xFF) * f));
            return (r << 16) | (g << 8) | b;
        }
    }
}
