using System;
using System.Collections.Generic;

namespace TopoHorizon
{
    /// <summary>
    /// Builds coarser detail levels from a detail-0 column grid by quadtree
    /// downsampling — each step merges 2×2 fine columns into one coarse column
    /// at twice the block spacing, halving columns per axis
    /// (32 → 16 → 8 → 4 → 2 → 1 for a chunk).
    ///
    /// **M2.7a — per-Y majority.** For each output column, walk world Y from
    /// the source grid's min to max. At each Y level, vote across the
    /// 2^L × 2^L source columns: count solid samples by block id, count air
    /// samples (source columns where Y is outside any segment). The output
    /// is the majority block id at Y if the solid count beats air; air
    /// otherwise (tie favors solid so half-water/half-land shore chunks
    /// stay visible at the soil layer). Adjacent Y levels with the same
    /// output id are run-length-encoded into segments, with sky/block light
    /// averaged across all solid samples that contributed.
    ///
    /// Replaces M2.6c's per-column majority pick (which inherited one source
    /// column's segments wholesale). The new version produces *mixed*
    /// coarse cells — a shore chunk now carries water at sea level AND soil
    /// above, instead of being all-water or all-land. Doesn't fully kill
    /// the chunk-boundary cliff between water-only and shore chunks
    /// (that's chunk-grid-uniform-Y inherent), but eliminates the
    /// outlier-wins-the-whole-cell artifact and reads as a more honest
    /// approximation of the terrain.
    ///
    /// **M3/P4c — void-fill.** The per-Y vote could still leave interior air
    /// levels sandwiched between solid ones (a level voting air-majority below
    /// the surface), which the cuboid mesher's wall-culling rendered as
    /// see-through horizontal tunnels — the "x-ray cave network" artifact over
    /// distant terrain and water. A distant LOD is only ever seen from outside,
    /// so we now make the whole surface span [firstSolidMajorityY ..
    /// lastSolidMajorityY] fully solid: filled levels take the best solid id
    /// present (or carry the block from below). This only adds solid *below* the
    /// existing surface, so the silhouette/height — and the "LOD not taller than
    /// real" property — are unchanged; it just removes the voids. Open-water and
    /// land cells become solid, so distant rivers/lakes read as contiguous water
    /// instead of broken dark patches.
    ///
    /// Cost per coarse cell: O(factor² × avg-segments × avg-segment-height)
    /// for the stamping pass + O(ySpan × unique-block-ids) for the majority
    /// scan. For a 32-block chunk at detail 4 (factor=16, 4 coarse cells),
    /// roughly 150K ops per chunk — ~8-10ms — comparable to the M2.5b
    /// downsample timing envelope (lookup, not downsample, was the dominant
    /// PushColumns cost). Per-Y dicts are allocated once at the top of the
    /// method and reused across all coarse cells in the same call.
    /// </summary>
    public static class LodColumnDownsampler
    {
        public static LodColumnGrid DownsampleOnce(LodColumnGrid fine)
            => DownsampleTo(fine, fine.DetailLevel + 1);

