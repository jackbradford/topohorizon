# Full LOD Horizon Mod — Planning

**Status:** **Milestone 1 — heightmap LOD prototype — COMPLETE & validated
in-game 2026-05-28** (Phases 0–6). The full pipeline works end to end:
capture LOD from worldgen → persist → stream → per-tile mesh →
frustum-cull + evict, out to `LodChunkRadius`. The 2026-05-27/28
incident-01 work (GPU lockup + three near-field-gap layers + the
infinite-far frustum-plane fix) is resolved; see
`incident-01.full-lod-horizon.md` and Tribal knowledge. **Known
limitation:** M1 uses a single-height-per-column heightmap (`LodSummary`)
— it renders as a faceted triangle sheet and can't show overhangs, caves,
cliffs, or floating geometry. **The project now pivots to Milestone 2: a
faithful Distant Horizons reproduction — voxel-column LOD.** See "Project
North Star" and "Milestone 2" below. (Phase 1+ replanned 2026-05-25;
older sections kept for historical context, superseded where they
conflict.)

## Goals (codified 2026-05-25)

`topo-horizon` is a **generic Distant-Horizons-style LOD mod for Vintage
Story.** It is conceptually independent of the `topo` worldgen mod and
should work in any world, not just the Portland real-terrain one.

Hard constraints:

1. **The LOD reflects real generated block content, not a heightmap
   proxy.** If a player flattens a hilltop or builds a tower, both must
   appear from beyond chunk-render distance. This rules out the current
   DEM-driven `HorizonRenderer` as the long-term data source — its
   rendering plumbing transfers, but the input layer must change to
   per-chunk summaries derived from live block data, exactly the way DH
   does it in Minecraft.
2. **OSM and DEM data feed the `topo` worldgen mod, not this mod.** The
   `topo` mod should consume DEM heights + OSM landcover/buildings/water
   to place accurate biomes, surface blocks, buildings, and trees at
   worldgen time. After that, those are just regular VS blocks, and
   `topo-horizon` reads them the same way it would read any other world.
3. **Pre-generate the Portland region rather than approximate it.** The
   accurate-Portland world is created by running worldgen across the
   target bbox ahead of time (offline batch), then served from disk. The
   LOD layer captures summaries for those pre-generated chunks the same
   way it would for chunks generated during play.
4. **Two independent, user-configurable distance settings.** Vanilla VS
   already exposes a render-distance knob (`MaxChunkRadius`) controlling
   how far full-fidelity chunks load. `topo-horizon` adds a separate
   `LodChunkRadius` setting controlling how far the LOD layer extends.
   Both are configured independently. The LOD radius must be strictly
   greater than the vanilla radius (the LOD only shows past where chunks
   stop); if a user sets it lower, clamp to `MaxChunkRadius + 1` at
   startup and warn. Units: chunks, for symmetry with VS.

What this excludes:

- No OSM landcover sampling inside the LOD renderer. (OSM lives upstream
  in the `topo` worldgen path.)
- No DEM-as-LOD-shortcut for unexplored areas. The Portland region is
  pre-generated; everything else is genuinely unknown until generated.
- No real-world-Portland-specific code in `topo-horizon`. It should drop
  unchanged into any VS world.

## Project North Star — a faithful Distant Horizons reproduction

The end goal of `topo-horizon` is to reproduce **Distant Horizons** (the
Minecraft LOD mod) faithfully in Vintage Story: distant terrain rendered
as true low-detail **voxel geometry**, out to hundreds of chunks,
generated from live block content.

**Milestone 1 (Phases 0–6, complete) built the *pipeline*** — capture
from worldgen, persist, stream, per-tile mesh, frustum-cull/evict — but
took a **heightmap shortcut** for the data model: one surface height +
color per 8-block sample (`LodSummary`). That cannot represent overhangs,
caves, cliffs, or floating geometry, and renders as a faceted triangle
sheet. DH instead stores **vertical column segments** and renders
**boxes** — which is exactly why DH looks blocky/voxel and M1 looks
triangular.

### What "faithful" means — the DH pillars

| Pillar | Distant Horizons | Milestone 1 (now) | Milestone 2 (target) |
|---|---|---|---|
| Data model | multi-segment vertical columns (overhangs, caves, floating) | single height per column (heightmap) | multi-segment columns |
| Detail levels | quadtree mipmap, detail 0..N, downsampled | single resolution (8-block) | quadtree, distance-selected |
| Geometry | colored cuboids/quads, hidden-face culled | triangulated heightfield | cuboids + face culling |
| Lighting | block + sky light per data point, day/night | per-vertex color only | block + sky light, day/night |
| Storage | region files, per detail level | one fixed 96 B/chunk record | region + detail-level, variable-length |
| Range scaling | coarse-far / fine-near, seam-stitched | uniform detail, hard far edge | distance-based detail + seam stitch |
| Distant gen | configurable background worldgen | `PeekChunkColumn` ring (kept) | same, capturing full columns |

### Carries over from Milestone 1 — do NOT rebuild

- Server-side ring generation via `PeekChunkColumn(Terrain)` (Phase 5) —
  still how distant LODs are generated; M2 just extracts full columns
  instead of 16 heights.
- Client/server split, network push, batched initial sync (Phase 6).
- Per-tile `MeshRef` rendering framework + manual frustum culling
  (incl. the degenerate-far-plane fix) + working-set eviction (Phase 6).
- Per-world persistence model, deploy/test/debug workflow, the
  `.frustumtest` diagnostic.

### Gets replaced

- `LodSummary` (16 heights + 16 block ids) → vertical column-segment
  structure.
- Heightfield triangulation in `ChunkLodRenderer` → cuboid mesh
  generation with face culling.
- Single resolution → quadtree detail levels (downsample + distance
  select).
- `THLD` fixed-record store → region + detail-level, variable-length
  format.
- Color-only vertices → color + block/sky light.

## Milestone 2 — phased plan (DH-faithful voxel LOD)

### Storage & streaming architecture (confirmed 2026-05-29)

DH-faithful, adapted to VS:

1. **Detail-0 column grids are the source of truth**, stored
   **region-organized** on disk (region = 16×16 chunks; tunable — matches
   the M1 render tile size). A block edit invalidates only the affected
   column(s) / region.
