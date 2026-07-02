using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vintagestory.API.Common;

namespace TopoHorizon
{
    /// <summary>
    /// Config for the Topo Horizon mod. Loaded from ModConfig/topohorizon.json
    /// (see <see cref="ResolveConfigPath"/> for the legacy-path fallback) with bundled
    /// defaults from assets/topohorizon/config/topohorizon.json.
    /// </summary>
    public class HorizonConfig
    {
        /// <summary>
        /// Basename of heightmap files in VINTAGE_STORY_DATA/Heightmaps/, used
        /// ONLY by the legacy <c>dem</c> DataSource (Phase-0 prototype that builds
        /// a mesh from the heightmap PNG). The shipping <c>clipmap</c> and streamed
        /// <c>voxel</c>/<c>summaries</c> sources ignore it — they key off the
        /// world's savegame id, not a heightmap name. Empty by default.
        /// </summary>
        public string Name { get; set; } = "";

        /// <summary>
        /// Which renderer drives the far LOD mesh. Four sources:
        ///   "clipmap"   — DEFAULT (v1). Renders the full 8-level clipmap node
        ///                 pyramid, built offline by the server admin
        ///                 (/topohorizon fillbase + buildpyramid). Single-player
        ///                 reads it off disk; multiplayer obtains the base
        ///                 out-of-band once and syncs edits as deltas (M4). Best
        ///                 fidelity; needs a pyramid build (and, for MP, a hosted
        ///                 base). World-agnostic (keys off the savegame id).
        ///   "voxel"     — Server-streamed voxel column grids (downsampled
        ///                 per-distance), rendered as cuboid columns past the
        ///                 real-chunk edge. Zero-setup: fills in live as players
        ///                 explore, no offline build. Coarser than clipmap.
        ///                 Render radius = LodChunkRadius; detail ramp in
        ///                 LodDetailLevels.
        ///   "summaries" — Older per-chunk heightmap-style LOD summaries streamed
        ///                 by the server. Superseded by voxel; kept for reference.
        ///   "dem"       — LEGACY Phase-0 prototype: builds a mesh from a
        ///                 heightmap *.bin/*.meta.json pair in Heightmaps/ named
        ///                 by <see cref="Name"/>. Client-local, no server data.
        /// Anything else falls back to "dem" with a warning.
        /// </summary>
        public string DataSource { get; set; } = "clipmap";

        /// <summary>
        /// ADVANCED/DEV override: when DataSource="clipmap", read the node pyramid
        /// DIRECTLY from this on-disk path — a topo-horizon save dir containing
        /// <c>columns/</c> (level 0) and <c>nodes/</c> (levels ≥1) — instead of the
        /// normal client store. Its only use is a co-located single-box setup where
        /// the client can read the server's own world-readable pyramid dir, skipping
        /// the out-of-band base copy. Leave <c>null</c> for normal play: single-player
        /// auto-resolves the integrated server's dir, and multiplayer uses the
        /// client's own downloaded base + delta sync (see the handshake in
        /// LodClipmapSync). Set this only if you know exactly why you need it.
        /// </summary>
        public string LodClipmapNodesPath { get; set; } = null;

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
        /// Server-side budget for `PeekChunkColumn` calls per second (the
        /// worldgen pass each peek runs to is <see cref="LodPeekPass"/>).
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
        /// M2.9: which VS worldgen pass `PeekChunkColumn` runs to when
        /// sourcing a never-generated ring chunk. One of
        /// <c>Terrain | TerrainFeatures | Vegetation</c> (case-insensitive;
        /// bad values fall back to Terrain with a warning).
        ///
        /// - **Terrain** (default): base terrain + surface block layers
        ///   (GenBlockLayers runs at this pass), so LOD is properly coloured.
        ///   No trees, no block patches → no vegetation worldgen, **and no
        ///   NRE**: the null-context crash is in GenVegetationAndPatches at
        ///   the Vegetation pass. ~2-3× cheaper per peek than Vegetation.
        ///   Cost: distant LOD sits ~tree-height below real forest canopy
        ///   (the "sky-band" notch at the disc edge — mostly hidden now that
        ///   LodNearCutoffBlocks pushes LOD past the foreground).
        /// - **Vegetation**: includes trees (canopy height in the silhouette)
        ///   but runs the null-context tree/forest-floor + fruit-patch
        ///   generators, which throw NREs in virgin terrain and ~double the
        ///   peek cost. The original behaviour; flip back here to A/B the
        ///   silhouette.
        /// - **TerrainFeatures**: between the two — adds underground features
        ///   LOD can't see, so no benefit over Terrain for the horizon.
        ///
        /// See doc/notes.vegetation-peek-nre.md and
        /// doc/notes.lod-ring-peek-pipeline.md.
        /// </summary>
        public string LodPeekPass { get; set; } = "Terrain";

        /// <summary>
        /// LOD render/generation radius in chunks around the player. The
        /// server generates summaries out to this radius; the client keeps
        /// tile meshes resident out to it and evicts beyond. Must exceed VS's
        /// `MaxChunkRadius` (real chunks cover the interior); the server
        /// clamps + warns at startup if it doesn't. Cost scales ~radius²:
        /// 256 ≈ a 512-chunk-wide disc (~200k summaries for the full ring).
        /// </summary>
        public int LodChunkRadius { get; set; } = 256;

        /// <summary>
        /// M2.11: seam-relative detail ramp. Each entry is the width, in chunks
        /// past the real-chunk edge (the "seam"), of one detail band:
        ///   [0] = how far past the seam detail-0 (per-block, 1 m) extends,
        ///   [1] = the next band at detail-1 (2 m columns),
        ///   [2] = detail-2 (4 m), [3] = detail-3 (8 m).
        /// Everything beyond the sum renders at MaxDetail (detail-4, 16 m), out
        /// to <see cref="LodChunkRadius"/>. Measuring from the seam (not absolute
        /// distance) keeps the per-block ring sitting just past the real chunks
        /// at every view distance, instead of being hidden inside the disc at
        /// high view distances or ballooning at low ones. Fewer than 4 entries
        /// just means the missing bands collapse to MaxDetail sooner; an empty
        /// array makes the whole ring MaxDetail. See LodDetailLevels.
        /// </summary>
        public int[] LodDetailRingChunks { get; set; } = new[] { 8, 16, 32, 64 };

        /// <summary>
        /// M3: top level of the clipmap node pyramid. A level-ℓ node covers
        /// 2^ℓ × 2^ℓ chunks (32·2^ℓ m), so level 8 ≈ 8.2 km/node and the whole
        /// portland2 world (~48 km) is a handful of level-8 nodes. The
        /// `/buildpyramid` sweep folds levels 1..this, and edits re-fold the
        /// ancestor chain up to this. 8 covers ~64 km radius render reach; raise
        /// only if targeting a larger world. Level 0 (per-block detail-0) is the
        /// LodColumnStore base and isn't counted here.
        /// </summary>
        public int LodMaxNodeLevel { get; set; } = 8;

