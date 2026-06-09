# Clipmap Horizon — Milestone 3 Planning

**Status:** **Design — not yet implemented.** Groundwork landed (M2.11
seam-relative detail ramp + near-cutoff dead-band fix, see "Already done"
below). This doc specifies the spatial-aggregation upgrade that lifts the
voxel LOD horizon from its current ~2 km ceiling to the full portland2
world (~48 km across) — and architecturally to 64 km+ — by rendering a
quadtree/geometry-clipmap of voxel-column **nodes** instead of one mesh
per chunk.

It builds on `planning.full-lod-horizon.md` (M1/M2) and the engine facts
gathered from the VS decompile (recorded below). Read that doc's "Goals
(codified 2026-05-25)" first; this milestone honors all of them,
especially #1 (LOD reflects real block content, edits must appear) and #3
(pre-generate, serve from disk). It does **not** introduce the
DEM-as-LOD shortcut excluded by that doc — the far field stays voxel.


## 1. Why — the current ceiling

The M2 voxel path renders **one `MeshRef` per chunk** (`VoxelLodRenderer`,
`chunks` keyed by `(cx,cz)`), and the client store is hard-capped at
`MaxColumns = 8192` (`HorizonClientStoreMod.cs:44`). Consequences:

- **Resident coverage is pinned at ~8192 chunks ≈ a 50–60-chunk radius
  (~2 km)** regardless of `LodChunkRadius = 256`. The LRU evicts the
  furthest, so the ring can't grow past ~2 km no matter how much is
  pre-generated.
- **Detail levels reduce vertices, not node count.** A detail-4 chunk
  (`DetailForDistance` → `BlockStep` 16, 2×2 columns) is still *one* grid,
  *one* store entry, *one* draw call covering *one* 32×32 chunk. So every
  count-based cost (store entries, GPU meshes, draw calls, per-frame cull
  iterations) scales as the full ring area **O(R²)** with zero relief from
  LODing.

Per-chunk node counts make the goal impossible by construction:

| Horizon | radius (chunks) | chunks in disc |
|---|--:|--:|
| 8 km | 256 | ~206 k |
| 16 km | 512 | ~824 k |
| 32 km | 1024 | ~3.3 M |
| 48 km | 1500 | ~7.1 M |
| 64 km | 2048 | ~13.2 M |

The fix is the one DH uses: **merge distant area into larger quadtree
nodes** so node count grows ~logarithmically with distance, not
quadratically.


## 2. Engine constraints (from the VS decompile — these shape the design)

Verified against `VintagestoryLib.decompiled.cs` / `VintagestoryAPI.decompiled.cs`
and the shader assets. (Corrects the earlier "infinite far plane" belief
in M1/M2 notes.)

- **Finite perspective projection.** `Mat4d.Perspective`, `zNear ∈
  [0.025, 0.1]` (default 0.1 m), **`zFar = 3000 m`** (`Camera.ZFar`),
  changeable only via the `/zfar` chat command. The matrix's `m[10]≈-1`
  because near≪far — it *looks* infinite-far (hence the degenerate
  frustum-plane the renderers skip), but it is finite and **hard-clips at
  3000 m**.
- **Depth buffer: 32-bit fixed-point, `GL_LESS`, `DepthRange[0,1]`,
  non-reversed** (`GL_DEPTH_COMPONENT32`). Worst case for far precision:
  no float depth, no reversed-Z.
- **The current `clipPos.z = min(z, w*0.99999)` clamp** (voxel vsh) is
  what lets LOD draw past 3000 m at all — but it jams *everything* past
  ~3 km onto one depth value, destroying far LOD-vs-LOD occlusion. This is
  the root of distant z-fighting and must be **replaced**, not extended
  (see §8.7).
- **View distance** slider caps at **1536 blocks = 48 chunks**; `zFar`
  (3000) is decoupled from it.
- **Fog** distance term saturates at `min(250, depth)` and is thin in
  clear weather (density ~0.00125–0.0035): it will **not** hide far
  terrain. Separately, the chunk/standard **vertex** shaders alpha-fade
  geometry at ~0.85×`viewDistance` — a custom shader must **not** copy
  that fade.
- **`RenderMesh` is a pure draw call** that inherits the bound shader's
  `projectionMatrix`/`modelViewMatrix` uniforms and the stage's GL depth
  state — so a **custom projection per LOD pass is trivial** to install.


## 3. Key insight — clipmap cost is logarithmic in distance

A geometry clipmap renders concentric LOD levels centered on the player.
Each level is a fixed `G×G` grid of equal-size nodes; the inner `G/2×G/2`
of each level is a hole filled by the finer level. Node world-size
**doubles each level outward**, so:

