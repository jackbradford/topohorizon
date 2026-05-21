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

        /// <summary>Override the meta's vertical_meters_per_block (null = use meta).</summary>
        public int? VerticalMetersPerBlockOverride { get; set; } = null;

        /// <summary>Override the meta's sea_level_block (null = use meta).</summary>
        public int? SeaLevelBlockOverride { get; set; } = null;

        /// <summary>Override the meta's world_origin.x (null = use meta).</summary>
        public int? WorldOriginXOverride { get; set; } = null;

        /// <summary>Override the meta's world_origin.z (null = use meta).</summary>
        public int? WorldOriginZOverride { get; set; } = null;

        /// <summary>
        /// Blocks above sea level to flood with water. 5 means: any column
        /// whose terrain top is below (seaLevel + 5) gets water layered above
        /// it up to that level. Captures water bodies organically from the
        /// lidar — rivers, lakes, low-lying floodable land.
        ///
        /// Set to 0 to disable flooding (behavior reverts to IWRW's default
        /// auto-fill below VS sea level only).
        /// </summary>
        public int FloodLevelBlockOffset { get; set; } = 5;
    }
}