        /// <summary>
        /// M3/P4: clipmap finest-ring width in NODES per level (seam-anchored
        /// geometric rings — see <c>LodClipmapPlan.SeamAnchoredRings</c>). Each
        /// level is this many nodes wide, so level 0 (per-block) spans this many
        /// chunks just past the seam, then 2 m, 4 m, … outward. Higher = sharper
        /// just-past-the-seam terrain + more VRAM: the per-block ring scales with
        /// this AND with view distance (at max view distance W=8 ≈ 3.6 k level-0
        /// nodes ≈ ~180 MB; W=4 ≈ halves it; full 64 km clipmap ≈ ~660 MB at
        /// W=8). The perceptual-lossless ideal (W≈49 at 1080p) is
        /// VRAM-prohibitive (~several GB); 8 is the quality-forward default.
        /// </summary>
        public int LodClipmapRingWidthNodes { get; set; } = 8;

        /// <summary>
        /// M3/P4: OPTIONAL explicit per-level clipmap ring extents, overriding the
        /// <see cref="LodClipmapRingWidthNodes"/> geometric formula. Entry ℓ is
        /// level ℓ's OUTER Chebyshev radius in CHUNKS MEASURED PAST THE SEAM (the
        /// real-chunk edge), so the ramp still tracks view distance: ring ℓ spans
        /// from the previous level's outer radius out to seam + this[ℓ]. Lets you
        /// place each LOD level's hand-off by hand, e.g. "level 0 out to seam+16,
        /// level 1 to seam+40, …" instead of the fixed doubling curve.
        ///
        /// Values must be strictly-increasing positive ints. The array is capped
        /// to <see cref="LodMaxNodeLevel"/>+1 entries (extra ignored); a SHORTER
        /// array yields a shorter horizon (only levels 0..length-1 render).
        /// null/empty (default) → use the seam-anchored formula. The formula's
        /// defaults equal [8,24,56,120,248,504,1016,2040,4088] (= 8·(2^(ℓ+1)−1)),
        /// so that array reproduces the stock ramp — edit entries to reshape it.
        /// Invalid arrays are ignored (logged at startup) and fall back to the formula.
        /// </summary>
        public int[] LodClipmapLevelOuterChunks { get; set; } = null;

        /// <summary>
        /// M3/P4c: max node-meshes the clipmap renderer (re)builds per frame.
        /// Lower = smoother movement (smaller per-frame mesh-build spike) but more
        /// far-field pop-in; higher = faster fill but movement hitches. Tile-
        /// batching cut draw calls ~30×, so the remaining movement cost is meshing;
        /// this is the dial until async meshing lands.
        /// </summary>
        public int LodClipmapMeshBudgetPerFrame { get; set; } = 24;

        /// <summary>
        /// M3/P5a (anti-pop "always-resident coarse base"): keep the COARSEST LOD
        /// level covering the WHOLE disc (its inner hole removed) so a coarse floor
        /// is always present under the finer rings. When a finer ring re-snaps on
        /// movement its tile is evicted synchronously but its replacement streams in
        /// asynchronously over several frames -- without a base that gap shows as a
        /// hole (the LODs "pop out"); with it the gap reveals coarse ground instead.
        /// The finer levels draw ON TOP and win via <see cref="LodBaseDepthPush"/>.
        /// Costs some far-field overdraw (the base is drawn behind the finer rings);
        /// the base re-snaps only every 2^baseLevel chunks so it is effectively
        /// static during normal play.
        ///
        /// DEFAULT OFF: as implemented this draws the WHOLE disc every frame under
        /// the rings, which on a large world is a fill-rate sink (the full fragment
        /// shader runs over the terrain band a second time) that also starves the
        /// main-thread tile uploads, so finer rings load far slower. It needs a
        /// "draw the base only where finer coverage is missing" gate before it is
        /// viable; until then the atomic split/merge path (M3/P5b) is the anti-pop
        /// fix. Left as an opt-in experiment. See doc/rendering (M3/P5).
        /// </summary>
        public bool LodBaseLayer { get; set; } = false;

        /// <summary>
        /// M3/P5a: which LOD level provides the always-resident base floor.
        /// -1 (default) = the coarsest level (<see cref="LodMaxNodeLevel"/>), which
        /// fills the ENTIRE disc out to the far horizon so no ring can ever leave a
        /// hole -- the cheapest, most-robust setting, at the cost of a very coarse
        /// (256 m/sample at level 8) fallback briefly showing through gaps. A LOWER
        /// level gives a finer-looking fallback but only covers out to that level's
        /// own ring extent, so transitions in the rings BEYOND it can still pop.
        /// Tune live with `.topohorizon base level N`.
        /// </summary>
        public int LodBaseLevel { get; set; } = -1;

        /// <summary>
        /// M3/P5a: constant NDC depth offset that pushes the coarse base layer BEHIND
        /// the finer rings so the finer (sharper) geometry wins wherever both are
        /// present -- the base then only shows through the finer ring's transient
        /// streaming gaps. Must exceed the worst-case coarse-vs-fine depth delta
        /// (largest near the seam) or coarse blocks poke through the fine surface;
        /// too large is harmless (the base is the bottom-most LOD layer anyway).
        /// Applied via the shared shader's lodDepthPush. Tune live with
        /// `.topohorizon base push V`.
        /// </summary>
        public float LodBaseDepthPush { get; set; } = 0.001f;

        /// <summary>
        /// M3/P5b (anti-pop, the chosen fix): ready-gated tile retirement. When a ring
        /// re-snaps on movement, the outgoing tile is kept DRAWN (not deleted) until the
        /// desired tiles covering its footprint are all built, then dropped -- so the
        /// LODs no longer flash a hole while the re-snapped replacement streams in.
        /// Retains only the boundary tiles in transition (a few frames each), so memory
        /// and draw cost stay ~baseline (unlike the whole-disc base layer). Default on.
        /// `.topohorizon antipop`.
        /// </summary>
        public bool LodAntiPop { get; set; } = true;

        /// <summary>
        /// M3/P5b: TTL safety valve -- a retained tile is force-dropped after this many
        /// frames even if its replacement still isn't built (e.g. data missing at the
        /// world edge, or the mesh pipeline can't keep up during fast travel), so the
        /// retained set can't grow unbounded. The common case retires far sooner, the
        /// instant the replacement coverage is ready. ~90 ≈ 1.5 s at 60 fps.
        /// </summary>
        public int LodAntiPopRetireFrames { get; set; } = 90;