- coverage doubles per level → **each doubling of horizon = +1 level**;
- nodes per level is constant (`≈ 0.75·G²`);
- therefore **total nodes ≈ levels × 0.75·G² = O(G²·log D)**.

16 km, 32 km, 48 km, 64 km cost almost the same — the difference is one or
two extra rings. Render cost stops being the limiter; **storage/build and
depth precision become the real constraints**, and both are solvable.


## 4. What's reusable (so this is ~70% assembly, not new code)

The data structures are already grid-size-agnostic — nothing is wired to
32 blocks:

- **`LodColumnGrid`** carries `OriginBlockX/Z`, `ColumnsPerEdge`,
  `BlockStep`, `DetailLevel` (`LodColumns.cs:55`). A node covering N×N
  chunks is just a grid with the right origin/step.
- **`LodColumnMesher.BuildMesh`** loops `grid.ColumnsPerEdge × grid.BlockStep`
  off `grid.OriginBlockX/Z` (`LodColumnMesher.cs:69-85`) — meshes a node
  unchanged. Cross-grid seam culling (`SolidInRect`) is already
  cross-detail-aware.
- **`LodColumnDownsampler.DownsampleTo`** is a per-Y majority vote over a
  `factor×factor` block of columns in a *generic* grid
  (`LodColumnDownsampler.cs:83-126`) — feed it a stitched multi-chunk grid
  and it produces an aggregated node. The aggregation algorithm exists.
- **`LodColumnGridMsg` / `LodColumnBatch` / `LodRegionData`** serialize
  `ColumnsPerEdge`+`Origin`+`Detail` (`LodColumnSerialization.cs:15-26`) —
  a node streams/persists with **no format change**.
- **`ChunkLodRenderer`** (M1) already implements per-tile MeshRef batching
  (`TileSize=16`), per-frame rebuild budget (`MaxTileRebuildsPerFrame=4`),
  working-set eviction on tile-boundary crossing, per-tile AABB frustum
  cull with the degenerate-plane skip, and N/E/NE skirt stitching
  (`ChunkLodRenderer.cs:34,42,456-491`). The clipmap renderer forks this.
- **Region store pattern** (`LodColumnStore` / `LodCoarseStore`): 16-chunk
  regions, `r.X.Z.*` files, async worker, LRU of resident regions. Copy
  for the node store.

**New code:** a stitch helper, hierarchical fold, a `(nodeX,nodeZ,level)`
keyspace + node store, a world-sweep build command, and a clipmap renderer
(node rings + level selection + custom far-projection pass).


## 5. Terminology — "level" vs "detail" (and their relationship)

These are different axes; the conversation that produced this doc kept
conflating them, so pin them down:

- **Detail (existing, 0–4)** = `BlockStep = 1<<detail` = column resolution
  *within a fixed footprint*. Today every detail covers **one chunk**;
  detail only changes columns/chunk (32→2). It is **not** spatial
  aggregation and does **not** by itself add area or remove draw calls.
- **Level (new, clipmap)** = how many chunks a **node** spans:
  `nodeChunks = 2^level`. A level-ℓ node covers `2^ℓ × 2^ℓ` chunks as
  **one mesh / one draw call**.

In the clipmap, a node is a `LodColumnGrid` with **fixed `ColumnsPerEdge`
(baseline 32)** and `BlockStep = 2^level`, so column spacing = `2^level`
metres. The level-0 node (1 chunk, 32 cols, step 1) is exactly today's
detail-0 chunk grid. **Level selection by distance generalizes the M2.11
seam-relative detail ramp** — the same "bands past the seam" logic now
picks a node *level* instead of a per-chunk *detail*. Worldgen pass
(Terrain/Vegetation) is a third, orthogonal axis controlling *content*
(trees) — see §8.5.


## 6. Node model & addressing

- **Node** = a `LodColumnGrid`, `ColumnsPerEdge = C` (baseline **32**,
  configurable quality/size knob), `BlockStep = 2^level`,
  `OriginBlockX/Z` = node's SW corner in world blocks, covering
  `2^level × 2^level` chunks = `(32·2^level)²` blocks, full-height
  volumetric columns (majority-voted segment stacks — not a heightmap;
  this is what keeps it "voxel": water surfaces, cliffs, canopy).
- **Address** = `(nodeX, nodeZ, level)` where `nodeX = chunkX >> level`,
  `nodeZ = chunkZ >> level`. Level 0 nodeX = chunkX.
- **C as a knob:** C=32 → level-0 is per-block; halving to 16 quarters
  VRAM/storage at coarser nodes. Baseline 32 for fidelity; revisit if
  VRAM is tight.


## 7. Clipmap geometry & budgets