        public static LodColumnGrid DownsampleTo(LodColumnGrid grid, int targetLevel)
        {
            if (targetLevel <= grid.DetailLevel) return grid;
            int steps = targetLevel - grid.DetailLevel;
            int factor = 1 << steps;
            int coarseEdge = grid.ColumnsPerEdge / factor;
            if (coarseEdge < 1) return grid;

            // Source grid Y bounds. We index per-Y aggregation arrays as
            // [Y - minY] to keep them tight, since most chunks span only
            // 100-300 of the world's Y range.
            int minY = int.MaxValue, maxY = int.MinValue;
            for (int i = 0; i < grid.Segments.Length; i++)
            {
                var s = grid.Segments[i];
                if (s.BottomY < minY) minY = s.BottomY;
                if (s.TopY > maxY) maxY = s.TopY;
            }

            if (minY > maxY)
            {
                // All-air source grid → all-air coarse grid.
                var bEmpty = new LodColumnGridBuilder(coarseEdge, 0);
                for (int i = 0; i < coarseEdge * coarseEdge; i++) bEmpty.EndColumn();
                return bEmpty.Build(targetLevel, grid.OriginBlockX, grid.OriginBlockZ);
            }

            int ySpan = maxY - minY;
            int totalCols = factor * factor;

            var b = new LodColumnGridBuilder(coarseEdge, grid.Segments.Length / (factor * factor) + 1);

            // Per-Y aggregation buffers, reused across coarse cells.
            var blockCountsByY = new Dictionary<int, int>[ySpan];
            for (int y = 0; y < ySpan; y++) blockCountsByY[y] = new Dictionary<int, int>(4);
            var solidCountAtY = new int[ySpan];
            var skySumAtY = new int[ySpan];
            var blkSumAtY = new int[ySpan];
            // Per-Y decision array (reused): the solid-vs-air majority result
            // (0 = air majority, else the winning block id).
            var outBidByY = new int[ySpan];
            // Surface-material tally (reused): counts each source column's TOPMOST
            // (surface) block, so the coarse surface colour comes from the actual
            // surface (grass/soil) -- not the per-Y majority at the surface height,
            // which on a slope is dominated by the taller columns' SUBSURFACE (stone/
            // dirt) and made distant slopes pepper grey/cream.
            var surfaceCounts = new Dictionary<int, int>(4);

            for (int cz = 0; cz < coarseEdge; cz++)
            {
                for (int cx = 0; cx < coarseEdge; cx++)
                {
                    int srcX0 = cx * factor;
                    int srcZ0 = cz * factor;

                    // Reset per-coarse-cell aggregation.
                    for (int y = 0; y < ySpan; y++)
                    {
                        blockCountsByY[y].Clear();
                        solidCountAtY[y] = 0;
                        skySumAtY[y] = 0;
                        blkSumAtY[y] = 0;
                    }
                    surfaceCounts.Clear();

                    // Stamp each source column's segments into the per-Y tally.
                    bool anyContent = false;
                    for (int dz = 0; dz < factor; dz++)
                    {
                        for (int dx = 0; dx < factor; dx++)
                        {
                            var col = grid.Column(srcX0 + dx, srcZ0 + dz);
                            if (col.Length == 0) continue;
                            anyContent = true;
                            // Tally this column's surface (topmost) block for the coarse
                            // surface colour (see surfaceCounts).
                            int topBid = col[col.Length - 1].BlockId;
                            surfaceCounts.TryGetValue(topBid, out int tsc);
                            surfaceCounts[topBid] = tsc + 1;
                            foreach (var seg in col)
                            {
                                int sy0 = seg.BottomY - minY;
                                int sy1 = seg.TopY - minY;
                                int bid = seg.BlockId;
                                int sky = seg.SkyLight;
                                int blk = seg.BlockLight;
                                for (int y = sy0; y < sy1; y++)
                                {
                                    var counts = blockCountsByY[y];
                                    counts.TryGetValue(bid, out int cnt);
                                    counts[bid] = cnt + 1;
                                    solidCountAtY[y]++;
                                    skySumAtY[y] += sky;
                                    blkSumAtY[y] += blk;
                                }
                            }
                        }
                    }

                    if (!anyContent)
                    {
                        b.EndColumn();
                        continue;
                    }

                    // Phase 1: per-Y solid-vs-air majority + best solid id.
                    for (int y = 0; y < ySpan; y++)
                    {
                        int solidCount = solidCountAtY[y];
                        if (solidCount == 0) { outBidByY[y] = 0; continue; }
                        int majority = 0, bestCount = -1;
                        foreach (var kv in blockCountsByY[y])
                        {
                            // Deterministic tiebreaker (lower id wins on equal
                            // counts) — keeps coarse cells stable across calls.
                            if (kv.Value > bestCount ||
                                (kv.Value == bestCount && kv.Key < majority))
                            {
                                bestCount = kv.Value;
                                majority = kv.Key;
                            }
                        }
                        // Air vs solid: air wins only on strict majority, so the
                        // SURFACE height is unchanged from the old per-Y vote
                        // (no LOD-taller-than-real regression).
                        int airCount = totalCols - solidCount;
                        outBidByY[y] = airCount > bestCount ? 0 : majority;
                    }

                    // Phase 2: surface span = lowest..highest solid-majority Y.
                    int firstH = -1, lastH = -1;
                    for (int y = 0; y < ySpan; y++)
                        if (outBidByY[y] != 0) { if (firstH < 0) firstH = y; lastH = y; }

                    if (firstH < 0) { b.EndColumn(); continue; } // all-air cell

                    // Phase 3: emit the column's solid runs, PRESERVING interior air gaps
                    // (exterior shell). The per-Y majority vote (outBidByY) is
                    // authoritative: solid where a block wins, AIR -- a gap, no segment --
                    // where air wins. This keeps overhangs (the air under a branch) and
                    // caves, instead of the old void-fill that made [firstH, lastH] fully
                    // solid. The whole LOD renders through the depth-FBO, whose hardware
                    // depth test resolves the now-visible cave interiors (self-occlusion),
                    // so the fill is no longer needed to avoid x-ray. RLE adjacent same-id
                    // Y into one segment; an air Y just breaks the run. Surface (topmost)
                    // run still carries the R24 albedo blend, flushed after the loop.
                    int prevBid = 0;
                    int runBottomY = -1;
                    int runSkySum = 0, runBlkSum = 0, runSolidCount = 0;
                    for (int y = firstH; y <= lastH; y++)
                    {
                        int finalBid = outBidByY[y];   // 0 = air gap (no fill)

                        if (finalBid != prevBid)
                        {
                            if (prevBid != 0 && runBottomY >= 0)
                            {
                                int denom = runSolidCount > 0 ? runSolidCount : 1;
                                b.Add(new LodSegment
                                {
                                    BottomY = (ushort)(runBottomY + minY),
                                    TopY = (ushort)(y + minY),
                                    BlockId = prevBid,
                                    BlockLight = (byte)(runBlkSum / denom),
                                    SkyLight = (byte)(runSkySum / denom),
                                });
                            }
                            prevBid = finalBid;
                            runBottomY = y;
                            runSkySum = 0;
                            runBlkSum = 0;
                            runSolidCount = 0;
                        }

                        // Accumulate light from the actual solid samples at this Y
                        // (filled-void levels contribute 0 and lean on neighbours).
                        runSkySum += skySumAtY[y];
                        runBlkSum += blkSumAtY[y];
                        runSolidCount += solidCountAtY[y];
                    }

                    // R24 distant-grain fix: anti-alias the SURFACE cell's appearance
                    // (the topmost run, flushed below). The categorical vote stays the
                    // BlockId; separately we capture the top-2 contributing ids + ratio
                    // (a 2-colour blend the client resolves) and a sub-block top from the
                    // solid fraction (the 0.5 crossing). Both kill the cell-to-cell flips
                    // that mode/threshold filters cause -- the distant grain. Computed
                    // from the existing per-Y counts at the surface level lastH.
                    int surfBid1 = 0, surfBid2 = 0, surfMixW = 0, surfTopFrac = 0;
                    {
                        int b1 = -1, c1 = -1, b2 = -1, c2 = -1;
                        foreach (var kv in surfaceCounts)
                        {
                            if (kv.Value > c1 || (kv.Value == c1 && kv.Key < b1)) { b2 = b1; c2 = c1; b1 = kv.Key; c1 = kv.Value; }
                            else if (kv.Value > c2 || (kv.Value == c2 && kv.Key < b2)) { b2 = kv.Key; c2 = kv.Value; }
                        }
                        if (b1 >= 0) surfBid1 = b1;
                        if (c2 > 0) { surfBid2 = b2; surfMixW = (int)Math.Round(255.0 * c2 / (c1 + c2)); }
                        float solidFracTop = (float)solidCountAtY[lastH] / totalCols;
                        if (solidFracTop > 1f) solidFracTop = 1f; else if (solidFracTop < 0f) solidFracTop = 0f;
                        surfTopFrac = (int)Math.Round(255.0 * solidFracTop);
                    }

                    if (prevBid != 0 && runBottomY >= 0)
                    {
                        int denom = runSolidCount > 0 ? runSolidCount : 1;
                        b.Add(new LodSegment
                        {
                            BottomY = (ushort)(runBottomY + minY),
                            TopY = (ushort)(lastH + 1 + minY),
                            BlockId = surfBid1 != 0 ? surfBid1 : prevBid,   // actual surface material, not the per-Y subsurface mix
                            BlockLight = (byte)(runBlkSum / denom),
                            SkyLight = (byte)(runSkySum / denom),
                            BlockId2 = surfBid2,
                            MixWeight = (byte)surfMixW,
                            TopFrac = (byte)surfTopFrac,
                        });
                    }

                    b.EndColumn();
                }
            }

            return b.Build(targetLevel, grid.OriginBlockX, grid.OriginBlockZ);
        }