        /// <summary>
        /// M3/P4c: resident-region cache size for the CLIENT's clipmap stores
        /// (columns + nodes read from disk). NOTE (2026-06): the old "active ring
        /// needs only a few regions" assumption was WRONG -- the full 8-level disc
        /// working set is ~31 regions (measured: nodeCache ~8k nodes / 256). At the
        /// old 24-region cap the store THRASHED (evicted still-desired regions and
        /// reloaded them every frame), pinning the load backlog at ~4800 and
        /// starving visible tiles -> the sky/void "pop-out" holes on movement. 64
        /// (~3.5 GB) holds the disc with movement headroom. Lower = less RAM but
        /// holes return; raise if you still see gaps spike in `.clipstat`. 24 ≈ 1.3 GB.
        /// 64 (~3.5 GB) is the DEFAULT: it killed the thrash. It stays pinned at 64/64 with
        /// ~960 loads still wanted (working set slightly over 64), so a FEW residual holes
        /// remain at rest -- an accepted trade. 96 (~5.3 GB) clears those, BUT combined with
        /// VS's ~10 GB client base and a co-located server it pushed a 32 GB box into swap
        /// (swap-thrash lag is far worse than a few pops), so 64 is the safer default.
        /// Watch `store=res/cap` in `.clipstat`: settles below cap = working set fits; pins
        /// at cap/cap with load>0 = raise (ONLY if you have spare RAM).
        /// TODO(enhancement, deferred 2026-06): make this ADAPTIVE -- size to a fraction of
        /// *available* RAM at load instead of a flat constant, so it self-limits on a busy/
        /// small box and uses headroom on a big one, instead of a one-size default that
        /// over-commits some machines. See [[project-topo-horizon-anti-pop]].
        /// </summary>
        public int LodClientStoreRegions { get; set; } = 64;

        /// <summary>
        /// Resident-region cap for the CLIENT's LEVEL-0 (per-block voxel column) store,
        /// decoupled from <see cref="LodClientStoreRegions"/> (which now sizes only the
        /// coarse NODE store). The level-0 store holds FULL per-block columns (~54 MB/
        /// region) but the clipmap only ever meshes them in the thin per-block ring just
        /// past the seam, so its working set is a handful of regions -- yet the old shared
        /// 64-region cap let the LRU over-retain ~3.5 GB of columns far behind the player.
        ///
        /// 0 (default) = AUTO/MEASURED: each frame the renderer counts the distinct
        /// level-0 regions the ring actually touches and sets the cap to
        /// (workingSet + headroom), clamped to [8, <see cref="LodClientStoreRegions"/>].
        /// It self-sizes with view distance and can't thrash (cap always exceeds the live
        /// need + a movement margin). Watch <c>l0store=res/cap(ws=…)</c> in <c>.clipstat</c>.
        /// A POSITIVE value pins the level-0 cap to exactly that many regions (escape
        /// hatch; disables the measured sizing). See [[project-topo-horizon-anti-pop]].
        /// </summary>
        public int LodLevel0StoreRegions { get; set; } = 0;

        /// <summary>
        /// Off-thread tile stitching: combine a tile's per-node meshes on a worker thread
        /// (only the final GPU upload stays on the render thread), so a ring re-snap on
        /// movement no longer blocks the main thread on the multi-MB per-tile mesh combine.
        /// Pairs with the capacity-guarded <c>UpdateMesh</c> buffer reuse to shrink the
        /// movement hitch. true (default) = async stitch; false = the synchronous combine
        /// (pre-optimization behaviour). Live toggle <c>.topohorizon asyncstitch</c>.
        /// Visually identical either way (same geometry); this is purely where the combine
        /// runs. Integrated with anti-pop: an in-flight first build is not counted as
        /// coverage until its mesh is uploaded, so retired tiles aren't dropped early.
        /// </summary>
        public bool LodAsyncStitch { get; set; } = true;

        /// <summary>
        /// M3/P4c: multiplier on the LOD's distance fog (1.0 = match VS's gameplay
        /// fog, which clamps at 250 m so everything past the seam sits at max fog
        /// ≈ grey). For a far horizon showcase you want LESS than that so distant
        /// terrain stays visible and the seam doesn't read as a grey band; 0.6 is
        /// a moderate clear-up. 0 = no fog on the LOD.
        /// </summary>
        public float LodFogScale { get; set; } = 0.6f;

        // --- Aerial perspective (atmospheric distance tint) ------------------
        // Physically-motivated haze that REPLACES the flat fog blend on the LOD
        // when LodAerialStrength > 0. Per-channel Rayleigh extinction (blue
        // scatters most) shifts distant terrain toward blue-grey as a graduated
        // function of the TRUE (unclamped) slant range, so a 14 km peak reads
        // bluer and softer than a 2 km ridge -- the way real hills do. The
        // airlight colour is derived each frame from the engine's FogColor (so
        // it tracks day/night/weather) with a small blue nudge.

        /// <summary>
        /// Master on/off for the aerial-perspective distance tint (load-time
        /// default; toggle live with `.topohorizon aerial on|off`). true =
        /// realistic per-channel haze; false = the legacy flat fog blend.
        /// </summary>
        public bool LodAerialPerspective { get; set; } = true;

        /// <summary>
        /// Blend of the aerial model over the legacy flat-fog path (0..1).
        /// 1 = pure aerial, 0 = exactly the old flat fog (bit-identical). The
        /// live on/off toggle drives the uniform between this value and 0.
        /// Tuned in-game to 0.2 -- a subtle blue veil layered over the flat fog
        /// rather than a full replacement (full strength read as too heavy).
        /// </summary>
        public float LodAerialStrength { get; set; } = 0.2f;

        /// <summary>
        /// Optical density per block (overall haze strength). At the tuned
        /// 0.0002 (blue beta 0.6) the blue channel reaches optical depth ~1
        /// (transmittance ~0.37) only at ~8 km, so the haze stays subtle and the
        /// shift sits in the deep distance; paired with the low 0.2 strength it
        /// reads as a faint far veil. Larger = hazier sooner.
        /// </summary>
        public float LodAerialDensity { get; set; } = 0.0002f;

        /// <summary>
        /// Per-channel extinction ratio (R,G,B); blue highest = distant terrain
        /// goes BLUE rather than flat grey. Hand-tuned in-game to 0.03/0.25/0.6
        /// (a deeper, less washed-out blue than the physical Rayleigh 0.23/0.45/1.0
        /// lambda^-4 ratio). Raise R,G toward B for greyer; all three equal = grey.
        /// Live: `.topohorizon aerial beta R G B`.
        /// </summary>
        public float[] LodAerialBeta { get; set; } = { 0.03f, 0.25f, 0.6f };