2. **Coarse detail levels are computed lazily and cached**, not
   precomputed into a full on-disk pyramid. Detail 0 is the only
   authoritative on-disk data; coarse levels are derived from it. Chosen
   over an eager full pyramid because it gives the same client perf and
   wire size without the ~1.33× disk or precomputing levels no one views.
   - **Cache behind a seam.** The coarse cache is an internal server-side
     layer (`ICoarseCache`-style `TryGet/Put`, keyed by `(region,
     detail)`). First request downsamples + caches; repeats/other players
     hit it; an edit drops the region's cached coarse levels. Swapping the
     backend touches **neither the wire protocol nor the detail-0 store
     format** (the painful-to-change things), and the cache's own contents
     are **regenerable from detail-0**, so the backend is free to change.
   - **Default backend: memory LRU** (lean — no disk bloat; the only cost
     is a ms-scale async recompute on a cold miss / post-restart).
   - **Future toggle → disk-persisted backend** (config, e.g.
     `CoarseCachePersist`, default off): the DH-faithful end of the
     spectrum — survives restart, zero recompute, at the cost of disk that
     grows like DH's multi-GB `.sqlite`. **Deferred, not built now**:
     drop-in behind the seam when/if post-restart recompute is measured to
     be a problem. Implementing it early buys nothing measured and costs
     real complexity (coarse-grid serialization, cache-file format +
     versioning, disk-cache invalidation on edits, size/eviction).
     DH itself sits at this end — which is *why* its files balloon; we
     make it opt-in rather than mandatory.
3. **Serve the per-distance level**, streamed batched (<1 MB packets) +
   distance-prioritized (reuses the Phase 6 push). The client receives
   ready-to-mesh grids and never downsamples or holds detail-0 for distant
   areas. Per-distance selection + batching compound to keep the wire
   small even at a large radius.
4. **Extraction is event-driven (chunk gen/edit), rate-limited,
   incremental (re-extract only changed columns), and off the main
   thread** (snapshot block/light on the tick, downsample/coalesce on a
   worker) — so capture never stalls the server tick.

The client `VoxelLodRenderer` transitions from client-extracting loaded
chunks (the M2.3/M2.4 proof data source) to **consuming server-streamed
grids**, rendered *past* the real-chunk edge with the near cutoff restored
(no more overlay). The M2.3/M2.4 mesher + downsampler + detail-selection
are reused unchanged; only the data source swaps.

**Implementation note (2026-05-31):** the M2.5a/M2.5b paragraphs below
record where the actual ship matches or departs from the conceptual
architecture above. Two clarifications worth surfacing here:

- Pillar 2 (lazy coarse cache) — in a **single-player static** session
  every chunk is sent exactly once per detail, so the cache rarely hits;
  its real payoff is multi-player and detail transitions. The seam is in
  place either way.
- Pillar 4 (extraction *incremental on edits*) — **not yet implemented.**
  No edit path touches the column store today; will land naturally when
  block edits get wired up (no architectural change needed). Off-thread
  + rate-limited are implemented.

**M2.1 — Voxel-column data model. [DONE]** A column at (x,z) is a stack of
segments `{bottomY, topY, blockId, blockLight, skyLight}`. Captures
overhangs/caves/floating geometry; replaces `LodSummary` (added
alongside — M1 still runs until M2.2/M2.3 switch capture+render over).
Implemented in `src/LodColumns.cs`: `LodSegment` (Y range as a half-open
`[BottomY, TopY)`, blockId + block/sky light; color derived at render via
the M1 material palette), `LodColumnGrid` (a square grid at one detail
level, **CSR flat-packed** — all segments in one array, per-column offset
table; no per-column allocs, serializes directly for M2.5), and
`LodColumnGridBuilder` (filled column-by-column, row-major). Decisions:
**detail 0 = per-block** (BlockStep=1, 32 cols/axis per chunk); coarser
levels (M2.4) double the step; segment *coalescing* of like blocks is the
extractor's job (M2.2), the model just holds the result.

**M2.2 — Full-column extraction. [core DONE]** `HorizonServerMod.ExtractColumnGrid`
walks every (x,z) column of a chunk bottom→top across its sub-chunks
(`chunk.Data[(ly*32+z)*32+x]` after `Unpack_ReadOnly`), coalescing runs of
the same block id (air skipped) into `LodSegment`s, capturing block + sky
light (`Lighting.GetBlocklight/GetSunlight`) at the top of each run; sky-
exposed tops get full sky light. Returns a detail-0 `LodColumnGrid`.
Path-agnostic — both the live (`ChunkColumnLoaded`) and ring
(`PeekChunkColumn`) paths supply a chunk column. Validate with
`/topohorizon m2extract` (extracts the caller's loaded chunk; reports
cols/segs/non-empty/max-per-col/timing + the center column's segments, to
chat and the server log). **Deferred:** wiring into always-on capture —
lands with M2.5 (storage), so we don't do full-column reads with nowhere
to put the result. Color is still derived from block id at render (M1
palette); switching to stored/averaged color is M2.6.

**M2.3 — Cuboid rendering + face culling (near-field proof). [DONE]**
`LodColumnMesher` turns a grid into a box mesh: per segment, emit the 6
faces minus hidden ones — top/bottom culled against the adjacent segment
in the same column, sides culled where the neighbor column is solid across
`[BottomY, TopY)`. Flat directional-shaded color (top brightest) from the
M1 palette; vertices origin-relative. `VoxelLodRenderer` (config
`DataSource="voxel"`) client-extracts loaded chunks within
`VoxelProofRadius` (default 4) into grids (shared `LodColumnExtractor`),
meshes one per chunk, and draws them with the proven matrix/frustum
protocol (incl. the degenerate-far-plane skip). It's a **proof**: a small
negative depth bias overlays the boxes on the real chunks and there's no
near cutoff, so the blocky result (overhangs, cliffs, cave mouths) is
directly visible. Self-contained — duplicates the matrix/frustum helpers
so the stable M1 renderer is untouched (unify when M1 retires). GPU-safe:
face culling + small radius + 2-meshes/frame budget, mesh-once (no churn).
**Not the final pipeline** — M2.5 streams distant grids and renders past
the real-chunk edge; M2.4 adds detail levels so the radius can grow.

**M2.4 — Detail levels (quadtree) + distance selection. [DONE]**
`LodColumnDownsampler` builds coarser levels by quadtree downsampling —
each step merges 2×2 fine columns into one coarse column at 2× block
spacing (32→16→…→1 cols/chunk), keeping full Y resolution so silhouettes
and overhangs survive. M2.4 uses nearest-neighbor (SW sub-column);
averaging/majority is an M2.7 refinement. `VoxelLodRenderer` now picks a
per-chunk detail level by Chebyshev distance (detail 0 within
`DetailZeroRings`=2, +1 every `RingsPerLevel`=4, capped at `MaxDetail`=4),
extracts detail 0 then `DownsampleTo(detail)`, and re-meshes a chunk when
its level changes (budgeted). Far chunks become a handful of big boxes, so
the radius default rose 4→12 (still bounded by the client's loaded chunks
≈ view distance; beyond that is M2.5). **Load-bearing for feasibility** —
the pyramid is what makes the range affordable. Known cost: re-meshing on
detail change re-extracts the full chunk (~6 ms); caching detail-0 grids
to avoid that is an M2.7 optimization. Seam cracks between detail levels
are deferred to M2.6.