Baseline: `G = 16` nodes/level grid, `C = 32` cols/node.

- Level-ℓ node side = `2^ℓ` chunks = `2^ℓ · 32` m; column spacing = `2^ℓ` m.
- Level half-extent = `(G/2)·2^ℓ·32 = 256·2^ℓ` m.
- Nodes per level ≈ `0.75·G² = 192`.

| level ℓ | node side | col spacing | half-extent |
|--:|--:|--:|--:|
| 0 | 1 chunk (32 m) | 1 m | ±256 m |
| 1 | 2 ch (64 m) | 2 m | ±512 m |
| 2 | 4 ch (128 m) | 4 m | ±1 km |
| 3 | 8 ch | 8 m | ±2 km |
| 4 | 16 ch | 16 m | ±4 km |
| 5 | 32 ch | 32 m | ±8 km |
| 6 | 64 ch | 64 m | ±16 km |
| 7 | 128 ch | 128 m | ±32 km |
| 8 | 256 ch | 256 m | ±64 km |

**Resident render budget (per player):**

| horizon | levels | resident nodes | draw calls (post-cull ≈⅓–½) | VRAM @ C=32 |
|---|---|--:|--:|--:|
| 16 km | 0–6 | ~1,344 | ~500–700 | ~55–110 MB |
| 32 km | 0–7 | ~1,536 | ~600–800 | ~60–120 MB |
| 48 km | 0–8 | ~1,728 | ~600–850 | ~70–140 MB |
| 64 km | 0–8 | ~1,728 | ~600–850 | ~70–140 MB |

(Fewer draw calls than today's per-chunk path at its 8192 cap, while
covering ~25× the distance.) `MaxColumns` is replaced by a node-count cap
that comfortably holds the resident set.

**On-disk pyramid (whole portland2, ~2.25 M chunks, decided: store
everything incl. detail-0):**

| layer | nodes | size (orig. estimate) | size (**MEASURED**, 2026-06-08) |
|---|--:|--:|--:|
| Level 0 (per-block) | ~2.25 M | ~45 GB | **~464 GB** (211 KB/chunk) |
| Levels 1–8 (aggregated) | ~0.75 M | ~10–15 GB | **~140 GB** |
| **Full pyramid** | ~3 M | ~55–70 GB | **~600 GB** |

**The estimate was ~7× low.** The ~30 KB/chunk it assumed came from
unrepresentative (Terrain-pass / sparse) old region files; the real
`Done`-pass detail-0 — full vertical geology + vegetation in a tall world —
measures **211 KB/chunk** (vs the savegame's own ~40 KB/chunk ZSTD+palette
for the *whole* chunk, i.e. our LOD is ~5× larger than its source). It still
fits the 1.8 TB SSD (~800 GB used at completion, ~1 TB free) — the migration
(§ project memory) made this viable. The bulk is **occluded underground
geology that distant LOD never renders** → see §13 for the quality-preserving
size-reduction roadmap (~10–20× achievable).


## 8. Design detail

### 8.1 Aggregation — stitch + hierarchical fold

Reuse the existing downsampler; add a stitch step and build the pyramid
bottom-up so every fold is cheap and bounded:

1. `StitchGrids(2×2 child grids) → one grid` of `2·C` cols/edge covering
   the union (new helper, ~30 lines: copy each child's columns into the
   right quadrant; origin = min child origin).
2. `DownsampleTo(stitched, +1 level)` → a `C`-col node at the next level
   (existing per-Y majority vote, unchanged).

So level-`k` node = `Fold(four level-(k-1) children)`. Never stitch
detail-0 across a large area at once — always fold 2×2 already-coarse
children, keeping each operation small. Level 1 folds from four detail-0
chunk grids; higher levels fold from four stored coarser nodes.

### 8.2 Storage layout — **IMPLEMENTED (P2)**

`C = 32` baseline ⇒ a level-ℓ node is a `LodColumnGrid` with
`ColumnsPerEdge = 32`, `BlockStep = 2^ℓ`, so **node level == grid
`DetailLevel`** and a level-0 node is byte-identical to a detail-0 chunk
grid (column spacing = `2^ℓ` m; 1 m at L0). See §5/§7.

- **`LodColumnStore` keeps owning level 0**; **`LodNodeStore` owns levels
  ≥ 1**; **`LodNodePyramid`** routes by level so the build (P3) and
  renderer (P4) are level-agnostic. No second copy of the ~45 GB base.
