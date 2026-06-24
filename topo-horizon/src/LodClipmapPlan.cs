using System;
using System.Collections.Generic;

namespace TopoHorizon
{
    /// <summary>One node the clipmap wants rendered/streamed.</summary>
    public readonly struct ClipmapNode
    {
        public readonly int NodeX, NodeZ, Level;
        public ClipmapNode(int nodeX, int nodeZ, int level) { NodeX = nodeX; NodeZ = nodeZ; Level = level; }
    }

    /// <summary>
    /// M3/P4a — pure clipmap node selection. Given the camera chunk, the seam
    /// (where real chunks end), and a per-level outer radius (chunks), produces
    /// the set of (nodeX,nodeZ,level) to draw/request as nested square rings.
    /// Shared by the client renderer (what to draw + request) and the server
    /// (what to push). See doc/planning.clipmap-horizon.md §8.5.
    ///
    /// **Correct-by-construction tiling.** Each level ℓ fills the annulus
    /// between the previous ring's outer extent and its own, in level-ℓ nodes.
    /// A level-ℓ ring's OUTER box is snapped to the next-coarser node size
    /// (2^(ℓ+1)) and its INNER hole is snapped to its own node size (2^ℓ) using
    /// the previous ring's outer radius — so the hole is *exactly* the previous
    /// ring's outer box, and the difference is a whole number of level-ℓ nodes.
    /// No node is split across levels ⇒ no cracks, no double-draw. The finest
    /// level's inner hole is the seam (real chunks); the renderer's near-cutoff
    /// trims the exact fragment edge (as M2), so the seam box is node-approximate.
    ///
    /// The perceptual ramp (spacing ≤ d·FOV/W) is the lossless *upper bound*;
    /// the practical default is a seam-anchored geometric clipmap with a fixed
    /// ring width in nodes (<see cref="SeamAnchoredRings"/>), trading a little
    /// just-past-the-seam sharpness for bounded VRAM.
    /// </summary>
    public static class LodClipmapPlan
    {
        // Align to a power-of-two multiple (m = 2^k), negative-safe (floor/ceil).
        private static int AlignDown(int v, int m) => (v >= 0 ? v / m : -((-v + m - 1) / m)) * m;
        private static int AlignUp(int v, int m) => AlignDown(v + m - 1, m);

        /// <summary>
        /// Build seam-anchored geometric rings: ring ℓ is <paramref name="ringWidthNodes"/>
        /// nodes wide at its level, so level 0 (per-block) is a thin ring just
        /// past the seam and node count per ring is ~constant. Returns
        /// levelOuterChunks[ℓ] = seam + ringWidthNodes·(2^(ℓ+1) − 1), levels
        /// 0..maxLevel. ringWidthNodes ≥ 2 keeps the rings nesting cleanly.
        /// </summary>
        public static int[] SeamAnchoredRings(int seamChunks, int ringWidthNodes, int maxLevel)
        {
            int w = Math.Max(2, ringWidthNodes);
            int s = Math.Max(0, seamChunks);
            var outer = new int[maxLevel + 1];
            for (int level = 0; level <= maxLevel; level++)
                outer[level] = s + w * ((1 << (level + 1)) - 1);   // s + w·(2^(ℓ+1)-1)
            return outer;
        }

        /// <summary>
        /// Build rings from an explicit per-level list of outer radii given in
        /// CHUNKS PAST THE SEAM (so they track view distance like
        /// <see cref="SeamAnchoredRings"/>): levelOuter[ℓ] = seam + offsetsPastSeam[ℓ].
        /// Trimmed to <paramref name="maxLevel"/>+1 entries (the pyramid only holds
        /// levels 0..maxLevel). Returns null when the offsets are absent, empty, or
        /// not strictly-increasing positive ints — callers should then fall back to
        /// <see cref="SeamAnchoredRings"/>. (Strict-increase/positivity is
        /// seam-independent, so callers can validate once with any seam.)
        /// </summary>
        public static int[] ExplicitRings(int seamChunks, int[] offsetsPastSeam, int maxLevel)
        {
            if (offsetsPastSeam == null || offsetsPastSeam.Length == 0) return null;
            int s = Math.Max(0, seamChunks);
            int n = Math.Min(offsetsPastSeam.Length, Math.Max(1, maxLevel) + 1);
            var outer = new int[n];
            int prev = 0;                                  // forces offsets[0] >= 1
            for (int level = 0; level < n; level++)
            {
                int off = offsetsPastSeam[level];
                if (off <= prev) return null;              // strictly increasing & positive
                outer[level] = s + off;
                prev = off;
            }
            return outer;
        }

