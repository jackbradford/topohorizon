# SF Bay world — Phase A build checklist (fine 1 m core)

**Status**: ready to execute, 2026-06-03. Phase A = build the fine 1 m
playable core end-to-end (data → heightmap → world → pre-gen → treed LOD).
Phase B (coarse-wide `dem` horizon + near/far co-render) is separate; its
params are locked below for reference but **not built in Phase A**.

Background: `../plan.sf-bay-world.md`, `../notes.pregen-and-trees.md`,
`../notes.lod-ring-peek-pipeline.md`. Memories: `project-sf-bay-world`,
`project-topo-in-game-testing`, `reference-vs-dev-env`.

---

## 0. Locked parameters

### Fine 1 m core (Phase A — this doc)
- **Region (WGS84, simplified rectangle):** S **37.69**, N **38.01**,
  W **−122.62**, E **−122.22**. ≈ **35.6 km (N-S) × 35.2 km (E-W)**.
  Covers SF, Golden Gate, Marin headlands + **Mt Tamalpais (784 m)**,
  Sausalito/San Rafael, Richmond/Berkeley/Oakland + East Bay hills, the
  central bay.
- **CRS:** UTM 10N (EPSG:32610). **Horizontal:** 1 block = 1 m.
- **Grid:** ≈ 35200 × 35600 px (exact from the pipeline after reprojection).
  ~1.25 B cells → **~2.5 GB BIN**, loaded whole into one `short[]`.
  > ⚠️ **OVER the loader cap.** VS's runtime has `gcAllowVeryLargeObjects`
  > OFF → a `short[]` can't exceed **2 GiB (~1.07 B cells ≈ 32.7 km square
  > at 1 m)**. 35.6 km (~2.5 GB) would **fail to load**. Pick one before
  > building: **(a)** shrink the fine core to **≤ ~30 km** (≈900 M cells ≈
  > 1.8 GB — comfortable; may clip Mt Tam's west flank, so nudge the box
  > west if you want it), or **(b)** enable `gcAllowVeryLargeObjects` in
  > `VintagestoryServer.runtimeconfig.json` and keep 35.6 km (test that it
  > loads; ~2.5 GB resident). See `../topo-worldgen/limits-and-sizing.md`.
- **Vertical:** sea level **Y110**, 1 block = 1 m. Max real terrain =
  Mt Tam 784 m → **Y894**.
- **World height (MapSizeY): 1024** (= 32×32). Note: the fine core's real
  terrain only reaches ~Y894, so **1024 is plenty** — the 1400 m peaks
  live only in the Phase-B coarse horizon, which renders as a *mesh* (not
  real chunks) and so does **not** drive world height. (This is cheaper
  than the 1600 the single-world plan implied.)
- **LOD:** `DataSource: "voxel"`, `lodPeekPass: "Terrain"` (trees come from
  pre-genned real chunks), `lodNearCutoffBlocks: 400`,
  `lodMaxPendingPerPlayer: 30000`, `lodChunkRadius: 256`.

### Coarse-wide horizon (Phase B — locked, not built here)
- Region: **full outer box** — S 36.40, N 38.55, W −123.43, E −121.33
  (~186 × 239 km), includes the 1400 m peaks.
- **10 m/block** → ~18600 × 23900 px ≈ 444 M cells ≈ **~888 MB** (Portland-
  class; fits the loader). Rendered via the `dem` path — **no pre-gen, no
  worldgen, no NRE**. Must share the UTM 10N CRS + world anchor with the
  fine core so the seam aligns (1 coarse px = 10 VS blocks).

### Paths / identity
- Server data path: **`/home/dev/.config/vs-worlds/sfbay/`** (portland untouched).
- Heightmap basename: **`sfbay`** (`sfbay.bin` + `sfbay.meta.json`).
- VS worldgen anchor: ~(512000, 512000) — see origin math in step 3.

---

## 1. Acquire DEM (USGS 3DEP 1 m)

- [ ] Pull 3DEP 1 m DEM tiles covering the fine-core bbox (S 37.69 / N 38.01
      / W −122.62 / E −122.22). Source: The National Map / USGS lidar S3
      (`prd-tnm` staged 1 m products) or TNM Access API; CA 1 m coverage
      closed by the CNRA/WERK initiative.
- [ ] **Verify coverage** — 3DEP 1 m is patchy in places; nodata encodes to
      0 = flat sea level (cf. the Portland OR/WA seam). Bay-Area CA should
      be solid post-WERK; spot-check for holes over land.

## 2. Build the fine heightmap (`pipeline/build_heightmap.py`)