        /// <summary>
        /// How far the inscattered airlight colour is pushed from the engine
        /// FogColor toward sky-blue (0..1). Tuned to 0.3 for a slightly more
        /// noticeable blue cast; the graduated blue shift itself still comes
        /// mostly from the per-channel extinction, not from this tint.
        /// </summary>
        public float LodAerialTint { get; set; } = 0.3f;

        /// <summary>
        /// Exponential air-density falloff per block of altitude (haze pools low,
        /// so summits poke through). 1/1200 m ~= aerosol scale height; a 328 m
        /// peak then reads ~24% clearer than the valley in front of it. 0 =
        /// uniform density (no height falloff).
        /// </summary>
        public float LodAerialHeightFalloff { get; set; } = 0.00083f;

        /// <summary>
        /// Altitude (world Y) of full air density. null = use the LOD sea level
        /// (SeaLevelBlockOverride). Density falls off above this per
        /// <see cref="LodAerialHeightFalloff"/>.
        /// </summary>
        public float? LodAerialBaseY { get; set; } = null;

        /// <summary>
        /// World-edge fade/cull for a BOUNDED world: hide the hard "wall" where the
        /// terrain ends (snaps to sea level) by culling the LOD outside an axis-aligned
        /// world box and dissolving the last <see cref="LodWorldEdgeFade"/> blocks into
        /// the horizon airlight. On by default, but INERT until a world box is known
        /// (see <see cref="LodWorldExtent"/>): the box comes from the SERVER config and
        /// is pushed to clients on connect (see the handshake in LodClipmapSync), so a
        /// bounded-world admin enables it once server-side and clients need no config,
        /// while an unbounded/vanilla world (no box) shows nothing spurious. Live toggle
        /// <c>.topohorizon worldedge</c>. Client-side, shader uniforms only.
        /// </summary>
        public bool LodWorldEdge { get; set; } = true;

        /// <summary>
        /// The generated-world box in ABSOLUTE world blocks: [minX, minZ, maxX, maxZ] —
        /// the true terrain rectangle the world-edge fade dissolves at. <c>null</c>
        /// (default) = no box ⇒ fade off. On the SERVER, set this to your bounded world's
        /// terrain extent; the server pushes it to every client on connect, so clients
        /// don't set it. (Not auto-derived: the built pyramid includes a flat sea ring
        /// past the heightmap edge, so its column bounds overshoot the terrain and the
        /// fade would sit beyond the coastline wall instead of hiding it.) The effective
        /// cull box is this inset by <see cref="LodWorldEdgeInset"/> per side.
        /// </summary>
        public double[] LodWorldExtent { get; set; } = null;

        /// <summary>Blocks to inset the cull box inward from <see cref="LodWorldExtent"/> per side.</summary>
        public double LodWorldEdgeInset { get; set; } = 1000;

        /// <summary>Dissolve margin in blocks: terrain ramps to horizon airlight over the last
        /// this-many blocks before the box edge. 0 = hard cut (no dissolve).</summary>
        public double LodWorldEdgeFade { get; set; } = 0;

        /// <summary>
        /// M3 terrain-look: strength (0..1) of hillshade (slope) shading baked into
        /// the LOD's top faces. The LOD is a staircase of horizontal top quads, all
        /// lit by the same constant top factor, so a tilted hillside renders as flat
        /// as level ground ("flat tops head-on"). This derives a fake surface normal
        /// per column from its neighbours' surface heights and applies sun-direction
        /// lighting, normalised so flat ground stays unchanged (factor 1.0) and only
        /// slopes get relief (sun-facing brighter, away darker).
        /// R36: this now drives the DYNAMIC sun hillshade (shader N.L vs the live sun,
        /// `.topohorizon hillshade`), not a baked fixed-NW Lambert. SHELVED -> default 0
        /// (OFF). When > 0 the mesher packs a per-column least-squares surface normal and
        /// the shader shades it; both gate on this, so 0 costs nothing. To re-enable: set
        /// > 0 here and RESTART (the normal is baked at mesh time), then tune live with
        /// `.topohorizon hillshade strength`. ~0.3 is a gentle, natural amount.
        /// </summary>
        public float LodSlopeShade { get; set; } = 0f;

        /// <summary>
        /// M3 terrain-look (R19 prototype): render the far LOD surface as a
        /// continuous triangulated HEIGHT-MESH instead of the cuboid flat-top +
        /// vertical-riser staircase. Corner heights are shared between neighbouring
        /// columns (averaged, reading cardinal neighbour grids at node edges), so a
        /// slope renders as an actual incline and the "flat vertical faces" on
        /// distant hills become steep ramps. Per-vertex shading uses the SMOOTHED
        /// corner-height normal (the correct version of what R18 hillshade attempted),
        /// driven by <see cref="LodSlopeShade"/> as its strength. Uses the existing
        /// integer heights, so NO pyramid rebuild. Re-bakes on RECONNECT. Prototype:
        /// no outer skirt yet (watch for under-see-through at grazing angles at the
        /// region edge); colour still per-column (blended albedo is a later change).
        /// false = the cuboid staircase mesher (pre-R19).
        /// </summary>
        public bool LodHeightMesh { get; set; } = false;

        /// <summary>
        /// M3 terrain-look (R20): ambient-occlusion strength (0..1) for the cuboid
        /// LOD mesher -- the shaded crease where a cell meets a taller neighbour.
        /// This is what makes a blocky staircase READ as cubic voxels instead of
        /// flat slabs (the "flat face" complaint). Per-corner AO on surface top faces
        /// (standard 3-neighbour voxel rule) plus a vertical darkening on riser
        /// bottoms. Baked into the mesh, re-applies on RECONNECT. 0 = old flat cuboid
        /// look. Ignored when <see cref="LodHeightMesh"/> is on (that path is the
        /// smooth alternative). ~0.4–0.6 is a natural amount.
        /// </summary>
        public float LodAmbientOcclusion { get; set; } = 0.45f;

        /// <summary>
        /// M3 (R21): far clip-plane distance (blocks) for the LOD render pass. The
        /// engine's projection far plane is sized for VS's normal view distance and
        /// slices our distant LOD horizon (the geometry past it gets flattened onto a
        /// view-perpendicular grey plane that swings with the camera). We render the
        /// LOD with this extended far plane instead. Set it to comfortably exceed the
        /// LOD horizon extent (portland2 is ~48 km, so 60000 leaves margin). Larger =
        /// more depth-buffer compression in the far field (watch for z-fighting on
        /// distant LOD); 0 or negative = use the engine projection unchanged.
        /// </summary>
        public float LodFarPlaneBlocks { get; set; } = 60000f;