- **`LodNodeStore`** (`src/LodNodeStore.cs`) is a port of `LodCoarseStore`:
  - **Per-level region files** `r.{rx}.{rz}.L{level}.lodnode` — node levels
    live in different coordinate spaces, so (unlike `LodCoarseStore`, which
    packs all per-chunk details of one 32-block footprint into one file)
    each level gets its own region grid. Region = 16×16 nodes
    (`RegionShift=4`); resident-region key `(rx, rz, level)`.
  - Disk format reused unchanged: `LodRegionData` of `LodColumnGridMsg`
    (`ChunkX/ChunkZ` carry the node coord; `Detail` carries the
    `BlockStep` exponent = level at C=32). `level` is also encoded in the
    filename, so it stays correct even if a future build picks C≠32 (where
    level ≠ Detail).
  - Async worker (load/save queues), `MaxResidentRegions = 256` LRU with
    off-lock eviction saves (`evicting` + clone-on-re-promote), exactly as
    `LodCoarseStore`.
  - **Region-granularity presence**: a `HashSet<(rx,rz,level)>` from the
    directory listing at `Init` (extended on `Put`) — ~12 k region keys vs
    ~3 M nodes, no per-node index file. `Has` is therefore conservative: a
    present region missing a given node (an all-air node never stored)
    reports present and the load confirms it absent; callers treat
    "region resident but node missing" as all-air. (P4 renderer: once the
    region is resident, stop re-requesting that node.)
  - API: `TryGetIfResident` / `Has` / `ScheduleLoad` (non-blocking hot
    path) + blocking `TryGet` (build/off-thread) + `Put` / `Invalidate` /
    `SaveAll`. `LodNodePyramid.Put` is the **build** path: synchronous
    in-memory at both levels (the P3 sweep runs off the main thread),
    flushed by `SaveAll`; the live capture path keeps using
    `LodColumnStore.SchedulePut` directly.
  - `LodNodePyramid` also holds the canonical node geometry
    (`NodeChunks`/`NodeSpanBlocks`/`ChunkToNode`/`NodeOriginBlock`/
    `ParentNodeCoord`/`ChildNodeCoord`).
- Verified offline (`/tmp/p2test`): round-trip persistence, per-level
  isolation, region-granular `Has`, 300-region LRU evict→reload, pyramid
  routing + geometry, fold→store→reload.
- **Store all levels including level 0** (decided, confirmed by Q1).
  Level-0 is `LodColumnStore` extended world-wide by the P3 sweep; levels
  1+ are `LodNodeStore`. Rationale: the regenerate-detail-0-on-demand
  alternative would save ~45 GB but reconstructs the seam ring via the
  runtime chunk-load lifecycle (main-thread finalize + block-entities +
  events per column), which can't keep up with a moving player's
  ~300-chunk-perimeter detail-0 ring → seam pop-in. Pre-stored detail-0
  *nodes* load through the lightweight async node store (no chunk
  residency) and keep up. Keep regenerate-from-savegame (§8.4) only as a
  disk-pressure fallback.

### 8.3 Content / vegetation — capture from pregenerated chunks

