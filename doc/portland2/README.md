# portland2 — a larger 1 m Portland/Vancouver metro world

**Status**: planning, 2026-06-03. A second Portland-area world (new data
path `/home/dev/.config/vs-worlds/portland2/`), kept **separate** from the
original `portland`.

## Why portland2

A deliberate **testbed to perfect the 1 m world-gen + LOD pipeline** —
including the recent M2.9 refinements (nearCutoff, bounded Pending,
off-lock store I/O, `LodPeekPass=Terrain`, pre-gen-for-trees) **and** the
**memory-mapped heightmap loader** — at a scale that *requires* the mmap
change, **before** we add the coarse-wide horizon. No coarse layer yet:
everything inside the boundary is real 1 m terrain; we don't care what's
beyond it.

Docs here: this README (goals, params, the mmap prerequisite, world-height
analysis) + [build-checklist.md](build-checklist.md) (executable steps).
Background: `../topo-worldgen/` (limits, scaling, DEM sources),
`../notes.pregen-and-trees.md`.

## Region

Four corners given (lat, lon); simplify to a rectangle:

| | lat | lon |
|---|---|---|
| NW | 45.84275 | −122.92712 |
| NE | 45.83558 | −122.34505 |
| SE | 45.42672 | −122.32385 |
| SW | 45.40690 | −122.90064 |

**Simplified rectangle:** N **45.843**, S **45.407**, W **−122.927**,
E **−122.324** → ≈ **47.0 km (E-W) × 48.5 km (N-S)**, UTM 10N (EPSG:32610).
Encloses Warren, Scappoose, Beaverton, Milwaukie, Gresham (OR) + Camas,
Battle Ground (WA) — the greater Portland–Vancouver metro, straddling the
Columbia.

## Locked parameters

- **Resolution:** 1 block = 1 m. **CRS:** UTM 10N.
- **Grid:** ≈ 47000 × 48500 px (exact from the pipeline). **~2.28 B cells →
  ~4.56 GB `.bin`.**
