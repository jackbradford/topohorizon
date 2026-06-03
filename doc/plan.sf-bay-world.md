# Plan: bounded San Francisco Bay Area world

**Status**: planning, 2026-06-03. New world alongside (not replacing)
`portland`. Goal: a real-terrain VS world of the SF Bay Area at 1 block/m,
sea level Y110, peaks to ~1400 m (world height ~1600), with treed LOD via
pre-gen (see `notes.pregen-and-trees.md`).

## Target spec (from the user)

- **Region** (4 corners given; simplify to a rectangle):
  - N ≈ 38.55, S ≈ 36.40, W ≈ -123.43, E ≈ -121.33 (WGS84).
  - ≈ **186 km (E-W) × 239 km (N-S)** in UTM 10N (EPSG:32610).
- **Horizontal**: 1 block = 1 meter.
- **Vertical**: sea level at **Y110**, 1 block = 1 m, highest peak ~1400 m
  → top of terrain ≈ **Y1510**, world height **MapSizeY ≈ 1600** (50×32).
- **DEM source**: USGS 3DEP 1 m (lidar); CA statewide coverage closed by
  the CNRA / WERK initiative. CRS for a metric 1:1 grid: **UTM 10N**.

## ⚠️ The scale blocker — read this first

The current heightmap loader (`topo/src/Heightmap.cs`) reads the **entire**
grid into one `short[]`: `new short[width * height]`. Caps (see
`topo-worldgen/limits-and-sizing.md` for the full analysis):

- **2 GiB single-object limit** (binding): VS's runtime has
  `gcAllowVeryLargeObjects` **off**, so a `short[]` can't exceed ~2 GiB →
  **~1.07 B cells ≈ 32.7 km square at 1 m** (≤ ~30 km comfortable).
- **int32 element count** (~2.147 B cells ≈ 46 km square) is the *absolute*
  ceiling, only reachable if very-large-objects were enabled.
- **RAM at startup**: 2 bytes/cell, held whole. Portland (20 km × 20 km,
  406 M cells) is a **774 MB** BIN; 30 km × 30 km ≈ 1.8 GB.

The full Bay box at 1 m is **186000 × 239000 ≈ 44.4 billion cells →
~89 GB BIN**, which (a) overflows the int32 array index, (b) can't be
held in RAM, and (c) would need **~22 days** of continuous worldgen to
pre-gen real chunks (43 M chunk columns ÷ ~23/s). **Infeasible as-is.**

So you cannot have *full Bay extent* **and** *1 m* **and** *the current
loader* at once. Pick a path:

| Path | Extent | Res | Fits loader? | Pre-gen (real chunks) | Notes |
|---|---|---|---|---|---|
| **P1 — focused 1 m core** (recommended start) | ~**≤30 × 30 km** of the core Bay | 1 m | yes — but **≤ ~32.7 km square** (2 GiB cap); 30 km ≈ 1.8 GB safe, 40 km ≈ 3.2 GB **over the cap** | ~11 h (30 km) | Validates the whole pipeline end-to-end on tractable data. Won't include the far 1400 m peaks (they're at the box edges) or a full-Bay horizon. |
| **P2 — coarse-wide** | full box | 8–10 m/block | yes (10 m ≈ 444 M cells, Portland-class) | days | Captures the whole Bay + peaks, **violates strict 1 m** (8–10 m horizontal detail). |
| **P3 — re-architect loader** | full box | 1 m | needs tiled/streaming loader | ~weeks (or accept treeless LOD beyond a pre-genned core) | The real endgame if 1-m-everywhere is non-negotiable. ~89 GB DEM to acquire/build/store. |
| **P1 + coarse-wide LOD** | 1 m core + coarse horizon | mixed | needs dual-heightmap support | core only | Fine 1 m playable core + a coarse wide heightmap (cf. the existing `topo.meta.json` @ 30 m Copernicus, 327 km extent) feeding the distant LOD. Verify/build dual-heightmap support. |

**Recommendation:** do **P1** first — a **~30 km** (≤ ~32.7 km cap) 1 m
crop centered on the core Bay — to prove
data→heightmap→world→pre-gen→treed-LOD end to end, then decide P2/P3/hybrid
for full extent. The 1400 m-peak / full-horizon goal is really a P3 (or
P1+coarse-LOD) follow-up.

## Chosen direction (2026-06-03): fine core + coarse-wide horizon (P1 + coarse LOD)

User specified an inner box for "1 m where it matters":
N 38.02, S 37.09, W −122.81, E −121.77 ≈ **91 km (E-W) × 104 km (N-S)**.
That is **still too big** to be a single 1 m heightmap: ~9.5 B cells →
int32 overflow, ~19 GB BIN, ~4.6 days real-chunk pre-gen. So reframe the
layers:

