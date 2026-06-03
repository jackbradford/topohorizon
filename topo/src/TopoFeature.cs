using System;
using Vintagestory.API.MathTools;
using RealisticWorlds.Features;

namespace RealisticWorlds.Topo
{
    /// <summary>
    /// A single fixed feature covering the entire heightmap region.
    /// Returns absolute heights per column by indexing into the signed grid,
    /// and floods any column below <c>floodLevelBlock</c> with water up to
    /// that level. Flood fill captures water-body shapes from the lidar
    /// terrain organically, without OSM polygon artifacts (sharp edges,
    /// angular confluences).
    ///
    /// Lives in a single IWRW plate but its bounding box spans the whole
    /// heightmap, so the core's <c>searchRadius</c> must be large enough for
    /// far-corner chunks of the region to find it during chunk-generation queries.
    /// </summary>
    public class TopoFeature : IFeature, ILayeredFeature
    {
        private readonly Heightmap map;
        private readonly int worldOriginX;
        private readonly int worldOriginZ;
        private readonly int vertM;
        private readonly int seaLevelBlock;
        private readonly int floodLevelBlock;
        private readonly BlockPos boundsMin;
        private readonly BlockPos boundsMax;

        public TopoFeature(Heightmap map, TopoConfig config, int worldHeight)
        {
            this.map = map;
            worldOriginX = config.WorldOriginXOverride ?? map.WorldOriginX;
            worldOriginZ = config.WorldOriginZOverride ?? map.WorldOriginZ;
            vertM = config.VerticalMetersPerBlockOverride ?? map.VerticalMetersPerBlock;
            seaLevelBlock = config.SeaLevelBlockOverride ?? map.SeaLevelBlock;
            floodLevelBlock = seaLevelBlock + config.FloodLevelBlockOffset;

            boundsMin = new BlockPos(worldOriginX, 0, worldOriginZ);
            boundsMax = new BlockPos(
                worldOriginX + map.Width,
                worldHeight,
                worldOriginZ + map.Height);
        }

        public HeightOutput? GetDirectHeight(double worldX, double worldZ, int baseHeight, int peakHeight)
        {
            int px = (int)Math.Floor(worldX) - worldOriginX;
            int pz = (int)Math.Floor(worldZ) - worldOriginZ;
            if (px < 0 || px >= map.Width || pz < 0 || pz >= map.Height) return null;

            // Signed meters from sea level. Negative = water bed.
            // (px,pz are already in-range from the bounds check above;
            // GetMetersAtPixel reads the mmap'd grid at a long offset.)
            int meters = map.GetMetersAtPixel(px, pz);

            // Single conversion: divide by vertical resolution, rounded.
            // Math.DivRem-style integer rounding that handles negatives correctly.
            int y = seaLevelBlock + (meters >= 0
                ? (meters + vertM / 2) / vertM
                : -((-meters + vertM / 2) / vertM));

            if (y > peakHeight) y = peakHeight;
            if (y < 1) y = 1;

            return HeightOutput.Absolute(y);
        }

        /// <summary>
        /// Place water above the rock surface up to <c>floodLevelBlock</c> on
        /// any column lower than that level. Captures rivers/lakes by their
        /// natural topography rather than OSM polygon shape — lidar already
        /// records water surfaces at ~2-3 m above sea level, so a flood
        /// level slightly above that floods them correctly. The same pass
        /// produces accurate shoreline shape for the Columbia/Willamette and
        /// any low-lying floodable land.
        /// </summary>
        public ColumnLayer[] GetColumnLayers(double worldX, double worldZ, int baseHeight, int peakHeight)
        {
            if (baseHeight >= floodLevelBlock) return null;
            return new[] { new ColumnLayer(ColumnBlockType.Water, floodLevelBlock) };
        }

        public BlockPos GetMinBounds() => boundsMin;
        public BlockPos GetMaxBounds() => boundsMax;
    }
}
