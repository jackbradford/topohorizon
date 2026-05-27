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

        /// <summary>
        /// Which renderer drives the LOD mesh.
        ///   "dem"       — Phase 0 prototype: build mesh from the heightmap PNG.
        ///                 Requires a *.bin/*.meta.json pair in Heightmaps/.
        ///   "summaries" — Phase 2: build mesh from per-chunk LOD summaries
        ///                 streamed by the server. World-agnostic; no
        ///                 heightmap files required.
        /// Anything else falls back to "dem" with a warning.
        /// </summary>
        public string DataSource { get; set; } = "dem";

        /// <summary>
        /// Meters per LOD-mesh vertex. Sets the coarseness of the mesh.
        /// Lower = finer silhouette but more GPU memory & build time.
        /// 16 is ~1.6M verts / ~40MB on a 20km map. 8 is ~6.3M verts / ~150MB.
        /// Sub-vertex silhouette jitter on rotation goes as ~ spacing / distance,
        /// so doubling density halves the jitter step size.
        /// </summary>
        public int VertexSpacingMeters { get; set; } = 16;

        public int? SeaLevelBlockOverride { get; set; } = null;
        public int? VerticalMetersPerBlockOverride { get; set; } = null;
        public int? WorldOriginXOverride { get; set; } = null;
        public int? WorldOriginZOverride { get; set; } = null;

        /// <summary>
        /// Bisect probe: when true, registers a DebugCubeRenderer that draws
        /// a wireframe cube floating in front of the player. Uses the engine's
        /// own WireframeCube render pattern. If this draws but the terrain mesh
        /// doesn't, the bug is in our mesh/shader; if neither draws, the bug
        /// is upstream of rendering.
        /// </summary>
        public bool EnableDebugCube { get; set; } = false;
    }
}