- **Vertical:** sea level **Y110**, 1 m/block.
- **World height (MapSizeY): size it TIGHT to the terrain** (revised — see
  the sea-level/climate note below). Council Crest 327 m → Y437; the box's
  tallest foothills ≈ 600–700 m → ~Y710–810. Use the **smallest ÷32 value
  above (110 + max_elev_m + a little build room)** — e.g. ~700 m →
  MapSizeY **832** (26×32), not 1024. Why tight, not generous: VS's *own*
  sea level = `0.431 × MapSizeY`, and the bigger that is above our Y110,
  the more VS's climate skews the lowlands warm (below). **Finalize from
  the build's reported max elevation:** `MapSizeY = ceil((110 + max_elev_m
  + ~64)/32)·32`.
- **World origin (MapSize-trap shift):** `worldOriginX = 512000 −
  width/2`, `worldOriginZ = 512000 − height/2` ≈ **(488500, 487750)**
  (use exact px). Set via `topo.json` / `topohorizon.json` overrides.
- **searchRadius:** ≥ ~half the larger dimension ≈ **24250 + margin → ~25000**
  (startup `RequiredSearchRadius()` prints the exact minimum).
- **LOD:** `DataSource:"voxel"`, `lodPeekPass:"Terrain"`,
  `lodNearCutoffBlocks:400`, `lodMaxPendingPerPlayer:30000`,
  `lodChunkRadius:256`. **No coarse-wide / dem layer** in portland2.

## Phase 0 prerequisite: memory-map the heightmap — ✅ DONE (2026-06, commit 1e6fa8c)

**Implemented and parity-verified.** `topo/src/Heightmap.cs` now memory-maps
the `.bin` (long-offset `GetMetersAtPixel`); `TopoFeature` reads through it.
The standalone `topo/tools/HeightmapParity` harness confirmed the mmap reader
matches the old whole-array read for every cell of portland.bin
(406,118,966 cells, checksums equal). So the loader can now handle
portland2-scale maps. Original rationale below.

At ~2.28 B cells, portland2 **exceeds the int32 array cap (2.147 B)** —
the current `Heightmap.Load` (`new short[width*height]`) would int-overflow
*and* exceed the max array length, so it **cannot load this world at all**
(this is past even the gcAllowVeryLargeObjects regime). So before
portland2 can run, implement the mmap loader (from
`../topo-worldgen/scaling-beyond-30km.md`):

- Replace the whole-grid `short[] Data` read with a **`MemoryMappedFile`**
  + a **long-indexed** accessor: cell `(px,pz)` at byte offset
  `16 + 2*((long)pz*Width + px)`. OS pages in only the cells worldgen
  reads (spatially local → small resident RAM).
- Touches `topo/src/Heightmap.cs` (storage + `GetMetersAtPixel` → `long`)
  and `topo/src/TopoFeature.cs` (line ~53 `map.Data[pz*Width+px]` →
  route through the accessor; it int-overflows at this size otherwise).
- **Parity-test on the *existing* portland first** (small, array-loadable):
  confirm mmap produces identical terrain before building portland2.
- `searchRadius ~25000` with a single `TopoFeature`: test; tile the
  feature only if spawn-find cost bites.

Effort: ~a day + testing. This is the main dev work for portland2; the rest
is data + config.

## Worldgen: water, sea level, climate, geology

What the topo mod does vs. what's VS-config (decide at world creation,
Phase 3+ — none of it blocks the heightmap build):

- **Water — handled by topo, no new code.** `build_heightmap.py`'s OSM
  water mask overrides water cells with an *absolute negative* bed
  (below-sea, < Y110); `TopoFeature.GetColumnLayers` floods **any** column
  whose top is `< floodLevelBlock = seaLevelBlock + FloodLevelBlockOffset`
  (110 + 5 = **Y115**) up to that level. Real 0 m → **Y110**.
  - **Why +5, and the trade-off:** the margin floods water the OSM mask
    *missed* and water whose **lidar surface** sits a few m above the 0 m
    datum (lidar returns the water *surface*, ~+2–3 m) — without it those
    render as dry flat "humps." **Cost:** it also floods genuinely-dry land
    between 0–5 m (Y110–115). So it's a trade, not an accuracy win:
    - offset **0** → water exactly at the datum, low dry land preserved, but
      un-masked/surface-above-datum water shows as dry patches (best for a
      *coastal/true-sea-level* world);
    - offset **+5** → catches more water, but submerges a thin 0–5 m dry band.
    The genuinely-accurate fix is per-water-body hydro-flattening (flood each
    body to *its own* surface) — a future pipeline refinement.
  - **For portland2:** the big rivers (Columbia/Willamette) are well-mapped
    in OSM → carved negative → correct at any offset; the offset only swings
    minor stuff. **Tune `FloodLevelBlockOffset` from the build preview**
    (the `{name}_preview.png` shows water vs. dry land) and **settle it
    before the ~27 h pre-gen** — it's applied at worldgen time, so changing
    it later needs regen. Default 5 errs toward "no dry water patches";
    drop to ~2 (or 0) to preserve more low dry land.
- **⚠️ VS's own sea level scales with height:** `TerraGenConfig.seaLevel =
  (int)(0.431 × MapSizeY)` (verified in VS GenMaps). So VS sea level is
  ~441 at MapSizeY 1024, ~359 at 832 — **never 110**. The topo feature
  overrides VS's water fill (proven: portland @ MapSizeY 512 → VS sea 220,
  yet water sits at ~110, not drowned). **But VS climate keys
  altitude-temperature off VS sea level**, so lowlands skew *warm* by
  ~(VSsea − 110) blocks (portland tolerates ~110; portland2 wants this
  small). → **Size MapSizeY tight** (above) to minimize it; a full fix
  would be a topo climate-override (new code, deferred).
- **Climate / biomes — VS config, not topo.** No climate handling in the
  mod. The temperate band comes from VS worldgen + worldconfig; ~47 km is
  small vs VS's climate scale, so it's ~uniform. To guarantee
  temperate/cool-wet PNW: set worldconfig global temperature, rainfall, and
  polar↔equator gradient at creation (portland used defaults).
- **Conifer/pine forests — fall out of climate.** VS picks tree species by
  climate (cool+wet → conifers); a PNW climate config yields conifer
  forests with no topo code.
- **Basalt / PNW geology — not handled; future work.** Rock strata are VS
  default (`GenRockStrataNew` + `rockstrata.json`). Making basalt
  intentional = VS rock-strata data config or a new topo geology feature.
  Not a Phase 1-2 blocker.

## Scale / cost summary

| Item | portland2 (~47×48.5 km @ 1 m) |
|---|---|
| Heightmap `.bin` | ~4.56 GB (mmap'd loader → small resident RAM) ✅ |
| Loadable by the loader? | **Yes** — mmap loader done (commit 1e6fa8c), parity-verified |
| Build RAM | **Bounded ~1 GB** — streaming/VRT build done (commit acc183c), parity-verified; no need to free RAM |
| Pre-gen real chunks | ~2.23 M chunk columns ÷ ~23/s ≈ **~27 h** |
| Disk (pre-genned + LOD store) | large — ~5× Portland's footprint; budget tens of GB+ |

## Data coverage (verified 2026-06)

A TNM Access API query for this bbox returns **67 GeoTIFF 1 m tiles from 3
projects** (all UTM/NAVD88) — so 1 m coverage exists across the whole metro,
**but we will stitch ≥3 collections** (different years):

- `OR_OLCMetro_2019_A19` (2019) — OR metro.
- `OR_PortlandMetro_B24` (2024) — OR metro, recent.
- `WA_FEMAHQ_2018_D18` (2018–19, WA FEMA **QL2**) — covers Clark County
  (Camas/Battle Ground), **but partial** there (~30 % nodata on a
  Columbia-crossing bbox, per `project-topo-in-game-testing`).

So **Camas/Battle Ground does have 1 m data**. In fact a WA-only (north-of-
Columbia) TNM query returns **37 tiles from 3–4 projects** — the WA FEMA
QL2 *plus* the OR metro collections spilling across the Columbia — so the
WA side is better-covered than "partial QL2" implies; the most plausible
residual gap is the far-northern edge (Battle Ground / rural N Clark Co.).
`build_heightmap.py --source 3dep` fetches all of these.

**Fill hierarchy for any holes** (there is no *true* no-data — the 10 m
1/3 arc-second DEM blankets CONUS; a 1 m gap only renders *flat* if left
as nodata=0):
1. **WA DNR Lidar Portal** — a **separate, 4th source** (WA Geological
   Survey; *not* fetched by `--source 3dep`), Clark County ~**1 m** QL2.
2. **10 m fallback** for genuine gaps (smooth, not flat).

**S1M is NOT an option** (TNM → 0 tiles for this bbox, verified 2026-06).
Details + sources: `../topo-worldgen/dem-data-sources.md`.
