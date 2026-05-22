namespace TopoHorizon
{
    /// <summary>
    /// Client-side config for the Topo Horizon mod. Loaded from
    /// ModConfig/IWantRealisticWorlds/topohorizon.json with bundled defaults
    /// from assets/topohorizon/config/topohorizon.json.
    /// </summary>
    public class HorizonConfig
    {
        /// <summary>
        /// Basename of heightmap files (e.g. "portland") in
        /// VINTAGE_STORY_DATA/Heightmaps/. Must match what the server-side
        /// topo mod is using.
        /// </summary>
        public string Name { get; set; } = "portland";

        /// <summary>Meters per LOD-mesh vertex. Sets the coarseness of the mesh.</summary>
        public int VertexSpacingMeters { get; set; } = 32;

        public int? SeaLevelBlockOverride { get; set; } = null;
        public int? VerticalMetersPerBlockOverride { get; set; } = null;
        public int? WorldOriginXOverride { get; set; } = null;
        public int? WorldOriginZOverride { get; set; } = null;
    }
}
