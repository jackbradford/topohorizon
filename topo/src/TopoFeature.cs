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
        private readonly bool isV3;
        private readonly int waterDepthBlocks;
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
            isV3 = map.Version >= 3;                       // per-cell water surface
            waterDepthBlocks = Math.Max(0, config.WaterDepthBlocks);

            boundsMin = new BlockPos(worldOriginX, 0, worldOriginZ);
            boundsMax = new BlockPos(
                worldOriginX + map.Width,
                worldHeight,
                worldOriginZ + map.Height);
        }

        /// <summary>Convert signed meters-from-sea to a VS block Y (rounded,
        /// sign-correct) at this map's vertical resolution.</summary>
        private int MetersToY(int meters) => seaLevelBlock + (meters >= 0
            ? (meters + vertM / 2) / vertM
            : -((-meters + vertM / 2) / vertM));

        public HeightOutput? GetDirectHeight(double worldX, double worldZ, int baseHeight, int peakHeight)
        {
            int px = (int)Math.Floor(worldX) - worldOriginX;
            int pz = (int)Math.Floor(worldZ) - worldOriginZ;
            if (px < 0 || px >= map.Width || pz < 0 || pz >= map.Height) return null;

            // (px,pz are in-range; GetMetersAtPixel reads the mmap'd grid at a
            // long offset.) raw is the stored int16 — see the encoding below.
            int raw = map.GetMetersAtPixel(px, pz);

            int y;
            if (isV3 && raw <= -Heightmap.WaterLevelOffset)
            {
                // v3 water cell: raw encodes the water SURFACE; the rock bed
                // sits waterDepthBlocks below it (the water layer is added in
                // GetColumnLayers up to the surface).
                int surfaceMeters = -raw - Heightmap.WaterLevelOffset;
                y = MetersToY(surfaceMeters) - waterDepthBlocks;
            }
            else
            {
                // land (v3), or any cell (v2 — incl. legacy carved beds).
                y = MetersToY(raw);
            }

            if (y > peakHeight) y = peakHeight;
            if (y < 1) y = 1;

            return HeightOutput.Absolute(y);
        }

        /// <summary>
        /// Water placement. v3 (hydro-flatten): a mapped water cell fills with
        /// water from its rock bed up to its OWN surface elevation, so each
        /// body sits flat at its altitude with a visible bed — no trenches. For
        /// land cells (and all v2 cells) this falls back to the global flood:
        /// any column below <c>floodLevelBlock</c> gets water to that level,
        /// catching low water the OSM mask missed.
        /// </summary>
        public ColumnLayer[] GetColumnLayers(double worldX, double worldZ, int baseHeight, int peakHeight)
        {
            if (isV3)
            {
                int px = (int)Math.Floor(worldX) - worldOriginX;
                int pz = (int)Math.Floor(worldZ) - worldOriginZ;
                if (px >= 0 && px < map.Width && pz >= 0 && pz < map.Height)
                {
                    int raw = map.GetMetersAtPixel(px, pz);
                    if (raw <= -Heightmap.WaterLevelOffset)
                    {
                        int top = MetersToY(-raw - Heightmap.WaterLevelOffset);
                        if (top > peakHeight) top = peakHeight;
                        if (top <= baseHeight) return null;   // bed already at/above surface
                        return new[] { new ColumnLayer(ColumnBlockType.Water, top) };
                    }
                }
            }

            if (baseHeight >= floodLevelBlock) return null;   // global flood catch-all
            return new[] { new ColumnLayer(ColumnBlockType.Water, floodLevelBlock) };
        }

        public BlockPos GetMinBounds() => boundsMin;
        public BlockPos GetMaxBounds() => boundsMax;
    }
}
