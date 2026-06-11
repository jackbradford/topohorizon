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

        public static MeshData BuildMesh(LodColumnGrid grid, double originX, double originZ, Func<int, int> colorOf, LodNeighbors neighbors, LodNeighborsAssumeCovered assumeCovered, Func<int, bool> isLiquid = null, float slopeShade = 0f)
        {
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
                    float topSlope = 1.0f;
                    if (slopeShade > 0f)
                    {
                        int h  = SurfaceTopY(grid, cx, cz);
                        int hW = SurfaceTopY(grid, cx > 0     ? cx - 1 : cx, cz);
                        int hE = SurfaceTopY(grid, cx < N - 1 ? cx + 1 : cx, cz);
                        int hN = SurfaceTopY(grid, cx, cz > 0     ? cz - 1 : cz);
                        int hS = SurfaceTopY(grid, cx, cz < N - 1 ? cz + 1 : cz);
                        // Empty (no segments) neighbour -> treat as same height (flat).
                        if (hW == int.MinValue) hW = h;
                        if (hE == int.MinValue) hE = h;
                        if (hN == int.MinValue) hN = h;
                        if (hS == int.MinValue) hS = h;
                        if (h != int.MinValue)
                        {
                            // Central-difference gradient (blocks of height per block
                            // of horizontal run). step = the column's block pitch.
                            float dhx = (hE - hW) / (2.0f * step);
                            float dhz = (hS - hN) / (2.0f * step);
                            // Heightfield normal = normalize(-dhx, 1, -dhz).
                            float nx = -dhx, ny = 1.0f, nz = -dhz;
                            float inv = 1.0f / (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);
                            float lambert = (nx * SunX + ny * SunY + nz * SunZ) * inv;
                            if (lambert < 0f) lambert = 0f;
                            // Normalise so flat ground (lambert == SunY) maps to 1.0.
                            float rel = lambert / SunY;
                            if (rel < SlopeMin) rel = SlopeMin;
                            else if (rel > SlopeMax) rel = SlopeMax;
                            topSlope = 1.0f + (rel - 1.0f) * slopeShade;
                        }
                    }

                    int colWX = gox + cx * step;
                    int colWZ = goz + cz * step;
                    float x0 = (float)(colWX - originX);
                    float x1 = x0 + step;
                    float z0 = (float)(colWZ - originZ);
                    float z1 = z0 + step;

                    for (int i = 0; i < segs.Length; i++)
                    {
                        var s = segs[i];
                        int b = s.BottomY;
                        int t = s.TopY;
                        float bf = b, tf = t;
                        int rgb = colorOf(s.BlockId);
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

                        // bottom — occluded by an adjacent segment directly below
                        if (!(i > 0 && segs[i - 1].TopY == b))
                            AddQuad(verts, cols, flags, idx, x0, bf, z0, x1, bf, z0, x1, bf, z1, x0, bf, z1, Shade(rgb, ShBottom), lightFaceBot);
                        // top — occluded by an adjacent segment directly above
                        if (!(i < segs.Length - 1 && segs[i + 1].BottomY == t))
                            AddQuad(verts, cols, flags, idx, x0, tf, z0, x1, tf, z0, x1, tf, z1, x0, tf, z1, Shade(rgb, ShTop * topSlope), lightFaceTop);

                        // sides — in-grid for interior columns, the corresponding
                        // cardinal-neighbor grid for edge columns. SolidInRect
                        // handles cross-detail lookups uniformly. When the
                        // edge-column neighbor is null, default to "not
                        // covered" (emit), unless assumeCovered overrides
                        // (e.g., the missing neighbor is inside the real-
                        // chunks disc where the renderer trusts real chunks
                        // to render the seam-facing geometry).
                        var westG = cx > 0 ? grid : neighbors.West;
                        if (!(westG == null ? assumeCovered.West : SolidInRect(westG, colWX - 1, colWX, colWZ, colWZ + step, b, t)))
                            AddQuad(verts, cols, flags, idx, x0, bf, z0, x0, bf, z1, x0, tf, z1, x0, tf, z0, Shade(rgb, ShEW), lightFaceEW); // west
                        var eastG = cx < N - 1 ? grid : neighbors.East;
                        if (!(eastG == null ? assumeCovered.East : SolidInRect(eastG, colWX + step, colWX + step + 1, colWZ, colWZ + step, b, t)))
                            AddQuad(verts, cols, flags, idx, x1, bf, z0, x1, bf, z1, x1, tf, z1, x1, tf, z0, Shade(rgb, ShEW), lightFaceEW); // east
                        var northG = cz > 0 ? grid : neighbors.North;
                        if (!(northG == null ? assumeCovered.North : SolidInRect(northG, colWX, colWX + step, colWZ - 1, colWZ, b, t)))
                            AddQuad(verts, cols, flags, idx, x0, bf, z0, x1, bf, z0, x1, tf, z0, x0, tf, z0, Shade(rgb, ShNS), lightFaceNS); // north
                        var southG = cz < N - 1 ? grid : neighbors.South;
                        if (!(southG == null ? assumeCovered.South : SolidInRect(southG, colWX, colWX + step, colWZ + step, colWZ + step + 1, b, t)))
                            AddQuad(verts, cols, flags, idx, x0, bf, z1, x1, bf, z1, x1, tf, z1, x0, tf, z1, Shade(rgb, ShNS), lightFaceNS); // south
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

        private static int Shade(int rgb, float f)
        {
            int r = Math.Min(255, (int)(((rgb >> 16) & 0xFF) * f));
            int g = Math.Min(255, (int)(((rgb >> 8) & 0xFF) * f));
            int b = Math.Min(255, (int)((rgb & 0xFF) * f));
            return (r << 16) | (g << 8) | b;
        }
    }
}
