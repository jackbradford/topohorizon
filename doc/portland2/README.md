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
- **World height (MapSizeY): provisionally 1024** (= 32×32). Rationale:
  Council Crest 327 m → Y437; the box's tallest foothills ≈ 600–700 m →
  ~Y710–810; **1024 → headroom to 914 m**, safe with build room, and ÷32.
  (Y1200 is *not* a multiple of 32 — use 1216/1184 if you want it; but it's
  overkill and costlier per column on a world this big.) **Finalize from
  the max elevation the build reports** (`MapSizeY = ceil((110 + max_elev_m
  + headroom)/32)·32`).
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

## Scale / cost summary

| Item | portland2 (~47×48.5 km @ 1 m) |
|---|---|
| Heightmap `.bin` | ~4.56 GB (mmap'd; small resident RAM) |
| Loadable by current loader? | **No** — needs the mmap change |
| Build RAM (numpy) | ~4.6 GB array + reproject buffers (~10–15 GB peak); **tile the pipeline if the build box lacks RAM** |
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