        /// <summary>
        /// M3 distant-grain fix (R24): how much of the stored fractional surface height
        /// to apply (0..1). The pyramid bakes a sub-block surface top (where the solid
        /// fraction crosses 0.5) so near-tie coarse cells don't disagree by a whole
        /// block; this lerps the rendered top between the integer top (0) and that
        /// fractional top (1). Reduces distant height shimmer while keeping flat tops.
        /// Requires a rebuilt pyramid (older nodes have no fractional data -> no effect).
        /// 0 = integer tops (pre-R24). 1 = full.
        /// </summary>
        public float LodFractionalHeight { get; set; } = 1.0f;

        /// <summary>
        /// M3 far-depth (R27): split the LOD render into a near 'seam' pass (engine
        /// projection -- keeps the dither cross-fade + real-vs-LOD ordering) and a FAR
        /// pass beyond the real edge that uses its own pushed-out near plane
        /// (<see cref="LodFarNearPlane"/>) for far better depth precision. Fixes the
        /// km-scale far-field z-fighting (thin LOD tree columns flickering/eaten
        /// against the sky) that comes from sharing the engine's 0.1 m near plane.
        /// The two passes meet at <see cref="LodFarDepthBoundaryFrac"/> * viewDist
        /// (just past the real terrain, where nothing real competes). false = single
        /// pass (pre-R27). Client-side, no rebuild.
        /// </summary>
        public bool LodFarDepthDecouple { get; set; } = false;

        /// <summary>
        /// M3 far-depth (R27): near-plane distance (blocks) for the FAR pass (see
        /// <see cref="LodFarDepthDecouple"/>). Bigger = better far precision, but must
        /// stay below the nearest far-pass geometry's along-axis depth or it clips at
        /// screen edges; the far pass starts at ~viewDist, so a few hundred is safe.
        /// 128 is ~1000x the precision of the engine's 0.1 m near plane.
        /// </summary>
        public float LodFarNearPlane { get; set; } = 128f;

        /// <summary>
        /// M3 far-depth (R27): where the near/seam pass hands off to the far pass, as
        /// a fraction of view distance. Must be &gt;= 1.0 so the far (pushed-near) pass
        /// stays strictly beyond the real terrain (which it can't depth-order against).
        /// ~1.1 leaves a small margin past the loaded edge.
        /// </summary>
        public float LodFarDepthBoundaryFrac { get; set; } = 1.1f;

        /// <summary>
        /// M3 far-depth (R29) DEBUG: composite the far-LOD FBO with the depth test
        /// OFF, so it paints over everything where it has coverage. If the far LOD
        /// then appears (wrong occlusion, but visible), the FBO render is working and
        /// any "missing" is a depth/composite issue; if it's still blank, the FBO far
        /// pass itself is empty. Normal use: false.
        /// </summary>
        public bool LodFarDepthDebug { get; set; } = false;

        /// <summary>
        /// M3 seam unification (R34): render the ENTIRE LOD into the offscreen
        /// depth-FBO with the pushed-out near plane (<see cref="LodFarNearPlane"/>),
        /// then composite it into the primary buffer with a PER-FRAGMENT engine-scale
        /// depth re-encode, so the hardware depth-test occludes it with real terrain
        /// across the whole range -- the near/seam band included. This folds the
        /// real-&gt;near transition into the same FBO + composite machinery the
        /// near-&gt;far transition got in R28-R29, so the LOD never touches the scene
        /// depth buffer directly: the per-vertex depth bias and the engine-projection
        /// near pass are bypassed, the near-plane constraint that pinned far precision
        /// is lifted, and the near/far split collapses into one pass. Supersedes
        /// <see cref="LodFarDepthDecouple"/> when on (whole LOD goes through the FBO).
        /// Still relies on the <see cref="LodPatchTerrainEdgeFade"/> patch so real
        /// terrain renders opaque-to-edge (a faded/discarded real edge writes no depth
        /// and would let the composited LOD show through). The analytic cross-fade
        /// that would retire the patch is a follow-up. See
        /// doc/rendering/seam-composite-plan.md and seam-composite-resolution.md.
        /// false = the R4f..R33 shared-buffer seam. Client-side, no rebuild. Live
        /// toggle: <c>.topohorizon seamcomposite</c>. R34a: DEFAULT ON -- in-game eval
        /// found it a clear improvement over the shared-buffer seam at every distance.
        /// </summary>
        public bool LodSeamDepthComposite { get; set; } = true;

        /// <summary>
        /// Exterior-shell Step 1: void-fill the level-0 (per-block) LOD ring before
        /// meshing. true = the legacy behaviour (<see cref="LodColumnDownsampler.FillVoids"/>
        /// fills every interior air gap, so a column is solid from its lowest to its
        /// highest block -- seals underground caves but also collapses real overhangs,
        /// e.g. the air under a tree's branches). false = leave the raw column gaps and
        /// rely on the depth-FBO self-occlusion (<see cref="LodSeamDepthComposite"/>) to
        /// resolve the caves, preserving overhangs. DEFAULT FALSE to eval the shell
        /// hypothesis: with the FBO depth-test owning self-occlusion, raw daylighting
        /// caves should render as recesses/through-tunnels rather than x-ray. Client-
        /// side, no rebuild (level-0 is meshed from the raw column store). Live toggle:
        /// <c>.topohorizon voidfill</c>; toggling re-meshes the cached tiles. Levels >=1
        /// are still void-filled in storage (downsampler Phase 3) until a pyramid rebuild.
        /// </summary>
        public bool LodLevel0VoidFill { get; set; } = false;

        /// <summary>
        /// Riser drape: on grass/soil/gravel/sand surfaces, colour the LOD's side (riser)
        /// faces with the surface block's colour instead of the exposed subsurface, so
        /// distant slopes read as solid ground rather than a grey/cream "peppery" pepper
        /// of dirt/stone. Gated to soil-like surfaces so real cliffs/exposed rock keep
        /// their layered cross-section. On by default; live toggle <c>.topohorizon drape</c>
        /// (re-meshes). Client-side, no rebuild.
        /// </summary>
        public bool LodDrapeSoilRisers { get; set; } = true;

        /// <summary>
        /// Distant side-flatten: at LOD DetailLevel &gt;= this, render every sub-column's
        /// side faces like its TOP face (surface colour, top brightness, no AO, surface
        /// light) so a far hill reads as one uniform surface-coloured mass instead of a
        /// stack of grey-shaded subsurface risers. Near levels (&lt; this) keep real riser
        /// detail. 99 = off. Live: <c>.topohorizon flatten &lt;level&gt;</c> (re-meshes).
        /// </summary>
        public int LodDrapeFlattenLevel { get; set; } = 99;

