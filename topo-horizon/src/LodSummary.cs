namespace TopoHorizon
{
    /// <summary>
    /// Per-chunk-column LOD summary: 4x4 samples of top-surface height +
    /// surface block id. 96 bytes per chunk in memory; 104 bytes on disk
    /// once the (chunkX, chunkZ) key is stored alongside.
    ///
    /// Sample layout: 4x4 grid covering the chunk's 32x32 horizontal
    /// footprint at in-chunk positions {4, 12, 20, 28} on each axis (centre
    /// of each quarter). Row-major: idx = sampleZ * 4 + sampleX.
    /// </summary>
    public struct LodSummary
    {
        public const int SamplesPerAxis = 4;
        public const int SampleCount = SamplesPerAxis * SamplesPerAxis;

        public ushort[] Heights;        // length 16, top non-rain-permeable Y
        public int[] SurfaceBlockIds;   // length 16, block id at (x, height, z)

        public static LodSummary Empty()
        {
            return new LodSummary
            {
                Heights = new ushort[SampleCount],
                SurfaceBlockIds = new int[SampleCount],
            };
        }

        /// <summary>In-chunk coordinate (0..31) for sample index 0..3.</summary>
        public static int SampleToInChunk(int sample) => 4 + sample * 8;
    }
}
