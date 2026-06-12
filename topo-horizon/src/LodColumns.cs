using System;
using System.Collections.Generic;

namespace TopoHorizon
{
    /// <summary>
    /// Milestone 2 voxel-column data model — the Distant-Horizons-faithful
    /// replacement for Milestone 1's single-height <see cref="LodSummary"/>.
    /// See doc/planning.full-lod-horizon.md ("Milestone 2"). Added alongside
    /// LodSummary; capture (M2.2) and rendering (M2.3) switch over later.
    ///
    /// Design decisions for M2.1:
    /// - **Detail 0 is per-block** (BlockStep = 1, so 32 columns/axis for a
    ///   32-block chunk). Coarser detail levels (M2.4) double the spacing.
    /// - **A column is a bottom-to-top stack of segments** (runs of similar
    ///   blocks), which is what lets the LOD represent overhangs, caves,
    ///   cliffs, and floating geometry — the whole point of moving off the
    ///   heightmap. This mirrors a DH "data point" column.
    /// - **CSR (flat) packing**: all segments for a grid live in one array,
    ///   indexed per column by offsets — no per-column allocations, and the
    ///   layout serializes directly (M2.5).
    /// - **Color is derived at render time** from BlockId via the material
    ///   palette (as in M1). Block/sky light are captured now for M2.6.
    /// </summary>

    /// <summary>
    /// One vertical run of similar blocks in a LOD column (a DH "data point").
    /// Spans world Y in [BottomY, TopY): a run covering blocks minY..maxY
    /// inclusive has BottomY = minY and TopY = maxY + 1, so a rendered box's
    /// bottom face sits at BottomY and its top face at TopY.
    /// </summary>
    public struct LodSegment
    {
        public ushort BottomY;   // world Y of the bottom face (inclusive)
        public ushort TopY;      // world Y of the top face (exclusive)
        public int BlockId;      // representative (majority) block id; color derived at render
        public byte BlockLight;  // 0..MaxLight, captured in M2.2
        public byte SkyLight;    // 0..MaxLight, captured in M2.2

        // R24 distant-grain fix (folded levels >=1 only; level-0 leaves these 0):
        // anti-aliased surface appearance, kept separate from the categorical BlockId.
        public int BlockId2;     // 2nd-most-common contributing block id at this cell's surface
        public byte MixWeight;   // weight of BlockId2 in the surface colour blend, 0..255 (0 = pure BlockId, no blend)
        public byte TopFrac;     // fractional surface top: rendered top = (TopY-1) + TopFrac/255 (0 = use integer TopY)

        public int Height => TopY - BottomY;
    }

    /// <summary>
    /// A square grid of LOD columns at one detail level — the unit captured
    /// (M2.2), downsampled (M2.4), stored (M2.5), and meshed (M2.3). At detail
    /// 0 it covers a single 32×32 chunk at per-block resolution.
    ///
    /// Detail level L ⇒ columns are <see cref="BlockStep"/> = 2^L blocks apart.
    /// Columns are packed CSR-style: all segments concatenated in
    /// <see cref="Segments"/>, and column i (row-major,
    /// i = cz*<see cref="ColumnsPerEdge"/> + cx) owns
    /// <c>Segments[ColumnStart[i] .. ColumnStart[i+1]]</c>, ordered bottom→top
    /// and non-overlapping. A column with an empty range is all-air.
    /// </summary>
    public sealed class LodColumnGrid
    {
        public int DetailLevel;
        public int ColumnsPerEdge;
        public int OriginBlockX;       // world block X of column (cx=0)
        public int OriginBlockZ;       // world block Z of column (cz=0)
        public int BlockStep;          // 1 << DetailLevel

        public LodSegment[] Segments;  // all columns' segments, concatenated bottom→top
        public int[] ColumnStart;      // length ColumnCount + 1; CSR offsets into Segments

        public int ColumnCount => ColumnsPerEdge * ColumnsPerEdge;

        public int IndexOf(int cx, int cz) => cz * ColumnsPerEdge + cx;

        /// <summary>Segments of column (cx, cz), bottom→top. Empty if all-air.</summary>
        public ReadOnlySpan<LodSegment> Column(int cx, int cz)
        {
            int i = IndexOf(cx, cz);
            int start = ColumnStart[i];
            return new ReadOnlySpan<LodSegment>(Segments, start, ColumnStart[i + 1] - start);
        }

        public int ColumnWorldX(int cx) => OriginBlockX + cx * BlockStep;
        public int ColumnWorldZ(int cz) => OriginBlockZ + cz * BlockStep;
    }

    /// <summary>
    /// Builds a <see cref="LodColumnGrid"/> column-by-column in row-major order
    /// (cz outer, cx inner — matching <see cref="LodColumnGrid.IndexOf"/>).
    /// Extraction (M2.2) adds each coalesced segment with <see cref="Add"/>,
    /// then calls <see cref="EndColumn"/> exactly once per column. Empty
    /// columns just call EndColumn with no Adds.
    /// </summary>
    public sealed class LodColumnGridBuilder
    {
        private readonly int columnsPerEdge;
        private readonly List<LodSegment> segments;
        private readonly int[] columnStart;
        private int columnsFinished;

        public LodColumnGridBuilder(int columnsPerEdge, int segmentCapacityHint = 0)
        {
            this.columnsPerEdge = columnsPerEdge;
            segments = new List<LodSegment>(segmentCapacityHint);
            columnStart = new int[columnsPerEdge * columnsPerEdge + 1];
        }

        public void Add(LodSegment seg) => segments.Add(seg);

        public void EndColumn()
        {
            columnsFinished++;
            columnStart[columnsFinished] = segments.Count;
        }

        public LodColumnGrid Build(int detailLevel, int originBlockX, int originBlockZ)
        {
            int expected = columnsPerEdge * columnsPerEdge;
            if (columnsFinished != expected)
                throw new InvalidOperationException(
                    $"LodColumnGridBuilder finished {columnsFinished} columns, expected {expected} " +
                    "(call EndColumn() exactly once per column, in row-major order).");
            return new LodColumnGrid
            {
                DetailLevel = detailLevel,
                ColumnsPerEdge = columnsPerEdge,
                OriginBlockX = originBlockX,
                OriginBlockZ = originBlockZ,
                BlockStep = 1 << detailLevel,
                Segments = segments.ToArray(),
                ColumnStart = columnStart,
            };
        }
    }
}