**Verified command** (the script supports `--source 3dep` → USGS TNM 1 m,
reprojects to UTM, runs an OSM water mask by default, and emits
`{name}.png` + `{name}.bin` (VTOP v2 int16) + `{name}.meta.json`):
```
pipeline/.venv/bin/python pipeline/build_heightmap.py \
    --bbox 37.69,-122.62,38.01,-122.22 \   # south,west,north,east (WGS84)
    --source 3dep \
    --block-size 1 \                       # horizontal m/block
    --vertical-block-size 1 \              # vertical m/block (meta meters_per_block)
    --sea-level-block 110 \
    --utm-zone 10 \
    --name sfbay \
    --output-dir /home/dev/.config/vs-worlds/sfbay/Heightmaps
```
Do **not** pass `--skip-water-mask` (we want the bay as water). Leave
`--anchor-world-x/z` at 0 — the world origin is applied via the mod
config override (step 3), matching how Portland works (its meta origin is
(0,0); `topo.json worldOriginXOverride` carries the real value).

- [ ] Reproject tiles → UTM 10N, mosaic, resample to **1 m**, crop to bbox.
- [ ] **Water mask:** set bay/ocean cells **negative** (below-sea bed) so
      they read as water, not flat land at Y110.
- [ ] Encode **VTOP v2** `.bin` (`"VTOP"` + uint32 ver=2 + uint32 width +
      uint32 height + width·height int16 LE meters-from-sea) +
      `sfbay.meta.json` mirroring `portland.meta.json`: `name:"sfbay"`,
      `block_size_meters:1`, `vertical:{meters_per_block:1,
      sea_level_block:110}`, `elevation:{sea_level_meters:0, nodata_value:0}`,
      `source:{dem:"USGS 3DEP 1 m", bbox_wgs84, bbox_utm, utm_zone:10,
      utm_epsg:32610}`, and `world_origin` (step 3).
- [ ] Record exact **`width_px` / `height_px`** from the output.

## 3. Compute world placement (MapSize-trap fix)

VS pre-gens spawn at ~(512000, 512000) regardless of `MapSizeX/Y/Z`; shift
the heightmap so its **center** lands there:
- [ ] `worldOriginX = 512000 − width_px/2`, `worldOriginZ = 512000 − height_px/2`.
      (≈ (494400, 494200) for ~35200×35600; use the exact px.) Put these in
      `meta.json world_origin` **and** the mod configs.
- [ ] `searchRadius ≥ half the larger dimension + margin` (~18500 for
      ~35600 px). The startup `TopoFactory.RequiredSearchRadius()` log prints
      the exact minimum — bump `core.json` if warned.
- [ ] **DefaultSpawn** on **land** (the geometric center is bay water!).
      Pick e.g. downtown SF (37.7749, −122.4194): convert to UTM, subtract
      the bbox NW-UTM to get pixel (col,row), then
      `spawn = (worldOriginX + col, 110 + elev_m, worldOriginZ + row)`.

## 4. Create the world dir + place files

- [ ] `mkdir -p /home/dev/.config/vs-worlds/sfbay/{Heightmaps,Mods,ModConfig/IWantRealisticWorlds}`
- [ ] Copy `sfbay.bin` + `sfbay.meta.json` → `sfbay/Heightmaps/`.
- [ ] Copy mod zips → `sfbay/Mods/` (Topo, IWRWCore, TopoHorizon) and clear
      any `sfbay/Cache/unpack/*` for them.
- [ ] `ModConfig/IWantRealisticWorlds/topo.json`: `Name:"sfbay"`,
      `worldOriginXOverride`/`ZOverride`, `seaLevelBlockOverride:110`,
      `verticalMetersPerBlockOverride:1`.
- [ ] `core.json`: `searchRadius` (step 3).
- [ ] `topohorizon.json`: `Name:"sfbay"`, `DataSource:"voxel"`, matching
      `seaLevelBlockOverride:110` / `verticalMetersPerBlockOverride:1` /
      `worldOriginX`/`ZOverride`, `lodPeekPass:"Terrain"`,
      `lodNearCutoffBlocks:400`, `lodChunkRadius:256`,
      `lodMaxPendingPerPlayer:30000`.
- [ ] `serverconfig.json`: `MapSizeY:1024`, `DefaultSpawn` (step 3), a fresh
      `Seed`, `WorldName`. (Leave `MapSizeX/Z` default — they don't anchor
      worldgen anyway.)

## 5. First launch + worldgen verify

