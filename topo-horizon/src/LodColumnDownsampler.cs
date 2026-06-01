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

                    // Stamp each source column's segments into the per-Y tally.
                    bool anyContent = false;
                    for (int dz = 0; dz < factor; dz++)
                    {
                        for (int dx = 0; dx < factor; dx++)
                        {
                            var col = grid.Column(srcX0 + dx, srcZ0 + dz);
                            if (col.Length == 0) continue;
                            anyContent = true;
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

                    // Walk Y, deciding majority block (or air) per level and
                    // run-length-encoding adjacent same-id Y into segments.
                    int prevBid = 0;
                    int runBottomY = -1;
                    int runSkySum = 0, runBlkSum = 0, runSolidCount = 0;
                    for (int y = 0; y < ySpan; y++)
                    {
                        int solidCount = solidCountAtY[y];
                        int airCount = totalCols - solidCount;
                        int outBid;
                        if (solidCount == 0)
                        {
                            outBid = 0;
                        }
                        else
                        {
                            int majority = 0;
                            int bestCount = -1;
                            foreach (var kv in blockCountsByY[y])
                            {
                                // Deterministic tiebreaker (lower id wins on
                                // equal counts) — keeps coarse cells stable
                                // across calls so the renderer doesn't see
                                // flicker between adjacent frames.
                                if (kv.Value > bestCount ||
                                    (kv.Value == bestCount && kv.Key < majority))
                                {
                                    bestCount = kv.Value;
                                    majority = kv.Key;
                                }
                            }
                            // Air vs solid: air wins only on strict majority,
                            // so 50/50 shore chunks at Y above water stay
                            // visible as the dominant solid block.
                            outBid = airCount > bestCount ? 0 : majority;
                        }

                        if (outBid != prevBid)
                        {
                            // Close previous solid run.
                            if (prevBid != 0 && runBottomY >= 0)
                            {
                                int height = y - runBottomY;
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
                            prevBid = outBid;
                            runBottomY = y;
                            runSkySum = 0;
                            runBlkSum = 0;
                            runSolidCount = 0;
                        }

                        // Accumulate light for the current solid run. Mixes
                        // light values across block ids in the same segment
                        // span — acceptable since nearby blocks at the same
                        // Y typically have similar exposure.
                        if (outBid != 0)
                        {
                            runSkySum += skySumAtY[y];
                            runBlkSum += blkSumAtY[y];
                            runSolidCount += solidCount;
                        }
                    }

                    if (prevBid != 0 && runBottomY >= 0)
                    {
                        int height = ySpan - runBottomY;
                        int denom = runSolidCount > 0 ? runSolidCount : 1;
                        b.Add(new LodSegment
                        {
                            BottomY = (ushort)(runBottomY + minY),
                            TopY = (ushort)(ySpan + minY),
                            BlockId = prevBid,
                            BlockLight = (byte)(runBlkSum / denom),
                            SkyLight = (byte)(runSkySum / denom),
                        });
                    }

                    b.EndColumn();
                }
            }

            return b.Build(targetLevel, grid.OriginBlockX, grid.OriginBlockZ);
        }
    }
}