- **Coarse-wide = the horizon (what you see).** A coarse heightmap (e.g.
  10 m) over the inner box is ~9140×10360 ≈ **95 M cells / ~190 MB** —
  trivial; could even cover the full 186×239 km outer box and still be
  small (~10 m: ~444 M cells). Renders via the existing **`DataSource=
  "dem"`** path: a mesh built **straight from the heightmap** — no peek,
  no real chunks, no pre-gen, **no NRE**. Effectively free, whole-Bay
  backdrop.
- **Fine 1 m = the playable core (where you walk).** A smaller ~20–40 km
  region *inside* the inner box. Fits the loader; voxel LOD + pre-genned
  real chunks → treed. Pre-gen ~5 h (20 km) … ~19 h (40 km), not days.

**You pre-gen only the small fine core; the coarse horizon needs no
worldgen at all.** That's the "run faster" win.

**New work this requires** (beyond P1):
- Run **near-voxel + far-dem simultaneously** with an aligned seam — the
  mod currently selects a *single* `DataSource`. Need fine-voxel-near +
  coarse-dem-far co-rendering, both sharing world origin + vertical
  mapping so the seam lines up.
- **Dual-heightmap** support (fine + coarse loaded together).
- A tiled/streaming loader (P3) is only needed if the *fine* core later
  needs to exceed ~40 km.

**Phasing:** Phase A = fine 1 m core (P1) end-to-end. Phase B = add the
coarse-wide `dem` horizon + the near/far seam.

**Locked (2026-06-03):**
- **Fine core** (Phase A): WGS84 S 37.69 / N 38.01 / W −122.62 / E −122.22
  (~35.6 × 35.2 km; SF + Golden Gate + Marin/Mt Tam + East Bay). 1 m,
  sea Y110. Max real terrain = Mt Tam 784 m → Y894, so **MapSizeY = 1024**
  (the 1400 m peaks are coarse-render-only and don't drive world height —
  cheaper than the 1600 the single-world spec implied).
  > ⚠️ ~35.6 km ≈ 2.5 GB **exceeds the 2 GiB `short[]` cap (~32.7 km)** —
  > shrink to ≤ ~30 km or enable `gcAllowVeryLargeObjects`. See the
  > Phase-A checklist + `topo-worldgen/limits-and-sizing.md`.
- **Coarse horizon** (Phase B): full outer box (S 36.40 / N 38.55 /
  W −123.43 / E −121.33) at **10 m** (~888 MB), via the `dem` path — no
  pre-gen. Shares UTM 10N + world anchor with the fine core.

Full Phase-A build steps: **`doc/sf-bay-world/phase-a-build-checklist.md`**.

## Heightmap build (VTOP v2)

Format the loader expects (`Heightmap.cs`): `"VTOP"` magic + uint32
version(2) + uint32 width + uint32 height + width·height **int16 LE**
(signed meters from sea level; negative = below-sea bed via water mask).
Sidecar `<name>.meta.json` (mirror `portland.meta.json`):

- `block_size_meters: 1`
- `world_origin: { x, z }` — VS block coords of pixel (0,0) (NW corner); see origin math below.
- `elevation: { encoding: meters_unsigned_uint16 (bin is int16), sea_level_meters: 0, nodata_value: 0 }`
- `vertical: { meters_per_block: 1, sea_level_block: 110 }`
- `source: { dem: "USGS 3DEP 1 m", bbox_wgs84, bbox_utm, utm_zone: 10, utm_epsg: 32610 }`

Pipeline (extend `pipeline/build_heightmap.py`, already used for Portland):
1. Acquire 3DEP 1 m DEM tiles for the chosen crop (The National Map / USGS
   lidar S3; CA WERK filled coverage). **Check coverage** — 3DEP 1 m is
   uneven; nodata encodes to 0 = flat sea level (cf. the Portland
   OR/WA seam). Bay Area CA coverage should be good post-WERK; verify.
2. Mosaic → reproject to UTM 10N → resample to 1 m grid → crop to box.
3. Water mask: set bay/ocean cells negative (below-sea bed) so they read
   as water, not flat land.
4. Encode VTOP v2 `.bin` + `.meta.json`.

## World creation (isolated from portland)

New server data path: **`/home/dev/.config/vs-worlds/sfbay/`** (separate
`--dataPath`; portland untouched). Layout mirrors portland:
`Heightmaps/sfbay.{bin,meta.json}`, `Mods/` (Topo + IWRWCore + TopoHorizon
zips), `ModConfig/IWantRealisticWorlds/{topo,core,topohorizon}.json`,
`serverconfig.json`.

