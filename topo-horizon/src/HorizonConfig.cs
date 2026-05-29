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
        ///   "voxel"     — M2.3 near-field proof: client-extract loaded chunks
        ///                 within VoxelProofRadius and render DH-style cuboid
        ///                 LOD over them. Overlaps real terrain (proof only).
        /// Anything else falls back to "dem" with a warning.
        /// </summary>
        public string DataSource { get; set; } = "dem";

        /// <summary>
        /// DataSource="voxel": radius in chunks around the player for the
        /// voxel LOD. As of M2.4 far chunks render at coarse detail levels
        /// (quadtree), so a larger radius is affordable — bounded only by the
        /// client's loaded chunks (≈ view distance). Beyond that needs M2.5
        /// streaming. Detail ramp is in VoxelLodRenderer.
        /// </summary>
        public int VoxelProofRadius { get; set; } = 12;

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

        // --- Phase 5: on-demand LOD-ring chunk gen (server-side) -------------

        /// <summary>
        /// Server-side budget for `PeekChunkColumn(Terrain)` calls per second.
        /// Each peek costs ~40 ms of single-thread worldgen on the dev box;
        /// the value here is "calls issued per second", not CPU saturation.
        /// VS parallelizes peeks internally, so the effective wall-clock rate
        /// is the lower of (this value) and (~23 chunks/sec saturated).
        /// Default 10 leaves ~13 chunks/sec headroom for normal play.
        /// </summary>
        public int LodGenChunksPerSec { get; set; } = 10;

        /// <summary>
        /// How often the server re-scans the LOD ring around each connected
        /// player to find newly un-summarized chunks (player has moved since
        /// the last scan). Lower = more responsive to player movement,
        /// higher = less CPU spent on rescans.
        /// </summary>
        public int LodGenRescanIntervalSec { get; set; } = 30;

        /// <summary>
        /// LOD render/generation radius in chunks around the player. The
        /// server generates summaries out to this radius; the client keeps
        /// tile meshes resident out to it and evicts beyond. Must exceed VS's
        /// `MaxChunkRadius` (real chunks cover the interior); the server
        /// clamps + warns at startup if it doesn't. Cost scales ~radius²:
        /// 256 ≈ a 512-chunk-wide disc (~200k summaries for the full ring).
        /// </summary>
        public int LodChunkRadius { get; set; } = 256;
    }
}
