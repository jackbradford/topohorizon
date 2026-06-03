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
| **USGS 3DEP** (3D Elevation Program) | The authoritative US program. 1 m DEMs where lidar exists; seamless 1/3 arc-sec (~10 m) everywhere. | The National Map downloader (`apps.nationalmap.gov/downloader`); **TNM Access API** (`tnmaccess.nationalmap.gov/api/v1/products`); AWS Open Data (`s3://prd-tnm/StagedProducts/Elevation/1m/Projects/<project>/`). |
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