        /// <summary>
        /// Append the rendered node set for a camera at chunk
        /// (<paramref name="camChunkX"/>,<paramref name="camChunkZ"/>) to
        /// <paramref name="outNodes"/>. <paramref name="levelOuterChunks"/>[ℓ] is
        /// the outer Chebyshev radius in CHUNKS for level ℓ (must be strictly
        /// increasing; build with <see cref="SeamAnchoredRings"/>).
        /// <paramref name="seamChunks"/> is the inner hole (real-chunk reach) for
        /// the finest level.
        ///
        /// <paramref name="baseFillLevel"/> (M3/P5a, default -1 = off) makes ONE
        /// level fill the whole disc instead of just its annulus: its inner hole is
        /// pulled in to the seam (like level 0) so it covers everything from the
        /// real-chunk edge out to its own outer radius, UNDER the finer rings. That
        /// level is the always-resident coarse "base floor" that fills the holes the
        /// finer rings leave while their re-snapped tiles stream in. The finer levels
        /// still emit their normal annuli on top (they overlap the base; the renderer
        /// orders them with a depth push so the finer geometry wins). Pass the
        /// coarsest level here to guarantee whole-disc coverage.
        /// </summary>
        public static void Compute(int camChunkX, int camChunkZ, int seamChunks,
                                   int[] levelOuterChunks, List<ClipmapNode> outNodes,
                                   int baseFillLevel = -1)
        {
            if (levelOuterChunks == null || levelOuterChunks.Length == 0) return;
            int maxLevel = levelOuterChunks.Length - 1;

            for (int level = 0; level <= maxLevel; level++)
            {
                int outerR = levelOuterChunks[level];
                // Level 0 always holes to the seam; the base-fill level does too, so
                // it spreads inward under the finer rings instead of being a thin
                // annulus. Every other level holes to the previous ring's outer box.
                int innerR = (level == 0 || level == baseFillLevel)
                    ? Math.Max(0, seamChunks)
                    : levelOuterChunks[level - 1];
                if (outerR <= innerR) continue;                  // ring empty (e.g. inside the seam)

                int nodeChunks = 1 << level;                     // 2^level
                int outerAlign = nodeChunks << 1;                // 2^(level+1)

                // Outer box: snapped to the next-coarser node size so this ring
                // nests cleanly inside the coarser ring above it.
                int oLoX = AlignDown(camChunkX - outerR, outerAlign);
                int oHiX = AlignUp(camChunkX + outerR + 1, outerAlign);
                int oLoZ = AlignDown(camChunkZ - outerR, outerAlign);
                int oHiZ = AlignUp(camChunkZ + outerR + 1, outerAlign);

                // Inner hole: snapped to THIS node size using the previous ring's
                // outer radius — i.e. exactly the previous ring's outer box.
                int iLoX = AlignDown(camChunkX - innerR, nodeChunks);
                int iHiX = AlignUp(camChunkX + innerR + 1, nodeChunks);
                int iLoZ = AlignDown(camChunkZ - innerR, nodeChunks);
                int iHiZ = AlignUp(camChunkZ + innerR + 1, nodeChunks);

                for (int cz = oLoZ; cz < oHiZ; cz += nodeChunks)
                    for (int cx = oLoX; cx < oHiX; cx += nodeChunks)
                    {
                        // Skip nodes whose whole footprint is inside the hole.
                        bool insideHole = cx >= iLoX && cx + nodeChunks <= iHiX
                                       && cz >= iLoZ && cz + nodeChunks <= iHiZ;
                        if (insideHole) continue;
                        outNodes.Add(new ClipmapNode(cx >> level, cz >> level, level));
                    }
            }
        }
    }
}
