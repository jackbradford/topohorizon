using System;
using Vintagestory.API.Server;
using RealisticWorlds.Features;

namespace RealisticWorlds.Topo
{
    /// <summary>
    /// Singleton factory: spawns one TopoFeature in the anchor plate (the IWRW
    /// plate containing the heightmap's center) and returns null everywhere else.
    /// Subsequent calls in the anchor plate also return null — the feature lives
    /// in exactly one place.
    /// </summary>
    public class TopoFactory : IFeatureFactory
    {
        private readonly ICoreServerAPI sapi;
        private readonly TopoConfig config;
        private readonly Heightmap map;
        private readonly int worldOriginX;
        private readonly int worldOriginZ;
        private readonly object _lock = new();
        private TopoFeature singleton;

        public int AnchorPlateX { get; }
        public int AnchorPlateZ { get; }

        public TopoFactory(ICoreServerAPI sapi, TopoConfig config, Heightmap map)
        {
            this.sapi = sapi;
            this.config = config;
            this.map = map;

            worldOriginX = config.WorldOriginXOverride ?? map.WorldOriginX;
            worldOriginZ = config.WorldOriginZOverride ?? map.WorldOriginZ;
            int centerX = worldOriginX + map.Width / 2;
            int centerZ = worldOriginZ + map.Height / 2;
            int plateSize = RealisticWorldsMod.Config.PlateSize;
            AnchorPlateX = (int)Math.Floor((double)centerX / plateSize);
            AnchorPlateZ = (int)Math.Floor((double)centerZ / plateSize);
        }

        /// <summary>
        /// Minimum core <c>searchRadius</c> needed for chunks at the far corner
        /// of the heightmap to query the anchor plate during chunk generation.
        /// </summary>
        public int RequiredSearchRadius()
        {
            int plateSize = RealisticWorldsMod.Config.PlateSize;
            int anchorMinX = AnchorPlateX * plateSize;
            int anchorMaxX = anchorMinX + plateSize - 1;
            int anchorMinZ = AnchorPlateZ * plateSize;
            int anchorMaxZ = anchorMinZ + plateSize - 1;
            int featMinX = worldOriginX;
            int featMaxX = worldOriginX + map.Width - 1;
            int featMinZ = worldOriginZ;
            int featMaxZ = worldOriginZ + map.Height - 1;

            int dx = Math.Max(Math.Max(0, featMaxX - anchorMaxX),
                              Math.Max(0, anchorMinX - featMinX));
            int dz = Math.Max(Math.Max(0, featMaxZ - anchorMaxZ),
                              Math.Max(0, anchorMinZ - featMinZ));
            return Math.Max(dx, dz);
        }

        public IFeature CreateFeature(double worldX, double worldZ, Random rand)
        {
            lock (_lock)
            {
                if (singleton != null) return null;

                int plateSize = RealisticWorldsMod.Config.PlateSize;
                int px = (int)Math.Floor(worldX / plateSize);
                int pz = (int)Math.Floor(worldZ / plateSize);
                if (px != AnchorPlateX || pz != AnchorPlateZ) return null;

                singleton = new TopoFeature(map, config, sapi.WorldManager.MapSizeY);
                var lo = singleton.GetMinBounds();
                var hi = singleton.GetMaxBounds();
                sapi.Logger.Notification(
                    "[IWRWTopo] Spawned heightmap feature in plate ({0},{1}) " +
                    "covering ({2},{3}) → ({4},{5})",
                    AnchorPlateX, AnchorPlateZ, lo.X, lo.Z, hi.X, hi.Z);
                return singleton;
            }
        }

        public double GetMinRadius()
        {
            double w = map.Width;
            double h = map.Height;
            return Math.Sqrt(w * w + h * h) / 2.0;
        }

        public double GetMaxRadius() => GetMinRadius();
    }
}