The far field stays **voxel** (no DEM shortcut, per project Goal #5).
Crucially, build the pyramid from the **pregenerated (`Done`-pass) chunks**,
not from `Terrain`-pass peeks:

- Pregenerated chunks already contain trees + valid climate, so the
  vegetation-peek NRE (the reason `LodPeekPass=Terrain` today) **does not
  apply** — extract directly and trees come for free.
- This also fixes the seam "sky-band" notch (LOD canopy height matches
  real canopy).
- Vegetation LODs naturally: detail/level 0 keeps trunks+canopy; one step
  coarser the per-Y majority votes lone trunks to air and keeps dense
  canopy (canopy blobs); coarser still → a green tint. No special-casing.

### 8.4 Build flow — `/buildpyramid` world sweep + incremental

**One-time world sweep** (run after real-chunk pregen completes). **Q1
resolved (decompile):** `PeekChunkColumn` *always* re-runs full worldgen
(incl. Vegetation) and ignores the savegame — **never use peek here**. The
savegame is a single SQLite DB of ZSTD-compressed, pre-lit chunk BLOBs;
the read primitives are:

- **`BlockingLoadChunkColumn(cx,cz)`** — sync, **load-only (never
  generates)**, returns `IServerChunk[]`, caller `Dispose()`s. *Only legal
  before `EnumServerRunPhase.RunGame`* (thread-unsafe during live play).
  This is the fast path: SQLite SELECT + protobuf + ZSTD, no worldgen, no
  lighting, no residency churn → ~hundreds–thousands of columns/s
  (portland2's ~2.25 M in tens of minutes, vs peek's ~8 days).
- **`LoadChunkColumnPriority(cx,cz,{OnLoaded})`** — async, RunGame-safe,
  auto-unloads ~12 s after leaving all player radii. Use for an in-game
  `/topohorizon buildpyramid` command. **Pre-filter with `TestChunkExists`**
  — `LoadChunkColumn*` *will generate* a never-saved column, which would be
  slow and would extend the world; skip columns not already on disk.
  Slower than the Blocking path (main-thread finalize per column) but
  works on a live server (~hours for the full world).
- **Never `GetChunk` without loading first** — it's a resident-only
  dictionary lookup (null for saved-but-unloaded).

**IMPLEMENTED (P3) — two commands + edit propagation, split so the pure
fold is isolated from the engine-bound fill:**

- **`/topohorizon fillbase <radius>`** — extends level-0 (detail-0 in
  `LodColumnStore`) world-wide from the savegame. A tick-driven driver
  (`OnFillTick`, idle unless active): pre-filters with
  `BlockingTestMapChunkExists` (skips never-generated columns so it can't
  worldgen/extend the world), issues `LoadChunkColumnPriority`
  (`KeepLoaded=false`, never peek) up to `FillMaxInFlight=32`, and on each
  tick extracts a budget (`FillProcessBudget=16`) of freshly-loaded columns
  on the main thread → `columnStore.SchedulePut`. `OnLoaded` only hands the
  coord back via a `ConcurrentQueue`, so all `WorldManager`/`GetChunk` calls
  stay on the tick. **Caveat:** run as the sole activity (extracts from
  freshly-loaded live chunks; auto-unload ~12 s gives the window). Uses the
  in-game (`LoadChunkColumnPriority`) path, not the faster pre-RunGame
  `BlockingLoadChunkColumn` — a dedicated pre-RunGame launcher is a later
  optimization if the in-game sweep is too slow.
- **`/topohorizon buildpyramid <radius>`** — folds levels 1..`LodMaxNodeLevel`
  bottom-up via `LodPyramidBuilder.FoldRange` on a background `Task`
  (reads level-0 via `LodColumnStore.TryGet`, folds with
  `LodNodeAggregator`, `pyramid.Put`, then `SaveAll`). Per-level progress
  logged. Run `fillbase` first; an empty base just writes 0 nodes.
- **`/topohorizon m2fold`** — in-game test: folds the 4 loaded chunks of the
  caller's level-1 node and reports the node (validates stitch+fold against
  real terrain).
- **Edit propagation** — `DrainDetailDirty` now calls
  `RefoldEditedAncestors` → off-thread `LodPyramidBuilder.RefoldAncestors`
  (commits the edited detail-0 to the pyramid base, then re-folds the
  ancestor chain to `LodMaxNodeLevel`). Goal #1 satisfied for the node
  pyramid. Small edits naturally vanish at coarse levels (majority vote).
- **Verified offline** (`/tmp/p3test`): `FoldRange` level0→1 and 4×4→level2,
  `RefoldAncestors` (edit visible at L1, voted away at L2), empty-region.
  **Not yet verifiable:** the `fillbase` load sweep + command engine glue —
  needs a live server (deploy after pregen).