        /// <summary>
        /// CLIENT-side altitude-temperature lapse divisor (decoupled, opt-in). VS cools
        /// temperature with altitude by (Y-seaLevel)/1.5 (~157 C/km) on the CLIENT. A
        /// server that runs a gentler lapse for real 1 m terrain (e.g. the Topo worldgen
        /// mod's altitudeTempLapseDivisor) patches the SERVER only -- so the client still
        /// renders temperature/snow/grass with the stock 1.5 and distant hills look
        /// frozen even though the server's climate is warm. Set this EQUAL to the server's
        /// divisor (e.g. 36) so client visuals match. 0 (default) = OFF: leave the client
        /// at vanilla 1.5, so topo-horizon stands alone on a normal world. No dependency
        /// on any worldgen mod -- it just mirrors the value you set. See ClientLapsePatch.
        /// </summary>
        public double ClientAltitudeTempLapseDivisor { get; set; } = 0;

        /// <summary>
        /// R34 seam composite: small positive window-depth bias (0..1 scale) added to
        /// the LOD's re-encoded depth in the composite so real terrain wins ties in the
        /// overlap band (the composite-side analog of the old per-vertex +0.0001 depth
        /// bias). Only needs to exceed the primary depth buffer's quantization at
        /// overlap range (~256-512 m); negligible elsewhere. Raise if seam z-fight
        /// shimmer appears; 0 = no tie-break. See <see cref="LodSeamDepthComposite"/>.
        /// </summary>
        public float LodSeamCompositeBias { get; set; } = 0.00003f;

        /// <summary>
        /// M3 (R32) snow-whitening: blend the LOD toward <see cref="LodSnowColorHex"/>
        /// above <see cref="LodSnowLine"/> so the distant horizon reads snowy in
        /// winter (VS snow is a render overlay the LOD's baked colours don't capture).
        /// Strength 0..1; 0 = off. Tunable live via `.topohorizon snow ...`.
        /// </summary>
        public float LodSnowStrength { get; set; } = 1.0f;

        /// <summary>R32 snow: world Y where snow begins; ramps to full over
        /// <see cref="LodSnowBand"/> blocks above it. Tune to the climate/season.</summary>
        public float LodSnowLine { get; set; } = 90f;

        /// <summary>R32 snow: ramp width (blocks) from no snow at <see cref="LodSnowLine"/>
        /// to full snow above it.</summary>
        public float LodSnowBand { get; set; } = 25f;

        /// <summary>R32 snow: snow tint (hex RGB).</summary>
        public string LodSnowColorHex { get; set; } = "F2F6FB";

        /// <summary>
        /// M3 (R33) snow auto-mode: when true (default), the snowline tracks the live
        /// world climate -- it's recomputed as the altitude where the season/day
        /// temperature crosses <see cref="LodSnowTempThreshold"/>, so snow follows the
        /// seasons with no fiddling (and vanishes in warm seasons). Any manual
        /// `.topohorizon snow line` switches to manual; `.topohorizon snow auto`
        /// returns to automatic.
        /// </summary>
        public bool LodSnowAuto { get; set; } = true;

        /// <summary>R33 snow auto-mode: temperature (deg C) at/below which the LOD is
        /// considered snowy. Tune so the LOD snowline matches the real terrain's.</summary>
        public float LodSnowTempThreshold { get; set; } = 1.0f;

        /// <summary>
        /// M3/P4c: patch VS's own <c>chunkopaque</c> vertex shader at load to
        /// disable the engine's distance fade-out of real chunks at the edge of
        /// the loaded area. VS fades real terrain to transparent over ~80–85% of
        /// view distance (<c>chunkopaque.vsh</c>: rgba.a = clamp(17 - 20·d/vd …))
        /// and — on the foliage/OpaqueNoCull pass only (HaxyFade=1) — tints it to
        /// the sky colour (<c>chunkopaque.fsh</c>). That fade is what makes a grey
        /// "fog" band in distant forests and leaves a translucent gap over our LOD
        /// horizon. With the LOD always rendered right behind the real chunks the
        /// fade is counterproductive, so we set rgba.a = 1.0 — which also disables
        /// the sky tint (its fsh block only runs when rgba.a &lt; 0.999). Trade-off:
        /// real chunks now show a hard edge at the loaded boundary instead of
        /// fading (invisible while the LOD covers it; only the absolute world
        /// border over void would show a wall) and newly loaded chunks pop in
        /// rather than fade. Client-side, reversible; only applied in clipmap mode.
        /// </summary>
        public bool LodPatchTerrainEdgeFade { get; set; } = true;

        /// <summary>
        /// M3/P4c: width (blocks) of the dither cross-fade band at the real-chunk
        /// edge, applied by the <see cref="LodPatchTerrainEdgeFade"/> shader patch.
        /// VS keeps real chunks within a radial view-distance disc; with the engine
        /// fade gone that disc has a hard circular edge against the coarser LOD
        /// behind it. Over the outer <c>this</c> blocks of the disc the patched
        /// chunkopaque fsh ordered-dithers the real terrain away, dissolving it into
        /// the LOD (which is already drawn behind, thanks to the overlap) — no grey,
        /// no hard ring. Must stay well under <see cref="LodFogOverlapBlocks"/> so
        /// the LOD covers the whole band. 0 = hard edge (no dither, R4f behaviour).
        /// Wider = smoother but a larger noisy annulus; ~64–96 is a good start.
        /// </summary>
        public float LodEdgeFadeBlocks { get; set; } = 80f;

        /// <summary>
        /// M3/P4c: cull the LOD's underwater geometry where the real (transparent)
        /// water covers it. The LOD renders opaque in the Opaque stage; in the
        /// overlap ring the real water — being see-through — reveals the coarse LOD
        /// lakebed (reads as "x-ray tunnel networks") and the LOD's flat water
        /// surface (a lighter ring that tracks the camera). Confirmed via an
        /// LOD-off A/B: both vanish with the LOD disabled. So we discard LOD
        /// WATER-COLUMN fragments (mesher bit 12 = column whose top block is liquid)
        /// for <c>vXZDist &lt; viewDist * LodWaterCutoffFrac</c> — the inner zone
        /// where real water covers them — letting the real full-res lakebed/water
        /// show there instead. Tagging by water column (not a sea-level Y test)
        /// means it also works for upland lakes/rivers a few blocks above sea level.
        /// LOD land (the dither cross-fade) and the LOD water horizon beyond the
        /// real water are untouched. false = old behavior (LOD under real water).
        /// </summary>
        public bool LodCullUnderwaterInDisc { get; set; } = true;

