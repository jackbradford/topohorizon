# Real-world 1 m DEM data sources

Where to get the elevation data `build_heightmap.py` turns into a `topo`
heightmap, focused on **1 m lidar-derived DEMs** for **CA, OR, WA, MA**,
plus the national/portal sources that cover all of them.

> Resolution reality: "1 m DEM" = a gridded **bare-earth** raster derived
> from lidar. Source quality is graded by USGS as **QL1** (~8 pts/m²) or
> **QL2** (~2 pts/m²); both yield a 1 m DEM. Coverage is collected
> **project-by-project**, so always check the area before committing.
> Vertical datum is usually **NAVD88** (meters or US-survey-feet — confirm
> and convert). Reproject to a metric CRS (**UTM**) so 1 grid cell = 1 m =
> 1 VS block.

## National / multi-state (cover CA, OR, WA, MA)

| Source | What | Access |
|---|---|---|
| **USGS 3DEP** (3D Elevation Program) | The authoritative US program. **Project-based** 1 m DEMs where lidar exists (gaps between projects); seamless 1/3 arc-sec (~10 m) everywhere. | The National Map downloader (`apps.nationalmap.gov/downloader`); **TNM Access API** (`tnmaccess.nationalmap.gov/api/v1/products`, dataset `"Digital Elevation Model (DEM) 1 meter"`); AWS Open Data (`s3://prd-tnm/StagedProducts/Elevation/1m/Projects/<project>/`). |
| **USGS Seamless 1 m DEM (S1M)** | **New (production began 2025)**: a *gap-free*, pre-merged nationwide 1 m surface in 10 km COG tiles — avoids project-seam stitching. Best 1 m source going forward where published. | USGS Science Data Catalog / TNM (dataset `"Seamless 1 meter"`); not yet wired into `build_heightmap.py` (uses the project-based 1 m dataset). |
| **OpenTopography** | Portal + API over lidar point clouds and DEMs (hosts 3DEP + many state/academic collections); can generate custom-extent DEMs. | `opentopography.org` (API key). |
| **NOAA Digital Coast** | Coastal lidar/DEMs (often 1 m), great for shorelines/bays — relevant to SF Bay and the MA coast. | `coast.noaa.gov/dataviewer`. |

`build_heightmap.py` already pulls from two of these (see below).

## By state

| State | Best source(s) | Notes |
|---|---|---|
| **California** | USGS 3DEP (1 m); **CNRA / WERK** statewide lidar (CA Natural Resources Agency — `data.cnra.ca.gov`); OpenTopography (many CA datasets) | Near-complete 1 m statewide after the WERK push. SF Bay Area is well covered (also NOAA Digital Coast for the bay/coast). |
| **Oregon** | **DOGAMI** Lidar Data Viewer + the **Oregon Lidar Consortium** (`gis.dogami.oregon.gov`); USGS 3DEP | One of the strongest statewide lidar programs; downloadable bare-earth DTMs (often 1 m / 3 ft). |
| **Washington** | **WA DNR Lidar Portal** (`lidarportal.dnr.wa.gov`); USGS 3DEP | Statewide lidar, downloadable DTM/DSM rasters. (3DEP coverage thins toward some inland counties — cf. the Portland/Clark-County gap noted in `project-topo-in-game-testing`.) |
| **Massachusetts** | **MassGIS** LiDAR Terrain Data (`mass.gov` → MassGIS Data: LiDAR); USGS 3DEP (Northeast); NOAA Digital Coast (coast) | MassGIS publishes 1 m DEMs statewide (finer in places). |

## How `build_heightmap.py` fetches

- `--source 3dep` → queries the **TNM Access API**
  (`tnmaccess.nationalmap.gov/api/v1/products`) for 1 m DEM products
  overlapping the `--bbox`, dedupes by tile id, downloads the GeoTIFFs,
  mosaics, reprojects to `--utm-zone`, resamples to `--block-size`, runs
  the OSM water mask, encodes VTOP. **This is the path for 1 m worlds.**
- `--source copernicus` (default) → **Copernicus GLO-30** global 30 m
  (`copernicus-dem-30m.s3.amazonaws.com`). Works **anywhere on Earth** but
  is 30 m (no lidar detail) — use it for coarse-wide horizons or non-US
  regions, not for the fine 1 m core.

Tiles are cached under `--cache-dir` (default `~/.cache/vs-topo-tiles`).

### When TNM/3DEP doesn't have it (or you want better)