**M2.5 — Storage + network.** Staged so the *format and protocol* (painful
to change later) are right from the first cut, with performance layered on
after without rework. Implements the architecture above.

- **M2.5a — Real distant voxel LOD, end-to-end (simple).** The milestone
  that makes the LOD actually useful (renders *past* the loaded chunks).
  Split into two testable sub-steps (data path, then transport+render).
  - **M2.5a-i — server data path. [DONE, validated 2026-05-31]** `LodColumnGridMsg`/`LodRegionData`
    protobuf serialization (reused for disk + the M2.5a-ii wire);
    `LodColumnStore` — detail-0 grids keyed by chunk, grouped into
    16×16-chunk **regions**, LRU-resident with disk paging (full detail-0
    is GB-scale, can't be all-RAM like M1) + an in-memory presence index
    so the ring's ~260k `Has()` checks/scan stay O(1). `OnChunkPeeked`
    extracts the column grid into the store; the ring now **gates on the
    column store** so it regenerates columns (existing summary-only chunks
    re-peek — a one-time refill, hours for full radius, minutes for the
    near ring). Load/save on SaveGameLoaded/GameWorldSave;
    `/topohorizon m2store` validates (stats + serialize round-trip). M1
    capture/store kept intact alongside.
  - **M2.5a-ii — transport + render. [DONE, validated 2026-05-31]**
    `LodColumnBatch` network message; **downsample-on-send** (server
    downsamples the stored detail-0 to the client's per-distance level,
    batched <1 MB + distance-prioritized + 100-grid cap per drain tick);
    client column store; `VoxelLodRenderer` consumes streamed grids instead
    of client-extracting, **near cutoff restored** so boxes render only past
    real chunks. Two gotchas worth remembering:
    - **`LastApprovedViewDistance` is 0** in the common case where the
      server's approved view distance equals `ClientSettings.ViewDistance`
      (VS short-circuits `ClientWorldPlayerData.UpdateFromPacket` — verified
      in the decompile). The renderer uses
      `Math.Max(approved, desired, 256)` so the disc cull works either way.
    - **M2 streaming disc-skip ≠ M1 disc-skip.** The rescan's outer
      Euclidean skip stays at `sentRadius − 1` for the M1 fade-band
      overlap; the M2 streaming paths (rescan enqueue, peek-completion
      enqueue, push-time drop) use the tighter `sentRadius` (no overlap)
      via `IsInsideVoxelDisc` — matches the renderer's cull boundary so
      we don't ship chunks the client would immediately discard.
- **M2.5b — Serving + capture performance. [DONE, validated + loose-end-fix + polish 2026-05-31]**
  (no format/protocol change.) Landed in three layered commits; full debug
  iteration captured in `doc/lessons-m2.5b.md`, polish plan in
  `doc/m2.5b-polish.md`.
  - **Coarse cache behind a backend seam** (`ICoarseCache` in
    `LodCoarseCache.cs`), memory-LRU implementation
    (`MemoryCoarseCache`, 4096 entries, thread-safe). Skips the
    downsample for repeat/multi-player sends and the future disk-persist
    toggle (`CoarseCachePersist`, see architecture §2) drops in here
    without rework. **Note** the cache provides limited benefit for
    single-player static sessions because every `(cx, cz, detail)` is
    sent exactly once — its real payoff is multi-player / detail
    transitions / future block-edit invalidations.
  - **Extraction off the main thread.** `OnChunkPeeked` queues a
    `Task.Run`; the worker runs `LodColumnExtractor.Extract` (~6 ms),
    then the result goes through `columnStore.SchedulePut` (also off
    main thread — see next bullet). Peeked chunks are not touched by VS
    after `OnGenerated`, so concurrent read access is safe. Saves
    ~6 ms/peek of main-thread time (~140 ms/sec at saturated refill
    rate). Incremental re-extract on edits is **not** implemented (no
    edit path touches the column store yet); will land naturally when
    block edits get wired up.
  - **Async region loader + Put** (the M2.5b loose-end fix). Per-step
    profiling showed `columnStore.TryGet` was paging 22 MB region files
    synchronously on the main thread (`lookup=99% of PushColumns cost`).
    Fix: `LodColumnStore` is now thread-safe (single internal lock); a
    single worker thread drains a `ConcurrentQueue<WorkItem>` of region
    *loads* (from PushColumns misses) and region *puts* (from extract
    writebacks). PushColumns uses `TryGetIfResident` (no disk) +
    `ScheduleLoad` on miss — entries that hit non-resident regions stay
    in `Pending` for a future tick. `OnChunkPeeked`'s writeback calls
    `SchedulePut` directly from the worker. **`MaxResidentRegions`
    bumped 64 → 256** (~5.6 GB ceiling). Result: server-overload
    warnings eliminated, drain ticks consistently <100 ms.
  - **Client-side LRU** (M2.5b polish). `HorizonClientStoreMod.columns`
    bounded at 8192 entries; eviction picks Chebyshev-furthest from
    camera. New `ColumnsEvicted` event so `VoxelLodRenderer` disposes
    the corresponding `MeshRef`s. Stops the 65 MB+ session-long growth
    for a far-wandering player.
  - **`pendingExtracts` high-water alarm** (M2.5b polish). Warns once
    when the off-thread extract queue depth crosses 100, with a 60 s
    cooldown. Silent in normal operation; surfaces a regression if the
    worker pool falls behind the peek rate.

**M2.6 — Seam stitching + lighting/color fidelity. [DONE 2026-05-31, pending in-game validation]**
Landed in four self-contained commits — each ships one of the M2.6
fidelity pillars and can be reverted independently.

- **M2.6a — cross-chunk seam stitching (`e6776ca`).** The mesher now
  accepts the 4 cardinal-direction neighbor grids and consults them
  when culling edge-column side faces. A new cross-detail-aware
  `SolidInRect` helper walks every neighbor column whose footprint
  overlaps the face and culls only if all of them cover the segment's
  `[BottomY, TopY)` — so same-detail seams no longer z-fight (both
  sides were emitting the same face) and detail-level transitions no
  longer crack (the coarse chunk's face now culls against all the
  finer neighbor columns it spans). Missing neighbors stay null →
  mesher conservatively emits, so partial-store states are visually
  graceful. `VoxelLodRenderer.OnColumnsUpdated` marks each new
  arrival's 4 already-meshed neighbors dirty so their seam faces
  re-cull against the new neighbor; chunks not yet meshed pick up the
  new neighbor on their first mesh.
- **M2.6b — block + sky light, day/night (`efb38d2`).** The
  already-captured `LodSegment.BlockLight`/`SkyLight` (from M2.2)
  now ride the mesh as a per-vertex packed `uint` Flags attribute (5
  bits each, matching VS's `MaxLightLevel`=32). The fragment shader
  picks `max(sky*dayBrightness, block)` with a small ambient floor;
  `dayBrightness` is read every frame from
  `capi.World.Calendar.DayLightStrength`/`MoonLightStrength`, so the
  LOD dims and brightens in sync with the rest of the sky. The
  directional shade (top/bottom/NS/EW) baked into the vertex color is
  preserved and now reads as proper ambient occlusion under the
  lighting term.
- **M2.6c — majority-vote downsample (`abf5d04`).** Replaces the M2.4
  SW-nearest pick with a surface-block majority vote across the source
  2^L × 2^L footprint. Each source column votes its topmost segment's
  block id; the winner becomes the coarse cell's surface signal, and
  the coarse column inherits the SW-most source column matching the
  winner so the full Y profile (overhangs, cliffs) survives. Outlier
  blocks (a single leaf sticking up out of a stone hill) no longer
  paint the whole coarse cell. Deterministic lower-id tiebreaker
  keeps coarse cells stable when surface votes tie. Cost stays in
  the same envelope as the M2.5b instrumentation — `lookup` (region
  paging) is still the dominant `PushColumns` cost, not the
  downsample.
- **M2.6d — block-color fidelity + VS fog (`adf44fb`).** Color comes
  from `Block.GetColor(capi, pos)` (the texture-averaged + climate/
  season-tinted pixel VS uses for the world map) instead of the M1
  `EnumBlockMaterial` palette, with a per-chunk `int → int` cache so
  each unique block id only resolves once per chunk; climate is
  sampled at the chunk-center column at sea level. The renderer's
  shader now reads `capi.Render.FogColor`/`FogMin`/`FogDensity` each
  frame and applies the standard.fsh distance-fog formula
  (`1 - 1/exp(min(250, depth) * fogDensity) + fogMin`) in the
  fragment stage, so distant LOD hazes out to the same blue-grey
  horizon as real chunks instead of staying saturated all the way
  out. The old palette is kept as the fallback for textureless
  blocks (zero color). Height-based flat fog (the second
  `getFogLevel` term) is **not** yet replicated — only visible in
  heavy ground-fog conditions and a candidate for M2.7 polish.

**Not yet covered (deferred to M2.7).** Per-Y averaged light during
downsample (M2.6c uses the chosen source column's lights wholesale);
flat-fog height term; greedy meshing of long same-block segments;
detail-0 grid cache to avoid re-extracting on detail-level transitions.

**M2.7 — Distant-gen parity, polish, retire M1.** Configurable distant-gen
feature level (cf. DH generation modes); fold the offline pre-gen (old
Phase 7) into the region store; perf tuning (greedy meshing, buffer
pooling, per-frame budgets, detail-0 grid caching to cut re-extract on
detail change); optionally ride `IStandardShaderProgram` for free
lighting/fog. **Retire the M1 heightmap path** (`ChunkLodRenderer`,
`LodSummary`, `LodSummaryStore`/`THLD`, the client-extract proof source)
once the voxel LOD is feature-complete and validated, and unify the
duplicated matrix/frustum helpers.

> The old Phase 7 (offline pre-gen) and Phase 8 (polish) are **absorbed
> into M2.5 / M2.7** — they now target the voxel model, not the heightmap.

## Architecture (revised 2026-05-25 — Milestone 1 / heightmap)

### Data layers

| Layer | Source | Produced when | Stored where |
|---|---|---|---|
| Block grid (truth) | VS worldgen + player edits | At chunk generation + on block change | VS save |
| Per-chunk LOD summary | Walk top of column for each chunk | At chunk gen + on block change | Sibling cache file (`<world>/topo-horizon.lod`) |
| LOD pyramid (mip levels) | Aggregate 2×, 4×, …, 32× | When a summary is written/updated | Same cache file |
| Tile meshes | Build from summaries at the right pyramid level | When camera enters a tile's render distance | GPU buffers, evicted by distance |

### Per-chunk summary format (v1 sketch)

For one chunk column, store an N×N grid of `(height: short, surfaceBlockId:
short)` samples. N=4 → 16 samples × 4 bytes = 64 B per chunk. Small enough
to keep millions in RAM, large enough to capture silhouette and color
variation worth rendering at distance.

For pyramid level k (cells span 2^k × 2^k chunks), aggregate by:
- height: `max` for silhouette-preserving (sharp mountains), `mean` for
  smooth — taste call, possibly tunable.
- color: dominant block's surface color, or weighted blend for soft
  transitions.

The summary intentionally does **not** capture overhangs, caves, or block
depth below the top surface. DH calls these out as known limitations of the
technique; same caveats apply.

### Server vs client split

- **Server (authoritative):** walks each chunk at generation time, emits
  the summary, persists to the cache. On block-change events, re-emits the
  affected chunk's summary. Streams summaries to clients on demand.
- **Client:** receives summaries from the server, holds a sliding window
  in RAM around the camera, rebuilds tile meshes as the window slides. In
  single-player, server and client are the same process and the "network"
  is a function call.

### Pre-generation tool

An admin command on the server side that, for a configured bbox:
1. Iterates chunk coords in the bbox.
2. Forces worldgen for each chunk it visits (the same code path that
   normally runs when a player approaches).
3. Captures the LOD summary (same code path as live capture).
4. Optionally unloads the chunk immediately so we don't OOM.
5. Logs progress; resumes cleanly after a crash or restart.

Portland 20×20 km at 32 m chunks = ~390k chunks. Real chunk-gen timing
needs measurement; assume an overnight-to-multi-day batch for first pass.

## Motivation

VS's chunk-based rendering limits draw distance to whatever fits in RAM at
the chunk granularity (~32k blocks per chunk + ~50–150 KB per loaded
sub-chunk). At the 1 m/block scale our `topo` mod uses, that caps comfortable
view distance around 1–2 km, well short of what's possible in reality —
you can see Mt. Hood from 80 km away, Council Crest from the Vancouver
waterfront 5 km away, the Tualatin Mountains across half the metro. Inside
VS, the "void" past view distance breaks immersion and erases the sense of
scale that the 1 m/block project was about in the first place.

The 90s/2000s solution is **level of detail**: render distant terrain at
coarse resolution as a single mesh, behind the actual loaded chunks. The
viewer's eye fills in detail it can't actually see anyway.

## Real-world precedent

### Distant Horizons (Minecraft Java)

- <https://gitlab.com/distant-horizons-team/distant-horizons>
- Pre-generates simplified "LOD chunks" (32×32 columns aggregated into 1
  vertex, plus a few hierarchical levels of detail) and renders them as a
  separate mesh past vanilla view distance.
- Effective rendering range: 1024+ chunks (~16 km) at modest GPU cost.
- Architecture:
  1. Periodic background generation of LOD chunks from real world data
  2. Hierarchical LOD selection per camera distance
  3. Single-pass mesh upload to GPU
  4. Custom shader that does the lighting/coloring
  5. Depth-test against the real world so far chunks appear behind real
     ones automatically
- Stores LODs in a separate database file alongside the world.

### Other long-distance terrain tricks

- **Skyrim / Cyberpunk:** chunk LOD + impostor billboards for distant
  objects. Pre-baked at world creation.
- **Microsoft Flight Simulator (early to current):** tile pyramids with
  bilinear-sampled heightmap textures rendered as 2D quads with
  vertex-shader displacement.
- **European Air War, descent-tree etc. (the chat reference):** scripted
  approximation of object counts. The Skyrim/MSFS approach is closer to
  what we want here.

The terrain-mesh approach is the dominant pattern.

## VS API — known good (from examples)

Examples studied:
- `reference/vsmodexamples/Code Mods/old_code_mods/ScreenOverlayShaderExample/`
- `reference/vsmodexamples/Code Mods/old_code_mods/BackpackRenderer/`

### `IRenderer` interface

```csharp
public class MyRenderer : IRenderer
{
    public double RenderOrder { get; }   // sort within stage. Conventions vary; later = on top.
    public int RenderRange { get; }      // culling distance in chunks. 99 = "always render".

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage) { ... }
    public void Dispose() { ... }
}
```

Register from the client side ModSystem:

```csharp
api.Event.RegisterRenderer(myRenderer, EnumRenderStage.Opaque);
// or:
api.Event.RegisterRenderer(myRenderer, EnumRenderStage.AfterFinalComposition);
```

A renderer can be registered to multiple stages (BackpackRenderer registers
for `Opaque`, `ShadowFar`, and `ShadowNear` to cast shadows).

### `EnumRenderStage` values seen in examples

- `Opaque` — solid terrain/blocks pass. **Most likely target for our LOD mesh.**
- `ShadowNear` — near shadow-map pass
- `ShadowFar` — far shadow-map pass
- `Ortho` — 2D / HUD pass (no perspective)

The full enum is in the API DLL (verified by decompile). For
`topo-horizon` LOD geometry, `Opaque` is the right target — depth-tested
against chunks, which is the behavior we want.

### Mesh API

```csharp
MeshData mesh = new MeshData(vertexCount, indexCount);
// populate mesh.xyz, mesh.Rgba, mesh.Indices, etc.

MeshRef gpuMesh = api.Render.UploadMesh(mesh);

// each frame:
api.Render.RenderMesh(gpuMesh);

// cleanup:
api.Render.DeleteMesh(gpuMesh);
// or: gpuMesh.Dispose();
```

`MeshData` is in-memory CPU vertex data. `MeshRef` is a GPU buffer handle.
Upload once, render many times.

### Shader API

```csharp
IShaderProgram prog = api.Shader.NewShaderProgram();
prog.VertexShader   = api.Shader.NewShader(EnumShaderType.VertexShader);
prog.FragmentShader = api.Shader.NewShader(EnumShaderType.FragmentShader);
prog.VertexShader.Code   = "#version 330 core …";
prog.FragmentShader.Code = "#version 330 core …";
api.Shader.RegisterMemoryShaderProgram("mymod", prog);
prog.Compile();

// each frame:
prog.Use();
prog.Uniform("time", elapsed);
prog.UniformMatrix("modelViewProj", mvp);
api.Render.RenderMesh(gpuMesh);
prog.Stop();
```

VS uses OpenGL 3.3 core (examples use `#version 330 core`). The standard
shader is exposed as `IStandardShaderProgram` via
`rpi.PreparedStandardShader(x, y, z)` and provides
`ModelMatrix`, `ViewMatrix`, `Tex2D`, etc. setters — we can probably ride on
that for a first prototype, then write a custom shader if we want fancier
lighting.

### Coordinate system / matrices

From `BackpackRenderer`:

```csharp
float[] viewMatrix = new float[16];
for (int i = 0; i < 16; i++) viewMatrix[i] = (float)api.Render.CameraMatrixOrigin[i];

prog.ModelMatrix = modelMat;
prog.ViewMatrix  = viewMatrix;
```

`CameraMatrixOrigin` is the camera (view) matrix. For our LOD mesh we want
to render at world position — we'll build a model matrix that places the
mesh at the heightmap's world origin (`worldOriginX`, `worldOriginZ`).
Math via `Mat4f.Translate`, `Mat4f.Scale`, etc.

### Reload-on-resource hooks

`api.Event.ReloadShader` fires when the user does in-game shader reload
(useful while iterating). Re-build the program inside.

## VS API — sparse documentation

The official VS wiki has almost nothing on the rendering API. All practical
knowledge in this project came from the in-tree code examples and
decompiling the API/Lib DLLs with `ilspycmd`. The decompile recipe and
canonical source pointers live in `doc/notes.custom-mesh-rendering.md`.

## Decisions / defaults (current)

- **Mod name:** `topo-horizon`. Universal (client + server). No code
  coupling to the `topo` worldgen mod.
- **Render stage:** `Opaque` (depth-tested against real chunks, with a
  small clip-z bias so LOD loses to chunks at the same world position;
  see `doc/notes.custom-mesh-rendering.md`).
- **Data source:** per-chunk summaries derived from real generated
  blocks. No DEM/OSM shortcuts in the LOD path.
- **Summary v1:** 4×4 grid of `(height, surfaceBlockId)` per chunk
  (64 B/chunk). Aggregate up the pyramid by `max(height)` for
  silhouette, dominant block for color.
- **Tile size:** 8×8 chunks (~256 m per tile) for v1. One `MeshData` /
  `MeshRef` per tile.
- **Pyramid levels:** 2×, 4×, 8×, 16×, 32× chunk spacing. Tile picks a
  level by camera distance.
- **Distance settings.** Two independent user knobs, both in chunks:
  - VS's `MaxChunkRadius` (`serverconfig.json`, already exists) — how
    far full-fidelity chunks render.
  - `LodChunkRadius` (new, in `HorizonConfig`) — how far the LOD layer
    renders past the vanilla chunks. **Default: 256 chunks** (≈ 8 km at
    VS's 32 m chunk spacing). Clamped to `MaxChunkRadius + 1` at
    startup if the user sets it lower, with a warning logged.
- **Pre-gen for Portland:** bbox-driven server admin command,
  idempotent, resumable.

## Milestone 1 — phased build plan (heightmap prototype, Phases 0–6, COMPLETE)

> This is the **completed Milestone 1** track. It validated the
> capture→persist→stream→render→cull pipeline on a heightmap data model.
> Milestone 2 (above) rearchitects the data model and rendering toward a
> faithful Distant Horizons reproduction while reusing this pipeline.

**Supersedes the old 6-phase DEM-driven plan that lived in this section.**
The original phases 1–3 (load heightmap, build mesh, gradient color) are
done as Phase 0 below. The original phases 4–6 are obsolete; the new plan
pivots the data source from DEM to per-chunk summaries.

### Phase 0 — DEM-driven prototype (done)

DEM-driven mesh renders correctly at LOD distance, with the depth-buffer
interaction (LOD-loses-to-chunks bias + far-plane clamp) nailed down.
Knowledge captured in `doc/notes.custom-mesh-rendering.md`. The current
`HorizonRenderer` serves as the rendering scaffold; its mesh-building
input is the part that changes from here on.

### Phase 1 — Summary capture (server-side) (done)

- New ModSystem `HorizonServerMod` in the same `topo-horizon` project,
  `ShouldLoad` server-only.
- Hook `sapi.Event.ChunkDirty` (inherited from `IEventAPI`). Single
  event covers all three cases via `EnumChunkDirtyReason`:
  - `NewlyCreated` / `NewlyLoaded` — initial summary write.
  - `MarkedDirty` — invalidate + recompute. Fires for player edits,
    explosions, fluid spread, plant growth — every path through
    `ServerWorldMap.MarkChunkDirty`. (Threading: main server thread,
    verified in `ServerWorldMap.cs:307-317`.)
- Coalesce dirty events: stash chunk coords in a `HashSet`, drain on a
  short timer (start with 100 ms) so a tick with many block changes per
  chunk recomputes that chunk's summary once.
- Sample 4×4 per chunk using `chunk.MapChunk.RainHeightMap`
  (precomputed `ushort[32*32]` of top non-rain-permeable block Y).
  Block IDs via `sapi.World.BlockAccessor.GetBlockId(pos)`.
- Persist as a single binary file at
  `sapi.GetOrCreateDataPath("topo-horizon/" + sapi.WorldManager.SaveGame.SavegameIdentifier) + "/summary.lod"`.
  (VS's public API doesn't expose the savegame's own directory, so we
  namespace by `SavegameIdentifier` GUID under the VS data dir instead
  of literally adjacent to the `.vcdbs`. Same per-world isolation, no
  save-file bloat, dumpable with `xxd`.)
- Format v1: 16 B header (magic + version + count), then records of
  `[chunkX:int, chunkZ:int, heights:16×ushort, ids:16×int]` (104 B
  each). Whole-file rewrite on `GameWorldSave`. Load on
  `SaveGameLoaded`.
- Verification: in-game chat command `/topohorizon dumpsummary <cx> <cz>`
  prints the 4×4 heights + block IDs for one chunk so we can eyeball
  against what the world actually shows.

### Phase 2 — Summary → mesh, on the client (done)

- Replace `HorizonRenderer`'s DEM mesh build with a summary-driven one.
  Same `MeshData`/shader/render protocol; different vertex generation.
- One render tile per N×N chunks (start N=8 → 256 m tiles).
- Build a tile's mesh on demand once its summaries are available; cache
  the `MeshRef`.
- Verify: build a tower, fly past chunk-view-distance, look back — the
  tower must be visible in the LOD.

### Phase 3 — Network path

- Server streams summaries to clients for the area around them, well
  beyond the chunk-view radius. Use VS's `IServerNetworkChannel` /
  message API.
- Client buffers received summaries, builds tiles, renders.
- Send full summary set for the area on join; deltas after.
- In single-player, the "network" reduces to in-process method calls.

### Phase 4 — LOD pyramid

- On summary write, also produce coarsened mip levels (2×, 4×, 8×, 16×,
  32× chunk spacing).
- Renderer picks the pyramid level per tile based on camera distance.
- Result: silhouette monotonically refines as the player approaches a
  distant feature, the way DH does.

### Phase 5 — On-demand LOD-ring chunk gen

The "extension of vanilla render distance" behavior: every connected
player has a ring of un-summarized chunks between `MaxChunkRadius` and
`LodChunkRadius` that we eagerly generate, without waiting for the
player to actually explore there. Mirrors Distant Horizons' own
pattern.

Load-bearing API (verified 2026-05-26):
`sapi.WorldManager.PeekChunkColumn(cx, cz, ChunkPeekOptions { UntilPass
= EnumWorldGenPass.Terrain, OnGenerated = ... })`.

- Runs full server-side worldgen up to but not past the **Terrain**
  pass: 3D rock terrain + rock strata + caves + soil/gravel/sand/grass
  layers. Skips `TerrainFeatures` (lakes, deposits, structures),
  `Vegetation` (trees, shrubs, rivulets), `NeighbourSunLightFlood`,
  `PreDone` (creatures). Those late passes are the bulk of worldgen
  cost and we don't capture them at 4×4 resolution anyway.
- Generated chunks are *discarded immediately* — they never enter the
  loaded-chunks list, no memory pressure. (Doc: "completely bypassing
  any existing world data and caching methods... without keeping it in
  the list of loaded chunks.")
- A chunk later actually approached by a player fires
  `ChunkDirty(NewlyCreated)` through the normal path, and our existing
  capture re-emits the summary with the *full* data (vegetation,
  features, edits). Self-healing.

Measured throughput on dev box (`/topohorizon benchmark`, 2026-05-26):

| N    | total   | ms/chunk | chunks/sec |
|------|---------|----------|------------|
| 20   | 874 ms  | 43.7     | 22.9       |
| 100  | 4731 ms | 47.3     | 21.1       |
| 500  | 21.2 s  | 42.4     | 23.6       |

Stable ~43 ms/chunk, ~23 chunks/sec — VS's worldgen parallelism
saturates by N=20. For `LodChunkRadius = 256` (ring ≈ 200k chunks):
- Saturated: ~2.4 hr wall-clock.
- 10 chunks/sec budget (leave headroom for normal gameplay): ~5.5 hr.

Architecture:
- Single global candidate queue, sorted by minimum chunk-Chebyshev
  distance to any connected player.
- Per-tick drain at a rate-limited budget (default `10` chunks/sec,
  configurable). Pop the closest candidate, fire
  `PeekChunkColumn(Terrain)`, mark in-flight. The existing
  `OnGenerated` → `TryComputeSummary` → `Put` → broadcast path takes
  over from there.
- Re-scan ring per connected player every N seconds (default `30`s,
  configurable). Enqueue chunks in `(MaxChunkRadius, LodChunkRadius]`
  that are not in the store and not in-flight.
- On disconnect: drop re-scans for that player. Keep running for any
  remaining connected players. Empty server → queue idles.
- No eviction needed server-side: generate, capture, discard. Disk
  store grows monotonically; bounded by `LodChunkRadius²` per player.

New config (`HorizonConfig`):
- `LodGenChunksPerSec` (default 10) — server gen budget.
- `LodGenRescanIntervalSec` (default 30) — per-player ring re-scan
  cadence.

For minimum viable v1, `LodChunkRadius` is hard-coded to 256; Phase 6
moves it to `HorizonConfig` with validation and exposes the knob.

**Inner boundary (as built, post-incident-01):** the ring-skip is gated
per-player on `IServerPlayer.CurrentChunkSentRadius` (the player's actual
loaded radius), NOT the server's `MaxChunkRadius` — gating on the config
max left an ungenerated annulus when the player's view distance was
lower. The skip is **circular** (`dx*dx + dz*dz <= maxR*maxR`), matching
VS's Euclidean view-distance culling; a Chebyshev-square skip left the
square's corners uncovered (the NW/NE triangular voids). Two capture
gaps were also closed: hook `ChunkColumnLoaded` (disk-loaded columns
don't fire `ChunkDirty`) and a 60 s `lodInFlight` timeout (a peek whose
`OnGenerated` never fires would leak forever). See incident-01.

Verification:
- Connect, stand still. `/topohorizon stats` count should grow at
  roughly the configured rate without exploring.
- LOD mesh should visibly extend outward into never-visited area
  over the course of a session.
- Combines with Phase 7 (offline pre-gen): the bulk of a known
  region gets baked offline; on-demand fills any gaps and handles
  unknown worlds.

### Phase 6 — Streaming + culling + correct near-field transition

Builds on the per-tile `MeshRef` structure introduced in the incident-01
fix (`2200f48`); see `doc/incident-01.full-lod-horizon.md`.

**`LodChunkRadius` + `MaxChunkRadius` wiring**
- Wire up the `LodChunkRadius` config knob (`HorizonConfig`). At
  startup, validate against VS's `MaxChunkRadius` (clamp + warn if
  `LodChunkRadius <= MaxChunkRadius`); this is the bound the rest of
  this phase uses, replacing the hard-coded value used in Phase 5.
- **Resolve the `MaxChunkRadius` knob (folded in from loose-end #2).**
  Right now `serverconfig.json` has `MaxChunkRadius: 48`, which the ring
  logic no longer reads (it gates on per-player `CurrentChunkSentRadius`)
  but which still lets clients *request* an expensive 48-ring view
  distance. Decide and implement: either (a) leave it and just document
  that LOD coverage tracks the player's actual sent radius regardless, or
  (b) clamp/advise a saner `MaxChunkRadius` for topo worlds. At minimum,
  log the effective `MaxChunkRadius` and each player's sent radius at
  startup so the relationship is visible. No code currently depends on
  the value, so this is config hygiene, not a correctness fix.

**Batched server→client streaming (folded in from loose-end #1)**
- The `PlayerNowPlaying` initial sync currently sends the *entire* store
  in one packet (`HorizonServerMod.OnPlayerNowPlaying`). At Portland
  scale that's ~20 MB, which exceeds VS's non-creative packet cap
  (`MaxPacketSize = 1_000_000`; `int.MaxValue` only in creative — see
  `VintagestoryLib` `DisconnectForBadPacket`). It works today only
  because testing is in creative. **Split the initial sync into bounded
  batches** (target well under 1 MB each; a `LodSummaryBatch` record is
  ~12 B serialized, so ~50k chunks/MB → chunk at e.g. 20k summaries per
  packet) sent across several ticks. The incremental `dirtyForPush` path
  is already small-batch and fine.
- While here, consider a per-player area subscription so a joining client
  isn't sent the whole store regardless of where it is — relevant once
  `LodChunkRadius` is large or multiple players are spread out.

**Streaming + culling (per-tile)**
- Client-side: maintain a resident working set of tile meshes around
  the camera out to `LodChunkRadius`.
- Frustum-cull off-screen tiles per frame (skip `RenderMesh` for tiles
  whose bounds are outside the view frustum).
- Evict tiles past `LodChunkRadius` to bound GPU memory.
- Trigger upload/rebuild as the camera crosses tile boundaries.

**Correct near-field LOD/real-chunk transition.** The near-field
boundary is now resolved and verified **circular**: VS culls/renders
real chunks by squared distance (`FrustumCulling.ViewDistanceSq =
vd*vd + 400`), so real coverage is a disc of radius = view distance. As
of the incident-01 fixes both sides already match that disc — the client
`nearCutoff` is circular (`length(viewPos.xz)`), and the server ring-skip
is circular (`dx*dx + dz*dz <= maxR*maxR`, gated on
`CurrentChunkSentRadius`). The earlier "match a Chebyshev square" plan
was wrong; do NOT reintroduce a square test. Remaining polish here:
- **Cull, don't discard.** Skip drawing whole tiles that fall entirely
  inside the real-chunk disc rather than relying on per-fragment
  `discard` — exact and cheaper. Tiles straddling the boundary keep the
  fragment test for the partial edge.
- **React at runtime.** Re-read view distance when the player changes it
  mid-session (settings-change event or per-frame read) so both the
  cutoff and the ring-skip track live rather than being fixed at connect.
- Stretch: query VS for the *actual* loaded-chunk extent rather than
  assuming a perfect disc from view distance, to stay correct at world
  edges and in partially-loaded regions.

### Phase 7 — Pre-generation tool (offline batch)

- Admin command `/topohorizon pregen <bbox>` (or modlauncher tool) that
  drives `PeekChunkColumn(Terrain)` across the configured area at full
  throughput, capturing summaries via the Phase 1 path.
- Idempotent: skip chunks already in the store.
- Survives restart cleanly, logs progress, produces a final report.
- For the Portland 20×20 km bbox at ~23 chunks/sec saturated, expect
  ~5 hour wall-clock on the dev box. Overnight job.
- Distinction from Phase 6: Phase 6 is *continuous, per-player,
  rate-limited during play*. Phase 7 is *one-shot, bbox-scoped,
  full-throughput* — for cold-starting a known region before play.

### Phase 8 — Polish

- Lighting / fog / time-of-day parity with chunks. Probably ride
  `IStandardShaderProgram` if the vertex layout permits; otherwise sample
  VS's lighting uniforms from our custom shader.
- Edge fade between LOD and real chunks (mostly already working, retune
  against summary-driven geometry).
- Profile and tune tile size, pyramid depth, vertex format.

## Open design questions (current)

- ~~**Summary cache format.**~~ RESOLVED: sibling binary file
  `<world>/topo-horizon/<saveUUID>/summary.lod` (`THLD` header + 104 B
  records; see `LodSummaryStore`). Saved on `GameWorldSave`.
- ~~**Server → client streaming protocol (M1).**~~ RESOLVED: push. Full
  store on `PlayerNowPlaying`, batched in 8 k-summary slices
  (`InitialSyncBatchChunks`) across drain ticks to stay under VS's 1 MB
  non-creative packet cap; incremental `dirtyForPush` batches as chunks
  are captured/generated.
- ~~**M2 column-grid streaming protocol.**~~ RESOLVED: `LodColumnBatch`
  protobuf wire format. Per-player `Pending` queue + per-drain-tick
  100-grid cap; downsample-on-send to per-distance target detail;
  distance-prioritized via top-K heap. See `HorizonServerMod.PushColumns`.
- ~~**M2 region paging strategy.**~~ RESOLVED: 256 LRU-resident regions
  bounded by `MaxResidentRegions`; async load/put worker via
  `LodColumnStore.ScheduleLoad`/`SchedulePut` so disk I/O never blocks
  the main tick. See M2.5b paragraph.
- **Block → LOD color mapping.** Current: `EnumBlockMaterial` → palette
  in `ChunkLodRenderer.ColorFor`. Good enough; refine to texture-averaged
  colors later if it matters. Texture averaging is closest to truth but
  needs textures resident on the client.
- **Pyramid aggregation knobs.** `max(height)` preserves silhouette;
  `mean(height)` smooths. Likely a tunable blend, or `max` at deep
  pyramid levels and `mean` near.
- **Standard shader vs custom.** Riding `IStandardShaderProgram` would
  give lighting/fog/time-of-day for free if the vertex layout permits.
  Phase 0 used a custom shader because we hadn't proven the std-shader
  path; worth retrying now that the basics work.
- ~~**Frustum culling.**~~ RESOLVED: IRenderer meshes are NOT auto-culled
  (we call `RenderMesh` per tile), so we cull manually — extract planes
  from our own `proj·modelView`, positive-vertex AABB test per tile. See
  the far-plane gotcha in Tribal knowledge.
- **Pre-gen performance.** Real chunks-per-second rate on the dev box
  determines whether the Portland bbox is an overnight job or a
  multi-day batch.
- **Mod compatibility.** Coexistence with other LOD mods (if any exist
  for VS) — probably fine, both would over-render. Worth noting in mod
  description.

## Tribal knowledge (recovered from May 2026 sessions)

Practical gotchas that aren't in VS's docs or examples and that took real
debugging to find:

- **ModInfo for client-only-but-multiplayer-tolerant:** `side: "Universal"`,
  `requiredOnClient: true`, `requiredOnServer: false`. Without
  `requiredOnServer: false`, VS auto-disables the mod when connecting to
  a server that doesn't have it installed.
- **VS uses an infinite-far projection → degenerate far plane.** The
  client projection matrix is `m[10]=m[11]=-1, m[15]=0` (far plane at
  infinity). Gribb-Hartmann frustum extraction then yields a far plane
  with a *zero* normal `(0,0,0,d)`. fp rounding in the clip multiply
  leaves a tiny (~1e-8) spurious normal; dotted against mesh-relative
  vertex coords up to ±16k it overwhelms `d` and flips sign, wrongly
  culling distant geometry — and since the spurious normal rotates with
  the camera, *which* geometry flickers as you turn. Fix: when doing your
  own frustum culling in VS, **skip any plane whose normal is ~0**
  (`|n|² < 1e-6`); a degenerate plane is no constraint, correct for
  infinite-far. Real planes have `|n|² ~ O(1)`. (Diagnosed 2026-05-28 via
  the `.frustumtest` command: the far-plane distance varied with position
  instead of being constant.)
- **Data paths split:** `capi.GetOrCreateDataPath("Heightmaps")` honors
  `--dataPath`, but `ModPaths` in `clientsettings.json` is *not*
  controlled by `--dataPath` — sed the absolute paths after relocating a
  data dir. (Also documented in `ONBOARDING.md`.)
- **GLSL must be strict ASCII.** Multi-byte UTF-8 in comments crashes
  VS's GLSL parser with "unexpected end of file".
- **Direct `MeshData` field assignment works.** `xyz` / `Indices` /
  `VerticesCount` / `IndicesCount` can be assigned directly; the engine
  itself does this in `ModSystemMeasuringRope`. The May 22 "no pixels"
  symptom was actually the world-space matrix protocol (translate by
  `worldPos - cameraPos`, not absolute `worldPos`), not a MeshData
  wiring issue. See `doc/notes.custom-mesh-rendering.md` for the full
  story.

Full rendering-pipeline reference lives in
`doc/notes.custom-mesh-rendering.md`.

## References

In-tree:
- `doc/notes.custom-mesh-rendering.md` — canonical reference for the
  rendering pipeline (MeshData contract, world-space matrix protocol,
  depth handling). Read this before touching `HorizonRenderer.cs`.
- `topo-horizon/src/HorizonRenderer.cs` — Phase 0 prototype renderer.
- `topo-horizon/src/DebugCubeRenderer.cs` — wireframe-cube bisect probe;
  flip `HorizonConfig.EnableDebugCube` to re-validate the pipeline.
- `reference/vsmodexamples/Code Mods/old_code_mods/ScreenOverlayShaderExample/`
  — custom-shader IRenderer example.
- `reference/vsmodexamples/Code Mods/old_code_mods/BackpackRenderer/`
  — IRenderer drawing a mesh into the world at runtime.

External:
- Distant Horizons (Minecraft) —
  <https://gitlab.com/distant-horizons-team/distant-horizons>. Visual and
  architectural reference: per-chunk summaries, LOD pyramid, sibling
  cache file. We follow the same shape.
- VS modding wiki — <https://wiki.vintagestory.at/Modding:Portal>
  (sparse on rendering; useful only as a starting point).
