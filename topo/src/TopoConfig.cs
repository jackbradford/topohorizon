namespace RealisticWorlds.Topo
{
    /// <summary>
    /// User-facing config for the Topo mod. Loaded from
    /// ModConfig/IWantRealisticWorlds/topo.json with bundled defaults from
    /// assets/iwrw-topo/config/topo.json.
    ///
    /// Most values default to the encoder's choices via the heightmap's
    /// sidecar metadata; only set them here to override.
    /// </summary>
    public class TopoConfig
    {
        /// <summary>
        /// Basename for the heightmap files in VINTAGE_STORY_DATA/Heightmaps/.
        /// The loader looks for {Name}.bin and {Name}.meta.json.
        /// </summary>
        public string Name { get; set; } = "topo";

        /// <summary>
        /// How many VS blocks below sea level to place ocean/nodata pixels.
        /// IWRW's terrain pass auto-fills water for absolute heights below
        /// sea level, so a value here of 10 gives a 10-block-deep ocean.
        /// </summary>
        public int OceanDepthBlocks { get; set; } = 10;

        /// <summary>Override the meta's vertical_meters_per_block (null = use meta).</summary>
        public int? VerticalMetersPerBlockOverride { get; set; } = null;

        /// <summary>Override the meta's sea_level_block (null = use meta).</summary>
        public int? SeaLevelBlockOverride { get; set; } = null;

        /// <summary>Override the meta's world_origin.x (null = use meta).</summary>
        public int? WorldOriginXOverride { get; set; } = null;

        /// <summary>Override the meta's world_origin.z (null = use meta).</summary>
        public int? WorldOriginZOverride { get; set; } = null;
    }
}