        /// <summary>
        /// Per-column void-fill for a grid at its current detail level (no
        /// downsampling). The fold (<see cref="DownsampleTo"/>) void-fills levels
        /// ≥1, but the clipmap renders <b>level 0</b> (raw per-block columns) as its
        /// innermost ring, and those carry the real terrain's underground caves —
        /// which the cuboid mesher renders as see-through interior gaps ("x-ray
        /// tunnel networks"). This fills each column's interior gaps with the block
        /// directly below, so a column is solid from its lowest to its highest
        /// block; the surface/silhouette and per-segment block ids are unchanged, so
        /// cliff faces still read correctly — only the hidden interior is closed.
        /// Returns a new grid (inputs are immutable / shared across threads).
        /// </summary>
        public static LodColumnGrid FillVoids(LodColumnGrid grid)
        {
            int N = grid.ColumnsPerEdge;
            var b = new LodColumnGridBuilder(N, grid.Segments.Length + N);
            for (int cz = 0; cz < N; cz++)
            {
                for (int cx = 0; cx < N; cx++)
                {
                    var col = grid.Column(cx, cz);
                    for (int i = 0; i < col.Length; i++)
                    {
                        // Fill the air gap below this segment with the block below it.
                        if (i > 0 && col[i].BottomY > col[i - 1].TopY)
                        {
                            var p = col[i - 1];
                            b.Add(new LodSegment
                            {
                                BottomY = p.TopY,
                                TopY = col[i].BottomY,
                                BlockId = p.BlockId,
                                BlockLight = p.BlockLight,
                                SkyLight = p.SkyLight,
                            });
                        }
                        b.Add(col[i]);
                    }
                    b.EndColumn();
                }
            }
            return b.Build(grid.DetailLevel, grid.OriginBlockX, grid.OriginBlockZ);
        }
    }
}
