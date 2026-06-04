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
        ///
        /// In v3 (hydro-flatten) heightmaps this still applies to LAND cells
        /// the OSM water mask missed (catch-all for low un-mapped water);
        /// mapped water cells use their own per-cell surface instead.
        /// </summary>
        public int FloodLevelBlockOffset { get; set; } = 5;

        /// <summary>
        /// v3 (hydro-flatten) only: blocks of water depth carved below each
        /// mapped water cell's surface. Rock bed sits at (surface -
        /// waterDepthBlocks); water fills up to the surface, so rivers/lakes
        /// have a visible bed instead of a paper-thin sheet.
        /// </summary>
        public int WaterDepthBlocks { get; set; } = 4;

        /// <summary>
        /// Harmony override for VS's altitude-temperature lapse. Vanilla cools
        /// temperature by (Y - seaLevel)/1.5 (~157 C/km) — tuned for compressed
        /// worlds; on real 1 m terrain it freezes everything above ~150 m
        /// (snow/gravel hills). This replaces the 1.5 divisor: bigger = gentler
        /// lapse. 15 ≈ 16 C/km → forested foothills, snow only on high peaks.
        /// Set 1.5 for vanilla behavior. Applied by ClimateLapsePatch (server).
        /// </summary>
        public float AltitudeTempLapseDivisor { get; set; } = 15f;
    }
}