        /// <summary>
        /// M3/P4c: fraction of view distance out to which underwater LOD is culled
        /// (see <see cref="LodCullUnderwaterInDisc"/>). Since R10 the real water no
        /// longer fades early — it renders opaque to its loaded chunk edge (≈ view
        /// distance) — so the LOD water must be culled all the way out to that edge,
        /// hence ~1.0 (the old 0.78 left a real-water-over-LOD band = the triangular
        /// overlap patches). Tune to (real chunk extent / view distance): too low →
        /// real water overlaps un-culled LOD (patches); too high → a gap ring where
        /// the LOD is culled past the real water. Values &gt;1.0 are allowed (reach
        /// past our view distance if the client loads real chunks further).
        /// Default 0.8: in practice the loaded real-water edge sits ~0.8·viewDist
        /// (the frontier falls short of the approved view distance), so 0.8 lands
        /// the cull on it — verified in portland2 at viewDist 512.
        /// </summary>
        public float LodWaterCutoffFrac { get; set; } = 0.8f;

        /// <summary>
        /// M3/P4c colour pass: override the LOD water colour as a hex RGB string
        /// (e.g. "2E6E78"; "#"/"0x" prefixes ok). The LOD water is a flat mesh
        /// colour with no fresnel/animation, so even VS's own water colour reads a
        /// bit off against the reflective real water at the seam; this lets you dial
        /// the teal to taste. Set "" for auto (the block's GetColor, else the
        /// liquid palette). Baked into the mesh, so it re-applies on RECONNECT (not
        /// the reload-shaders hotkey). Affects only blocks of material Liquid.
        /// Default "215044" (dark teal) verified to match real water at distance in
        /// portland2; tune per world/lighting.
        /// </summary>
        public string LodWaterColorHex { get; set; } = "215044";

        /// <summary>
        /// M2.9: hard cap on a player's server-side Pending column-push set.
        /// PushColumns runs an O(N) nearest-K scan over the whole Pending set
        /// every drain tick; left unbounded it grew to ~190k entries after
        /// ~15 min of walking (one re-add per detail-band edge crossed),
        /// pushing the scan to ~180 ms/tick (observed in server-main.log).
        /// Once Pending hits this cap, new rescan/peek adds are dropped; they
        /// re-add on a later rescan once the backlog drains below the cap, so
        /// chunks still stream — just more slowly under a pathological
        /// backlog. 0 = unbounded (old behavior). See
        /// doc/notes.lag-and-close-lod.md issue 1.
        /// </summary>
        public int LodMaxPendingPerPlayer { get; set; } = 30000;

        /// <summary>
        /// M2.10: when a player EDITS blocks, the affected column's detail-0 LOD
        /// is re-extracted from the LIVE chunk this many ms after the last edit
        /// (re-peeking would regenerate from worldgen and lose the edit). The
        /// debounce keeps an in-progress build from re-capturing every tick.
        /// </summary>
        public int LodChangeSettleMs { get; set; } = 1500;

        /// <summary>
        /// M2.10: max columns whose detail-0 is re-extracted per drain tick after
        /// edits. Bounds the main-thread re-extract cost so a bulk edit catches
        /// up over several ticks instead of stalling one.
        /// </summary>
        public int LodChangeRecaptureBudgetPerTick { get; set; } = 2;

        /// <summary>
        /// M2.10: max columns whose coarse summary is (re)computed per drain
        /// tick. Caps the previously-unbounded DrainDirty so a bulk change or a
        /// mass chunk-load can't process thousands of columns in one tick.
        /// </summary>
        public int LodChangeSummaryBudgetPerTick { get; set; } = 128;

        /// <summary>
        /// M2.8: how many blocks INSIDE the real-chunk disc the server emits
        /// LOD into. The default disc emit cutoff is `viewBlocks`; with this
        /// set to e.g. 128, the cutoff shrinks to `viewBlocks - 128`, so the
        /// server emits ~4 extra chunk-rings of LOD that overlap with VS's
        /// fog-fade band. The renderer's depth-bias-inversion threshold lives
        /// at ~0.85*viewBlocks, so without this overlap there's no LOD
        /// geometry to draw in the band where bias-inverted overdraw could
        /// replace the fog-colored real chunks. See doc/lod-overlap-plan.md
        /// for the full analysis. 0 = disabled (original M2.6e behavior).
        /// </summary>
        public int LodFogOverlapBlocks { get; set; } = 128;

        /// <summary>
        /// M2.9: blocks within which streamed/cached LOD is discarded in the
        /// fragment shader, so LOD is invisible in the player's vicinity and
        /// only the real chunks render up close. Re-introduces the near
        /// cutoff that M2.8 had pinned to 0. The default (400) sits well
        /// inside a normal real-chunk disc and below the fog-overlap band
        /// (~0.85*viewDist), so the distant LOD ring and the overlap band are
        /// unaffected; it only hides inner-disc LOD — stale `emitall` cache
        /// data, or cuboid columns overshooting real water/cliffs — that
        /// otherwise z-fights or floats over real terrain at close range.
        /// 0 = render LOD everywhere (old M2.8 behavior). See
        /// doc/notes.lag-and-close-lod.md issue 2 and doc/lod-overlap-plan.md.
        /// </summary>
        public int LodNearCutoffBlocks { get; set; } = 400;

        /// <summary>
        /// M2.8 experiment: when &gt; 0, the server emits LOD chunks for
        /// every chunk within this Chebyshev distance (in chunks) regardless
        /// of the real-chunk disc — so LOD streams inside the disc too,
        /// even where real chunks render the same XZ. Lets us see what the
        /// LOD-only horizon looks like over the entire 2048-block (64-chunk)
        /// neighborhood with real chunks rendered on top via positive bias.
        /// 0 = disabled (normal disc-cull behavior).
        /// Toggle live via `/topohorizon emitall N`.
        /// </summary>
        public int LodTestEmitAllRadius { get; set; } = 0;

        // --- M2.7 inspect mode (client-side, voxel data source only) ---------

        /// <summary>
        /// When true, the VoxelLodRenderer enters near-field inspect mode:
        /// the client walks its own loaded chunks within
        /// <see cref="LodInspectRadius"/>, extracts them on-device into
        /// LodColumnGrid form at <see cref="LodInspectDetail"/> detail, and
        /// renders them ON TOP of real chunks (LOD always wins the depth
        /// test in this mode). Lets you stand anywhere and judge whether
        /// the LOD mesher / downsampler produces correct-looking voxels at
        /// each detail level without waiting on server peek + push. The
        /// streamed LOD ring is suppressed while inspect mode is on.
        /// Toggle via `.topohorizon inspect on|off`. Default false.
        /// </summary>
        public bool LodInspectMode { get; set; } = false;

        /// <summary>
        /// Inspect mode: chunk-Chebyshev radius around the player to
        /// extract from. 16 chunks ≈ 512 blocks, comfortably under VS's
        /// typical view distance so all the chunks in the radius are
        /// already loaded as real chunks. Larger = more client-side
        /// extract cost per frame.
        /// </summary>
        public int LodInspectRadius { get; set; } = 16;

