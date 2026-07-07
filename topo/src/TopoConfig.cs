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
        /// v3 (hydro-flatten) only: the MINIMUM underwater depth (blocks) — the
        /// bed depth at the water's edge. Synthetic bathymetry ramps deeper than
        /// this toward mid-channel (see <see cref="MaxWaterDepthBlocks"/>). Water
        /// fills from the rock bed up to the surface. (Gentle DRY-land beaches
        /// are shaped separately by the pipeline's beach-grading pass, not here.)
        /// </summary>
        public int WaterDepthBlocks { get; set; } = 4;

        /// <summary>
        /// v3 synthetic bathymetry cap: the DEEPEST a mapped water cell's bed is
        /// carved below its surface, reached at the center of wide bodies. Depth
        /// grows with distance-to-shore (× <see cref="WaterDepthShoreSlope"/>)
        /// from <see cref="WaterDepthBlocks"/> at the bank up to this cap.
        /// Topographic lidar carries no bathymetry, so this is fabricated to look
        /// natural — deep rivers, shallow streams. Set == WaterDepthBlocks for a
        /// flat carve (legacy behavior).
        /// </summary>
        public int MaxWaterDepthBlocks { get; set; } = 12;

        /// <summary>Blocks of depth gained per block of distance from shore — the
        /// underwater bed slope from the waterline toward mid-channel. 1.0 ≈ 45°;
        /// lower is gentler but the depth scan reaches farther (a little more
        /// worldgen time).</summary>
        public float WaterDepthShoreSlope { get; set; } = 1.0f;

        /// <summary>
        /// Elevation-based climate model. Temperature and precipitation are set by
        /// two endpoints — the climate of the lowest terrain and of the highest —
        /// interpolated by elevation between them, dropping VS's latitude gradient so
        /// the whole map is one climate that varies only with height. It also replaces
        /// VS's steep /1.5 altitude lapse (which freezes real 1 m terrain above
        /// ~150 m) with a gentle lapse derived from the two endpoints, and adds a
        /// seasonal swing from each endpoint's winter/summer spread.
        ///
        /// null = leave VS's default latitude climate + steep lapse untouched — NOT
        /// recommended for real terrain (hills freeze). Set a climate block; the
        /// bundled config ships one. Flat regions (e.g. Kansas): set lowland ==
        /// highland → a single climate at all elevations. Mountainous regions
        /// (Cascades, Rockies): set them apart → warm/wet valleys grading to
        /// cold/snowy peaks. Applied by ClimatePatch; the derived params sync to
        /// clients so their visuals match the server.
        /// </summary>
        public ClimateConfig Climate { get; set; } = null;
    }

    /// <summary>Two-endpoint elevation climate — see <see cref="TopoConfig.Climate"/>.</summary>
    public class ClimateConfig
    {
        /// <summary>Block Y the <see cref="Lowland"/> climate anchors to; the
        /// climate is clamped to Lowland at or below it. null = auto-derive the
        /// heightmap's lowest land surface.</summary>
        public float? LowElevation { get; set; } = null;

        /// <summary>Block Y the <see cref="Highland"/> climate anchors to; the
        /// climate is clamped to Highland at or above it. null = auto-derive the
        /// heightmap's highest surface.</summary>
        public float? HighElevation { get; set; } = null;

        /// <summary>Climate at (and below) <see cref="LowElevation"/>.</summary>
        public ClimateEndpoint Lowland { get; set; } = new ClimateEndpoint();

        /// <summary>Climate at (and above) <see cref="HighElevation"/>.</summary>
        public ClimateEndpoint Highland { get; set; } = new ClimateEndpoint();
    }

    /// <summary>A climate anchor: a seasonal temperature range + annual rainfall.</summary>
    public class ClimateEndpoint
    {
        /// <summary>Mid-winter temperature (°C) at this elevation.</summary>
        public float TempWinterC { get; set; } = 0f;

        /// <summary>Mid-summer temperature (°C) at this elevation.</summary>
        public float TempSummerC { get; set; } = 20f;

        /// <summary>Annual rainfall on VS's raw 0..1 scale at this elevation.</summary>
        public float Rainfall { get; set; } = 0.5f;
    }
}