**The MapSize trap** (see `project-topo-in-game-testing`): VS anchors
worldgen at ~(512000, 512000) regardless of `MapSizeX/Y/Z`. Fix = shift
the heightmap so its **center** lands there:
```
worldOriginX = 512000 - width_px/2
worldOriginZ = 512000 - height_px/2
```
(Portland: 512000 − 20218/2 = 501891, 512000 − 20087/2 ≈ 501957 ✓.)
For a 40000×40000 crop → origin (492000, 492000).

Configs:
- **topo.json**: `Name: "sfbay"`, `worldOriginXOverride/ZOverride` (above),
  `seaLevelBlockOverride: 110`, `verticalMetersPerBlockOverride: 1`.
- **core.json**: `searchRadius` ≥ half the larger dimension + margin
  (`TopoFactory.RequiredSearchRadius()` prints the min at startup; Portland
  used 10500 for half-width 10109). A 40 km crop → ~21000.
- **topohorizon.json**: `Name: "sfbay"`, `DataSource: "voxel"`, matching
  `seaLevelBlockOverride: 110` / `verticalMetersPerBlockOverride: 1` /
  `worldOriginX/ZOverride`, `lodPeekPass: "Terrain"` (keep — trees come
  from pre-genned real chunks), `lodChunkRadius`, `lodNearCutoffBlocks: 400`.
- **serverconfig.json**: `MapSizeY: 1600` ⚠️ **verify VS supports this**
  (portland used 512; 1600 = 50×32 means ~50 sub-chunks per column = ~3×
  the per-column memory/gen/LOD cost — confirm VS's max world height and
  the perf hit), `DefaultSpawn` (a Bay location → VS coords via
  `origin + pixel_offset`), a fresh `Seed`/`WorldName`.

## Vertical mapping

`vs_y = 110 + round(elevation_m / 1)`. Sea = Y110; 1400 m peak → Y1510;
MapSizeY 1600 leaves ~90 blocks headroom. Negative DEM (water bed) → Y < 110.

## Pre-gen + treed LOD (the payoff)

Per `notes.pregen-and-trees.md`:
1. **Pre-generate real chunks** for the crop (VS `/wgen` — full context →
   real trees, `Done` pass, saved; no NRE).
2. Keep `lodPeekPass: "Terrain"`. LOD peeks read the `Done` chunks →
   **treed detail-0**, no NRE.
3. `/topohorizon repeek <radius>` to refresh any treeless LOD already
   stored.
4. (Optional, later) a bulk LOD pre-gen command to populate the LOD store
   over the whole crop without walking it.

**Client cache caveat:** `ClientLodCache` uses a **global** dir
(`topohorizon-cache`, not per-world) — so portland's cached LOD would
bleed into sfbay. On first join to sfbay, run **`.topohorizon cache clear`**
(the M2.9 command), or implement per-world cache isolation
(`notes.client-cache-tradeoffs.md`) first.

## Open decisions / unknowns

1. **Extent vs resolution** (the big one) — P1 / P2 / P3 / hybrid above.
2. **MapSizeY 1600** — confirm VS supports it and gauge the memory/gen cost
   (vs portland's 512).
3. **3DEP 1 m coverage** of the chosen crop — verify no large nodata holes.
4. **Crop center + bounds** for P1 — where in the Bay (SF + bay + East Bay
   hills? include Mt. Tam / Montara?), and does it need a 1400 m peak.
5. **Pre-gen time budget** — hours (P1) vs days/weeks (full extent).

## Step-by-step (for P1, the focused 1 m core)

1. Pick the ~40 km crop center + bounds; compute `width/height_px`, origin.
2. `build_heightmap.py` with the new bbox → `sfbay.{bin,meta.json}`.
3. `mkdir -p /home/dev/.config/vs-worlds/sfbay/{Heightmaps,Mods,ModConfig/IWantRealisticWorlds}`; place heightmap + mod zips + configs.
4. `serverconfig.json`: MapSizeY, DefaultSpawn, Seed.
5. Launch `VintagestoryServer --dataPath …/sfbay`; watch for `[IWRWTopo] Loaded sfbay.bin`, anchor-plate, heightmap-feature-spawned logs.
6. Join; `.topohorizon cache clear`; sanity-check terrain + sea level.
7. Pre-gen real chunks (`/wgen`) over the crop; `/topohorizon repeek`.
8. Verify treed detail-0 via `.topohorizon vstat` and visually.

## See also

- `notes.pregen-and-trees.md` — why trees need pre-genned real chunks.
- `notes.lod-ring-peek-pipeline.md`, `notes.vegetation-peek-nre.md`.
- `project-topo-in-game-testing` (memory) — MapSize trap, origin shift,
  searchRadius, 3DEP coverage gotchas. `reference-vs-dev-env` (memory).