        /// <summary>
        /// Inspect mode: force every visible LOD chunk to render at this
        /// quadtree detail level. 0 = per-block (32x32 cols/edge); 1, 2,
        /// 3, 4 = progressively coarser (16, 8, 4, 2 cols/edge). -1 uses
        /// the distance-based selection from <see cref="LodDetailLevels"/>.
        /// Change via `.topohorizon inspect detail N`. Default 0.
        /// </summary>
        public int LodInspectDetail { get; set; } = 0;

        // --- M2.8 debug visualization toggles (client-side, voxel only) ----

        /// <summary>Hide side/bottom faces of LOD columns. Tests whether a
        /// visual artifact is caused by side geometry. Toggle via
        /// `.topohorizon dbg sides off/on`.</summary>
        public bool LodDbgHideSides { get; set; } = false;

        /// <summary>Force LOD to always win the depth test (like inspect mode,
        /// but for the streamed ring). Distance-bias smoothstep is pinned
        /// negative and side bias is disabled, so LOD covers real chunks
        /// wherever it exists. Toggle via `.topohorizon dbg over on/off`.
        /// </summary>
        public bool LodDbgOverdraw { get; set; } = false;

        /// <summary>Un-darken side/bottom faces in the fragment shader so all
        /// face types render at top-face brightness. Tests whether a
        /// "webby" pattern in the LOD is caused by the mesher's directional
        /// shading (top=1.0, NS=0.80, EW=0.65, bottom=0.45) rather than the
        /// underlying height-step geometry. Toggle via
        /// `.topohorizon dbg flat on/off`.</summary>
        public bool LodDbgFlatShade { get; set; } = false;

        /// <summary>M2.8 experiment: force every LOD face to a fixed positive
        /// depth bias so real chunks always win the depth test where they
        /// exist. Pairs with server's LodTestEmitAllRadius — when LOD streams
        /// inside the disc, this keeps the real chunks visible on top while
        /// LOD only shows in gaps real chunks don't cover. Toggle via
        /// `.topohorizon dbg realover on/off`.</summary>
        public bool LodDbgRealOverLod { get; set; } = false;

        // --- Camera zoom (spyglass-style FOV zoom; client-side) --------------

        /// <summary>
        /// Register the camera-zoom hotkeys (L toggle, [ out, ] in). The zoom works
        /// by driving VS's fieldOfView setting, so it needs no heightmap and no LOD
        /// data -- it loads independently of DataSource (see CameraZoomMod).
        /// false = don't register the keys at all.
        /// </summary>
        public bool ZoomFeatureEnabled { get; set; } = true;

        /// <summary>
        /// Least-zoomed FOV as a fraction of your normal FOV setting. When zoom is
        /// on, the widest it goes is round(yourFov * this), so there's always at
        /// least a slight zoom while active (0.95 = 5% in). Captured fresh from your
        /// current FOV each time zoom turns on.
        /// </summary>
        public float ZoomMinFovFactor { get; set; } = 0.95f;

        /// <summary>
        /// Most-zoomed FOV in degrees (the floor). 1 deg is an extreme telephoto for
        /// picking distant peaks out of the horizon. Clamped to &gt;= 1.
        /// </summary>
        public int ZoomMaxFovDegrees { get; set; } = 1;

        /// <summary>
        /// Proportional step per [ / ] press: each press changes FOV by
        /// max(1, round(currentFov * this)) degrees, so steps shrink as you zoom in
        /// (a natural, roughly-logarithmic feel). 0.15 = ~15% per press.
        /// </summary>
        public float ZoomStepFactor { get; set; } = 0.15f;

        /// <summary>
        /// Remember the zoom level across toggles within a session: re-enabling zoom
        /// returns to the last level instead of the gentle start. false = always
        /// start at the least-zoomed (ZoomMinFovFactor) end.
        /// </summary>
        public bool ZoomRememberLevel { get; set; } = true;

        /// <summary>True when this world drives the far horizon with the M3 clipmap
        /// renderer: clients read the node pyramid from disk, so the server skips
        /// the old summary/voxel streaming and the client skips the voxel store.</summary>
        public bool IsClipmap => string.Equals(DataSource, "clipmap", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Load the config from <see cref="ResolveConfigPath"/> under
        /// <paramref name="api"/>'s data path (writing the bundled default there on
        /// first run). Shared so the client store mod + server can read the same
        /// DataSource the renderer uses. Tolerant of // comments.
        /// </summary>
        /// <summary>Config file name (standalone mod → lives directly under ModConfig,
        /// named by modid).</summary>
        public const string ConfigFileName = "topohorizon.json";

        /// <summary>
        /// Resolve the config file path. The canonical location is
        /// <c>ModConfig/topohorizon.json</c> (this is a standalone mod). For backward
        /// compatibility we still READ the legacy <c>ModConfig/IWantRealisticWorlds/
        /// topohorizon.json</c> — where early builds put it, back when TopoHorizon shared
        /// a config folder with the IWRW/Topo mods it doesn't actually depend on — if the
        /// canonical file is absent, so existing worlds keep their tuning. Fresh installs
        /// (neither present) get the canonical path, so new writes land there. Single
        /// source of truth for all three loaders (this one + HorizonMod/HorizonServerMod).
        /// </summary>
        public static string ResolveConfigPath(ICoreAPI api)
        {
            string modConfig = api.GetOrCreateDataPath("ModConfig");
            string canonical = Path.Combine(modConfig, ConfigFileName);
            if (File.Exists(canonical)) return canonical;
            string legacy = Path.Combine(modConfig, "IWantRealisticWorlds", ConfigFileName);
            if (File.Exists(legacy)) return legacy;
            return canonical;
        }

        public static HorizonConfig Load(ICoreAPI api)
        {
            string configPath = ResolveConfigPath(api);
            string json = null;
            if (File.Exists(configPath)) json = File.ReadAllText(configPath);
            else
            {
                var asset = api.Assets?.TryGet(new AssetLocation("topohorizon:config/topohorizon.json"));
                if (asset != null)
                {
                    json = asset.ToText();
                    Directory.CreateDirectory(Path.GetDirectoryName(configPath));
                    File.WriteAllText(configPath, json);
                }
            }
            if (string.IsNullOrEmpty(json)) return new HorizonConfig();
            json = Regex.Replace(json, @"//.*$", "", RegexOptions.Multiline);
            try
            {
                var opts = new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                };
                return JsonSerializer.Deserialize<HorizonConfig>(json, opts) ?? new HorizonConfig();
            }
            catch (Exception ex)
            {
                api.Logger.Error("[TopoHorizon] Config parse error: {0}", ex.Message);
                return new HorizonConfig();
            }
        }
    }
}