- [ ] Launch `VintagestoryServer --dataPath /home/dev/.config/vs-worlds/sfbay`.
- [ ] Confirm log lines: `[IWRWTopo] Loaded sfbay.bin: W×H …`,
      `Registered topo factory; anchor plate (…)`,
      `Spawned heightmap feature … covering …`;
      `[TopoHorizon] LOD gen: ring=… `, `[TopoHorizon] LOD peek pass = Terrain`.
- [ ] Heed any `RequiredSearchRadius` warning → bump `core.json` + relaunch.

## 6. Client join + sanity

- [ ] Connect client. **`.topohorizon cache clear`** first — `ClientLodCache`
      is a *global* dir, so portland's cached LOD would otherwise bleed in.
- [ ] Verify: terrain shape matches the SF Bay, water surface at **Y110**,
      spawn on land at the right place, no unexpected flat (nodata) patches.

## 7. Pre-gen real chunks (the treed core)

**Verified command — from the SERVER CONSOLE:**
```
/wgen pregen 557
```
- `/wgen pregen <chunk_range>` (`OptionalInt`, **no 50-cap** unlike the
  `regen*` subcommands) pre-generates a `(2·range+1)²` chunk square. **From
  the console** it centers on **world center = `MapSizeX/32/2`** — which is
  chunk (16000,16000) = block (512000,512000) at the default `MapSizeX`
  (1024000) = our fine-core center. So keep `MapSizeX/Z` at default (step 4)
  or the pregen center drifts off the core.
- `range = ceil(max(width_px,height_px) / 2 / 32)`. For ~35600 px →
  ⌈35600/64⌉ = **557** (covers the core; the few edge chunks beyond the
  heightmap are nodata=sea, harmless).
- It uses real `LoadChunkColumn` → full-context gen → **trees, `Done`,
  saved, no NRE**, and **self-throttles** (`LoadColumnsSlow`: ~200 columns
  per wave, waits while `CurrentGeneratingChunkCount ≥ 10`). Monitor with
  **`/debug chunk queue`**.
- [ ] Budget: ~1.2 M chunk columns ÷ ~20–25/s ≈ **~14 h** — run unattended.
      Note the **disk** cost: ~1.2 M saved real-chunk columns (≈3× Portland's
      store) — many GB.

## 8. Build treed LOD over the core

- [ ] `/topohorizon repeek <radius>` to invalidate any treeless LOD already
      stored → rescan re-peeks the now-`Done` (treed) chunks → **treed
      detail-0** (peek reads the generated chunks regardless of the Terrain
      pass setting; see `notes.pregen-and-trees.md`).
- [ ] Verify treed detail-0: `.topohorizon vstat` + visually (LOD silhouette
      shows tree height).

## 9. Acceptance

- [ ] Sea at Y110; Mt Tam ≈ Y894; East Bay/SF hills plausible.
- [ ] **No** `ForestFloorSystem` NREs in `server-worldgen.log`
      (`grep -c ForestFloorSystem` stays flat).
- [ ] LOD treed across the pre-genned core; frontier beyond it safe + fast.
- [ ] No `Server overloaded` spam during normal play.

---

## Flags / confirm-before-running

Resolved (verified 2026-06-03):
- ✓ **`pipeline/build_heightmap.py`** present; `--source 3dep` path + exact
  command confirmed (step 2). Emits `.png` + `.bin` (VTOP v2) + `.meta.json`.
- ✓ **`/wgen pregen <range>`** confirmed; console-centers on world center,
  uncapped range, self-throttling, real-gen (trees, no NRE) (step 7).

Still to confirm:
1. **3DEP 1 m coverage** of the bbox (step 1) — the script queries USGS TNM;
   verify no big *land* nodata holes (water nodata is expected/masked).
2. **Heightmap size cap** (blocker) — the locked 35.6 km core (~2.5 GB)
   **exceeds the 2 GiB `short[]` cap** (≈32.7 km square at 1 m). Resolve
   first: shrink to ≤ ~30 km, or enable `gcAllowVeryLargeObjects` (+ RAM
   headroom for the ~2.5 GB array). See `../topo-worldgen/limits-and-sizing.md`.
3. **Disk** — ~1.2 M pre-genned real-chunk columns (≈3× Portland) = many GB
   under `sfbay/Saves` + the LOD store.
4. **MapSizeY 1024** assumes the fine core's max real terrain is Mt Tam
   (784 m → Y894). If the core ever moves to include higher real terrain,
   raise it (multiple of 32). And **keep `MapSizeX/Z` default** so console
   `/wgen pregen` centers on the core (step 7).