- A dedicated pre-RunGame offline builder (`BlockingLoadChunkColumn`, or
  reading the SQLite DB directly — `GameDatabase`/`ServerChunk.FromBytes`
  aren't public, so that means re-implementing protobuf+ZSTD+palette decode)
  stays deferred; the in-game `fillbase`+`buildpyramid` is the v1.

**Incremental update** (during pregen, and forever after for edits):

- On each detail-0 extract (`OnChunkPeeked` / `OnChunkColumnLoaded`) and
  on each edit (the existing `detailDirty` → `DrainDetailDirty` path,
  Goal #1), **mark the chunk's ancestor nodes dirty at every level**, and
  fold each dirty node once its four children are present. ~8 small folds
  per changed chunk, amortized, debounced+budgeted exactly like
  `DrainDetailDirty` today.
- **Edit propagation correctness:** to re-fold an ancestor we need its
  four children. For the low 1–2 levels the siblings come from detail-0 of
  the loaded real chunks around the editor (a level-2 node = 4×4 chunks =
  128 m, within view distance); for higher levels the unchanged siblings
  are the already-stored coarse nodes. So the stored pyramid + locally
  loaded chunks always suffice to re-fold the ancestor chain. Small edits
  naturally don't perturb coarse nodes (majority vote) — scale-appropriate.

### 8.5 Rendering — clipmap renderer

**Sub-phases:** P4a node planner (**✅ DONE**), P4b server node streaming,
P4c client renderer. Fork `ChunkLodRenderer`'s tile machinery for P4c.

**Level selection — seam-anchored geometric clipmap (corrects the
"perceptual ramp").** The perceptual rule (spacing ≤ d·FOV/W ⇒ per-block
resolvable to ~1.6 km, 2 m to ~3.1 km) is the lossless *upper bound*, but
realized literally it's **VRAM-prohibitive**: per-block over the
[seam, ~3 km] annulus is ~22 k level-0 nodes and ~9 levels ≈ ~200 k nodes
≈ several GB. So the practical default is a **seam-anchored geometric
clipmap** (`LodClipmapPlan.SeamAnchoredRings`): rings start at the seam,
each level is a fixed width `W` nodes (config `LodClipmapRingWidthNodes`,
default 8), node size doubles outward. This gives **per-block AT the seam**
(a thin level-0 ring — the quality that matters) then coarsens
geometrically; `W` is the quality↔VRAM dial, the perceptual rule its
ceiling.

- **P4a planner — `LodClipmapPlan` (IMPLEMENTED, offline-tested).** Pure,
  shared (client + server). `Compute(camChunk, seam, levelOuterChunks[])`
  emits the `ClipmapNode` set as nested square rings. **Correct by
  construction:** each ring's outer box snaps to the next-coarser node size
  (2^(ℓ+1)) and its inner hole snaps to its own (2^ℓ) using the previous
  ring's outer radius, so the hole == the finer ring's outer box exactly and
  every level-ℓ node is whole — **no cracks, no double-draw**. Verified
  (`/tmp/p4test`): zero overlaps + zero interior gaps across camera parities
  and three ring configs; per-block seam ring present; `W` lever halves the
  per-block cost as expected.
  - **Budget (seam=48 = max view dist, W=8, maxLevel=8, ~64 km reach):**
    ~13.5 k nodes ≈ ~660 MB VRAM. The finest 3 levels dominate (~7.4 k):
    per-block at a 1.5 km seam is intrinsically ~3.6 k level-0 nodes. Levers:
    `W` (W=4 ≈ halves the per-block ring), `maxLevel` (cap to the world —
    level 7 ≈ 67 km already covers portland2's ~48 km; levels 8+ are mostly
    empty beyond the world), and a coarser finest level at a far seam if
    desired. Tunable down to ~150–300 MB.
- **P4c renderer** (deploy-gated): per-frame, run the planner; diff vs.
  resident node meshes; request missing (from the streamed node store),
  evict out-of-set; **batch nodes into tiles** (≈16×16 nodes/MeshRef, like
  M1) so draw calls stay in the low hundreds even at ~13 k nodes; mesh via
  `LodColumnMesher` + **skirts** (vertical edge drop) to hide level-boundary
  cracks; frustum-cull per tile via the existing AABB + degenerate-plane
  skip. Cap maxLevel to the horizon; drop the `MaxColumns=8192` chunk cap.
- **P4b streaming** (deploy-gated): server runs the same planner per player
  (seam = `SeamRadiusChunks`) and pushes the node grids (wire format
  unchanged — `LodColumnBatch` of node grids; §8.8). Replaces/augments the
  per-chunk `PushColumns`.

### 8.6 Depth — the real far-distance fix

Replace the `z = min(z, w*0.99999)` clamp with a **dedicated far pass
using a custom projection**:

- **Far LOD pass** (everything beyond the seam — no real chunks there):
  custom perspective with **`zNear ≈ 200 m`** (safe: LOD never renders
  closer than the near cutoff / real-chunk edge) and **`zFar ≈ 70 km`**.
  This distributes the 32-bit buffer to give **sub-metre depth out to
  64 km** (≈0.08 m at 16 km, ≈1 m at 64 km even assuming a 24-bit driver
  fallback), so hardware `GL_LESS` gives correct mountain-behind-mountain
  occlusion — no clamp, no painter's sort, no 3 km clip. `RenderMesh`
  inherits whatever `projectionMatrix` uniform we set, so this is just a
  second matrix.
- **Seam ring** (the thin band where LOD abuts real chunks): keep the
  **engine projection + existing depth-bias trick** so LOD depth-compares
  correctly with real chunks. Beyond the seam there are no real chunks to
  compare against, so the encoding switch is invisible.
- Painter's back-to-front remains the fallback if the two-pass seam proves
  fiddly in practice.

### 8.7 Fog / atmosphere & precision

- **Decouple from engine fog** (it saturates at 250 m, thin) and add a
  **tunable aerial-perspective haze** so 48 km reads as atmospheric depth,
  not a cardboard cutout. **Do not** replicate the chunk vertex alpha-fade
  (it would erase the horizon at ~0.85×viewDist).
- **Float precision:** origin-relative fp32 is fine to ~100 km (≈8 mm at
  64 km), but **re-base the mesh origin** every few km of travel (the M1
  renderer latches origin once via `originSet` and never re-bases — fix
  that here).

### 8.8 Streaming & client store

- Wire format unchanged (`LodColumnBatch` of node grids). Server serves
  nodes from `LodNodeStore` (disk reads; no recompute for a pregenerated
  world). Client store keyed by `(nodeX,nodeZ,level)`.
- **Replace `MaxColumns=8192`** with a node-count cap sized to the
  resident set (~2–3 k nodes); the client disk cache (`ClientLodCache`)
  extends to nodes the same way.


## 9. Already done (M2.11 groundwork, landed)

- **Seam-relative, config-driven detail ramp** —
  `LodDetailLevels.DetailForDistance(cheb, seamChunks, ringWidths)`;
  `HorizonConfig.LodDetailRingChunks = {8,16,32,64}`;
  `SeamRadiusChunks(player)` + both server call sites
  (`PushColumns`, rescan). Detail-0 now sits just past the real chunks at
  every view distance (was hidden at high VD / ballooning at low VD), with
  a monotone 0→1→2→3→4 progression. This is the level-selection logic the
  clipmap reuses (§8.5).
- **Near-cutoff dead-band fix** — `VoxelLodRenderer.EffectiveNearCutoff`
  clamps the cutoff to the seam so small view distances don't get a ring
  with neither real chunks nor LOD.
- Builds clean (Release, 0/0). Not yet deployed (don't restart the server
  mid-pregen).


## 10. Phased implementation plan

- **P1 — Node primitives. ✅ DONE.** `LodNodeAggregator.StitchGrids` +
  `FoldChildren` (reuse `DownsampleTo`); offline-tested. Pure data.
- **P2 — Node store. ✅ DONE.** `LodNodeStore` (`(nodeX,nodeZ,level)`,
  per-level region files, async worker, LRU, region-granular presence) +
  `LodNodePyramid` router/geometry; offline-tested (round-trip, per-level
  isolation, 300-region evict→reload, routing, fold→store→reload). Not yet
  wired into the server (that's P3).
- **P3 — Build. ✅ CODE DONE (run pending pregen).** Wired
  `LodNodeStore`/`LodNodePyramid` into `HorizonServerMod` (Init under
  `nodes/`, SaveAll on world save, `LodMaxNodeLevel` config). Commands
  `/topohorizon fillbase` (load-path detail-0 fill, never peek),
  `/buildpyramid` (`LodPyramidBuilder.FoldRange` background fold), `m2fold`
  (in-game fold test); edit propagation via `RefoldEditedAncestors`. Fold
  orchestration offline-tested (`/tmp/p3test`); the fillbase load sweep +
  command glue need a live server. **Not deployed** (don't restart
  mid-pregen); run `fillbase` then `buildpyramid` on portland2 once pregen
  completes.
- **P4 — Clipmap renderer.** *Breaks the 2 km ceiling.* Sub-phases:
  - **P4a — node planner `LodClipmapPlan`. ✅ DONE.** Seam-anchored
    geometric rings (corrects the perceptual ramp — that's the lossless but
    VRAM-prohibitive ceiling; default `W=8` nodes/ring via
    `LodClipmapRingWidthNodes`). Correct-by-construction nested tiling
    (no cracks/overlaps), offline-tested (`/tmp/p4test`); budget ~13.5 k
    nodes / ~660 MB at max view dist + 64 km, tunable via `W`/`maxLevel`.
  - **P4b — server node streaming** (deploy-gated): run the planner per
    player, push node grids (wire unchanged).
  - **P4c — client renderer** (deploy-gated): plan→diff→request/evict,
    batch nodes into tiles, mesh + skirts, frustum cull, drop `MaxColumns`.
- **P5 — Depth & atmosphere.** Custom far-projection pass (§8.6) + decoupled
  haze + origin rebasing. *This makes the far field look right.*

P4 is the visible unlock; P5 is the quality pass. P3 can proceed now; its
sweep waits on pregen completion.


## 11. Open questions / decisions

- **Q1 — RESOLVED (decompile).** Peek always regenerates (ignores the
  save); the cheap read path is `BlockingLoadChunkColumn` (pre-RunGame,
  sync, load-only) or `LoadChunkColumnPriority`+`TestChunkExists` (in-game,
  async). Savegame = single SQLite DB of ZSTD, pre-lit BLOBs; reads are
  far faster than worldgen. The *disk read* is cheap, but the runtime
  *chunk-load lifecycle* (main-thread finalize, block-entities, events,
  ~12 s residency) is not free — so the regenerate-detail-0-seam-on-demand
  fallback can't keep up with a moving player. **This confirms: store the
  full pyramid incl. detail-0** (decided), and **the build sweep uses the
  load path, never peek.** See §8.4.
- **Q2:** baseline `C` (cols/node) = 32 vs 16 — fidelity vs ~4× storage/
  VRAM. Start 32, measure.
- **Q3:** `G` (nodes/level) = 16 vs 8/24 — trades draw-call count vs
  cull granularity. Start 16.
- **Q4:** skirt depth (metres) — enough to hide level cracks without
  obvious walls at the seam.
- **Q5:** does forcing per-block at the seam at *large* view distance
  (thin but fine ring) cost enough draw calls to matter, or cap the seam
  level by absolute distance? Measure in P4.
- **Decided:** store the full pyramid incl. detail-0 (~55–70 GB); voxel
  far field, no DEM shortcut; capture vegetation from pregenerated chunks.


## 12. Risks

- **Disk:** ~55–70 GB for the pyramid. Acceptable per the decision; the
  C=16 knob (Q2) and the regenerate-seam fallback (§8.2) are the levers if
  not.
- **Two-projection seam (§8.6):** depth-encoding switch at the seam needs
  care; painter's is the fallback.
- **Build time of the world sweep** — resolved cheap via the load path
  (Q1); the pre-RunGame `BlockingLoadChunkColumn` route is tens of minutes
  for portland2, the in-game async route ~hours. Either way ≫ faster than
  peek. Must `TestChunkExists`-pre-filter so the sweep never worldgen-s
  (and extends) beyond the pregenerated area.
- **Sweep memory:** stream detail-0 through the fold; don't hold the whole
  world's level-0 in RAM at once.


## 13. Size-reduction roadmap (future, quality-preserving)

Measured detail-0 = **211 KB/chunk** → ~600 GB pyramid (§7), and the
single-threaded fold was ~9 h. Two problems, two lossless fixes — both
**implemented** (2026-06-08, commit `6b17b00`).

**⚠️ Correction — surface-skin is NOT lossless for a clipmap.** An earlier draft
of this section claimed "capture only the top skin, drop the occluded underground
→ ~4–8× lossless." That is **wrong for an aggregating pyramid.** Detail-0 is the
*source* that folds up into every coarse node, and a coarse node bordering low
terrain must draw its cliff face all the way down to that low terrain. Concretely:
a level-7 node (≈4 km, seen from ≈40 km) spanning a Y≈700 mountain chunk next to a
Y≈220 valley chunk needs the mountain columns to reach Y220; a per-chunk skin ends
them ~50 m below their own surface, leaving a **~430 m floating-base gap** — ~20 px
at 40 km, right on the dramatic features the far horizon exists to show. The only
depth truly safe to drop is **below the world's lowest terrain surface** (~sea/
river level), which for portland2 is the bottom ~200 m of an ~800 m column ≈
**~1.3×** — not 7×. So aggressive skin is rejected (lossy where it hurts most);
the modest sea-level floor is deferred (needs a `fillbase` re-run for ~1.3×).

**Implemented lossless fixes:**

1. **Compress region files — ~2.5–3×, fully lossless (the size fix).**
   `LodRegionIo` = Deflate-compressed protobuf behind a 4-byte magic, with
   read-time **auto-detect** so pre-compression files upgrade in place. Terrain
   has heavy vertical/horizontal redundancy (how the savegame reaches ~40 KB/
   chunk). `LodColumnStore`/`LodNodeStore` `Load`/`SaveRegion` route through it;
   new writes are compressed; the one-time **`/topohorizon recompress`** (parallel)
   migrates the existing 461 GB of detail-0. → pyramid **~200 GB**.
2. **Parallel region-tiled fold — uses all cores (the build-speed fix).**
   `LodPyramidBuilder.FoldRange` rewritten to drive the fold by *parent region*
   straight to/from region files: each child region is read **exactly once** and
   each parent region written once (was O(re-reads) thrashing at the 64-region
   cap), bypassing the store cache/worker so it's race-free and embarrassingly
   parallel. → build **~1–2 h**.

Net: **~600 GB → ~200 GB, build ~9 h → ~1–2 h, zero quality loss.** Validated:
`buildpyramid 4` → 55 nodes, identical to the old serial fold.

**Separate / out of scope:**
- **Per-column surface light** (~1.3×, near-lossless): store one `(sky,block)`
  per column instead of per-segment. A future capture-time change (`fillbase`
  re-run). Note: segments cluster near the surface (soil/ore/cave/tree variety),
  not in deep uniform rock, so depth-dropping levers save less than a naive
  byte-count suggests — measure before investing.
- **`C`=16** (columns/node 32→16): another ~4×, but *quality-reducing* (2 m vs
  per-block at the seam). Independent — stack only if still too big.
- **On-the-fly detail-0 regeneration:** ruled out — the runtime chunk-load
  lifecycle can't keep up with a moving player (seam pop-in).
