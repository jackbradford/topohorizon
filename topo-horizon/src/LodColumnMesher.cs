using System;
using System.Collections.Generic;
using Vintagestory.API.Client;

namespace TopoHorizon
{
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
    /// </summary>
    public static class LodColumnMesher
    {
        private const float ShTop = 1.00f, ShBottom = 0.45f, ShNS = 0.80f, ShEW = 0.65f;

        public static MeshData BuildMesh(LodColumnGrid grid, double originX, double originZ, Func<int, int> colorOf)
        {
            var verts = new List<float>(4096);
            var cols = new List<byte>(4096);
            var idx = new List<int>(6144);

            int N = grid.ColumnsPerEdge;
            int step = grid.BlockStep;

            for (int cz = 0; cz < N; cz++)
            {
                for (int cx = 0; cx < N; cx++)
                {
                    var segs = grid.Column(cx, cz);
                    if (segs.Length == 0) continue;

                    float x0 = (float)(grid.ColumnWorldX(cx) - originX);
                    float x1 = x0 + step;
                    float z0 = (float)(grid.ColumnWorldZ(cz) - originZ);
                    float z1 = z0 + step;

                    for (int i = 0; i < segs.Length; i++)
                    {
                        var s = segs[i];
                        float b = s.BottomY;
                        float t = s.TopY;
                        int rgb = colorOf(s.BlockId);

                        // bottom — occluded by an adjacent segment directly below
                        if (!(i > 0 && segs[i - 1].TopY == s.BottomY))
                            AddQuad(verts, cols, idx, x0, b, z0, x1, b, z0, x1, b, z1, x0, b, z1, Shade(rgb, ShBottom));
                        // top — occluded by an adjacent segment directly above
                        if (!(i < segs.Length - 1 && segs[i + 1].BottomY == s.TopY))
                            AddQuad(verts, cols, idx, x0, t, z0, x1, t, z0, x1, t, z1, x0, t, z1, Shade(rgb, ShTop));

                        // sides — emitted unless the neighbor column is solid over [b, t)
                        if (!NeighborCovers(grid, cx - 1, cz, s.BottomY, s.TopY))
                            AddQuad(verts, cols, idx, x0, b, z0, x0, b, z1, x0, t, z1, x0, t, z0, Shade(rgb, ShEW)); // west
                        if (!NeighborCovers(grid, cx + 1, cz, s.BottomY, s.TopY))
                            AddQuad(verts, cols, idx, x1, b, z0, x1, b, z1, x1, t, z1, x1, t, z0, Shade(rgb, ShEW)); // east
                        if (!NeighborCovers(grid, cx, cz - 1, s.BottomY, s.TopY))
                            AddQuad(verts, cols, idx, x0, b, z0, x1, b, z0, x1, t, z0, x0, t, z0, Shade(rgb, ShNS)); // north
                        if (!NeighborCovers(grid, cx, cz + 1, s.BottomY, s.TopY))
                            AddQuad(verts, cols, idx, x0, b, z1, x1, b, z1, x1, t, z1, x0, t, z1, Shade(rgb, ShNS)); // south
                    }
                }
            }

            int vc = verts.Count / 3;
            if (vc == 0) return null;
            return new MeshData(vc, idx.Count, withNormals: false, withUv: false, withRgba: true, withFlags: false)
            {
                xyz = verts.ToArray(),
                Rgba = cols.ToArray(),
                Indices = idx.ToArray(),
                VerticesCount = vc,
                IndicesCount = idx.Count,
            };
        }

        // True if the neighbor column is solid across the entire [b, t) range
        // (so the shared face is hidden). Out-of-grid neighbors return false so
        // we conservatively emit the edge face (the adjacent grid covers it).
        private static bool NeighborCovers(LodColumnGrid grid, int ncx, int ncz, int b, int t)
        {
            if (ncx < 0 || ncz < 0 || ncx >= grid.ColumnsPerEdge || ncz >= grid.ColumnsPerEdge) return false;
            var segs = grid.Column(ncx, ncz);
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
            List<float> v, List<byte> c, List<int> idx,
            float ax, float ay, float az, float bx, float by, float bz,
            float cx, float cy, float cz, float dx, float dy, float dz, int rgb)
        {
            int baseIdx = v.Count / 3;
            byte r = (byte)((rgb >> 16) & 0xFF), g = (byte)((rgb >> 8) & 0xFF), bl = (byte)(rgb & 0xFF);
            void P(float x, float y, float z)
            {
                v.Add(x); v.Add(y); v.Add(z);
                c.Add(r); c.Add(g); c.Add(bl); c.Add(255);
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