The state portals (DOGAMI, WA DNR, MassGIS, CNRA) sometimes have newer or
higher-quality lidar than TNM has ingested, and fill 3DEP gaps. To use
them today you'd download their GeoTIFFs manually and either (a) drop them
into the pipeline's tile cache so the mosaic step picks them up, or
(b) extend `build_heightmap.py` with a per-state fetcher. The
`project-topo-in-game-testing` memory documents a real 3DEP coverage gap
(Clark County, WA) and the mitigation (shift the bbox, or fall back to
Copernicus to fill nodata).

## Worked example — Portland/Vancouver metro (verified 2026-06)

A TNM Access API query for the portland2 bbox
(`bbox=-122.927,45.407,-122.324,45.843`, dataset "DEM 1 meter") returns
**67 GeoTIFF 1 m tiles from 3 projects** (all UTM, NAVD88):

- **`OR_OLCMetro_2019_A19`** (2019) — Oregon OpenLidar Consortium, metro.
- **`OR_PortlandMetro_B24`** (2024) — Oregon Portland metro (recent).
- **`WA_FEMAHQ_2018_D18`** (2018–19, WA FEMA **QL2**) — covers Clark County
  (Camas/Battle Ground) + Cowlitz/Skamania/Klickitat/Whitman.

So 1 m coverage **does** exist for Camas/Battle Ground (via the WA FEMA QL2
project) — but that project is known to be **partial over Clark County**
(see `project-topo-in-game-testing`: ~30 % nodata on a Columbia-crossing
bbox). Implications for portland2: you **will** mosaic ≥3 projects across
the Columbia, and should **audit for nodata over land** and fill WA gaps
from the WA DNR portal (QL2 → 1 m DTMs). `build_heightmap.py --source 3dep`
already fetches the 3 projects above; the WA-gap fill is the
manual/extension step.

> **S1M is NOT an option for this bbox (verified 2026-06):** a TNM query
> for `"Seamless 1-meter DEM (Limited Availability)"` over this bbox
> returns **0 tiles** — the 2025+ S1M rollout hasn't reached the Portland
> metro. So you **must** stitch the 3 project DEMs. S1M is the cleaner
> single-source option *only where it's published*, and even then it's
> derived from the same lidar — it won't create 1 m where none was flown.

## Plan: checking for missing data

1. **Pre-build (which tiles exist):** the TNM API query above *is* the
   coverage check — `build_heightmap.py`'s `fetch_3dep_tiles_for_bbox`
   runs it. Few/no WA tiles → expect gaps.
2. **Post-build (where the holes are):** **audit the output for nodata.**
   nodata encodes to **0 = flat sea level**, so it's visible in the
   `{name}.png` (a flat band) and detectable in the `.bin` (cells == 0
   over expected land). *Worth adding to the pipeline:* a `--coverage-report`
   that prints nodata % and a coverage mask PNG, so gaps are caught before
   a 27 h pre-gen rather than in-game.
3. **Fill (hierarchy):** there is no *true* no-data — the seamless **1/3
   arc-second (~10 m) DEM covers 100 % of CONUS**, so a 1 m gap only renders
   **flat** if left as nodata=0. Backfill order:
   a. **WA DNR portal** 1 m DTMs — a **separate source** from 3DEP (WA
      Geological Survey; not fetched by `--source 3dep`). Clark County is
      ~1 m QL2. Adds coverage only where WA DNR has a collection TNM
      doesn't (it largely mirrors the same FEMA QL2 lidar).
   b. **10 m 1/3 arc-second DEM** (or Copernicus 30 m) for *genuine* gaps
      where no 1 m lidar was flown — smooth/coarse, **not** flat.

> **Coverage note (portland2 bbox, verified 2026-06):** the WA (north-of-
> Columbia) strip returns **37 1 m tiles from 3–4 projects** — the WA FEMA
> QL2 *plus* the Oregon metro collections spilling across the Columbia
> (Portland-metro lidar is bi-state) — so it's better-covered than "partial
> QL2" implies. Most plausible residual 1 m gap: the far-northern edge
> (Battle Ground / rural N Clark County). Confirm with the post-build audit.

## Practical checklist before building a 1 m world

1. **Coverage** — confirm 1 m lidar exists for the whole bbox (3DEP
   coverage map / the state portal). Gaps → nodata → flat sea-level ground.
2. **Datum/units** — NAVD88; convert US-survey-feet → meters if needed so
   `sea_level_meters: 0` and elevations are true meters.
3. **CRS** — pick the UTM zone the bbox sits in (`--utm-zone`); CA/OR/WA
   coast ≈ zone 10; eastern MA ≈ zone 19. Don't span two zones in one map.
4. **Size** — keep it under the loader cap (~30 km square at 1 m); see
   [limits-and-sizing.md](limits-and-sizing.md).
5. **Water** — leave the OSM water mask on (don't `--skip-water-mask`) for
   coastal/bay/river regions.
