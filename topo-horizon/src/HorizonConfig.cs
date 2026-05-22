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

        /// <summary>
        /// Bisect probe: when true, registers a DebugCubeRenderer that draws
        /// a wireframe cube floating in front of the player. Uses the engine's
        /// own WireframeCube render pattern. If this draws but the terrain mesh
        /// doesn't, the bug is in our mesh/shader; if neither draws, the bug
        /// is upstream of rendering.
        /// </summary>
        public bool EnableDebugCube { get; set; } = true;
    }
}
