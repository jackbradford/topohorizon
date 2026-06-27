# Topo heightmap pipeline

`build_heightmap.py` turns a real-world bounding box into the heightmap file the
[Topo](../topo) mod loads at world start. It downloads and stitches public
elevation (and OpenStreetMap water) for the region you ask for, reprojects and
resamples it to a Vintage Story block grid, and writes a compact binary plus a
metadata sidecar and a preview PNG.

You only need this toolchain to **create** a map. Players joining a server that
already has one don't need any of it.

## Prerequisites

- **Python 3.10+**
- **GDAL command-line tools** on your `PATH` — the script shells out to
  `gdalbuildvrt`. This is a system package, *not* a pip install:
  - Debian/Ubuntu: `sudo apt install gdal-bin`
  - macOS (Homebrew): `brew install gdal`
  - Windows: install via [OSGeo4W](https://trac.osgeo.org/osgeo4w/) or conda
- The Python packages in `requirements.txt`.

## Install

```sh
cd pipeline
python3 -m venv .venv
.venv/bin/pip install -r requirements.txt
```

## Quick start

Bounding box is `south,west,north,east` in WGS84 degrees. Point
`VINTAGE_STORY_DATA` at the data folder of the world you want to feed; output
lands in `<that folder>/Heightmaps/`.

```sh
VINTAGE_STORY_DATA=~/.config/VintagestoryData \
  .venv/bin/python build_heightmap.py \
    --bbox 45.45,-122.85,45.65,-122.55 \
    --block-size 1 --vertical-block-size 1 \
    --source 3dep --name myworld
```

This writes three files into `…/VintagestoryData/Heightmaps/`:

| File                  | Purpose                                                        |
|-----------------------|---------------------------------------------------------------|
| `myworld.bin`         | The heightmap the mod loads (int16 metres, little-endian).    |
| `myworld.meta.json`   | Scale, sea level, world origin, source bbox — read by the mod.|
| `myworld_preview.png` | Downsampled colour preview (land grey, water blue, gaps red). |

**Eyeball the preview before a long pre-gen.** Red areas are coverage holes
(they encode to flat sea level), so red splotches mean you should pick a
different DEM source or widen the bbox.

Then tell the mod to use it — in the world's `ModConfig/topo.json`:

```json
{ "name": "myworld", "floodLevelBlockOffset": 5 }
```

## Where the data comes from

Everything is fetched automatically from the bounding box — you don't download
anything by hand.

| Flag                  | Source                                                              |
|-----------------------|---------------------------------------------------------------------|
| `--source copernicus` | **Copernicus GLO-30** — 30 m, global. Works anywhere on Earth. *(default)* |
| `--source 3dep`       | **USGS 3DEP 1 m** lidar — United States only. Much sharper.          |
| `--fill-dogami`       | Fill US gaps with **Oregon DOGAMI** bare-earth lidar. Oregon only.  |
| *(automatic)*         | **OpenStreetMap** rivers/lakes, hydro-flattened. `--skip-water-mask` to disable. |

Downloaded tiles are cached under `~/.cache/vs-topo-tiles/`. To rebuild a map
offline from that cache (the discovery APIs are flaky and re-query every run),
add `--use-cached-tiles`.

## Key options

| Option                  | Default | Meaning                                                      |
|-------------------------|---------|--------------------------------------------------------------|
| `--bbox S,W,N,E`        | —       | **Required.** WGS84 degrees, `south,west,north,east`.        |
| `--block-size`          | 30      | Real-world metres per block, horizontal. `1` = true scale.   |
| `--vertical-block-size` | 30      | Real-world metres per block, vertical.                       |
| `--sea-level-block`     | 110     | VS block Y that maps to sea level.                           |
| `--utm-zone`            | 10      | UTM zone of the region (see below).                          |
| `--name`                | topo    | Output basename.                                             |
| `--output-dir`          | `$VINTAGE_STORY_DATA/Heightmaps` | Where the three files go.            |
| `--beach-width`         | 0       | Soften steep shorelines within N blocks of water into ramps. |
| `--no-fill-voids`       | off     | Leave DEM holes as flat sea level instead of interpolating.  |

Run `build_heightmap.py --help` for the full list.

### Pick the right UTM zone

The default zone 10 covers the US Pacific Northwest. For anywhere else, set
`--utm-zone` (northern hemisphere) — roughly:

```
zone = floor((longitude + 180) / 6) + 1
```

e.g. London (-0.1°) → zone 30, Denver (-105°) → zone 13, Tokyo (139°) → zone 54.
A wrong zone skews the projection across the map.

## Scale, in practice

`--block-size 1` is true scale (1 block ≈ 1 m): faithful but enormous — a 0.2°
box is already ~20 km across and millions of chunks to pre-generate. Larger
block sizes (e.g. 30) cover a whole region at the cost of fine detail. Start
small, check the preview, then commit to a pre-gen.

## Translating real-world coordinates

`geo_coords.py` converts WGS84 lat/lon to the VS block `(X, Z)` for a built
world, and back. It's world-agnostic — every world-specific number (UTM zone,
anchor, block size, sea level) comes from the world's `<name>.meta.json`.

```sh
# lat/lon -> game (X, Z, and Y looked up from the .bin if it sits next to the meta)
.venv/bin/python geo_coords.py --meta …/portland2.meta.json \
    --origin 488384 487670  45.5189 -122.6793
# -> lat=45.5189 lon=-122.6793  ->  X=507763 Z=523851 Y=126 (land 16m)

# game -> lat/lon
.venv/bin/python geo_coords.py --meta …/portland2.meta.json \
    --origin 488384 487670 --inverse  507763 523851
```

Pass any number of pairs; add `--json` or `--tsv` for scripting.

**In-game HUD coordinates.** The coordinates shown in the VS HUD are *spawn-relative*
(X/Z), not absolute. Pass the server's `DefaultSpawn` `x z` (from `serverconfig.json`)
via `--hud` and the tool adds that offset for you. The HUD Y is already absolute, so
give only X/Z pairs.

```sh
# HUD "14618 / 300 / -9611" -> lat/lon  (drop the Y; pass spawn x z)
.venv/bin/python geo_coords.py --meta …/portland2.meta.json \
    --origin 488384 487670 --inverse --hud 507777 523852  14618 -9611
# -> HUD 14618/-9611 (X=522395 Z=514241)  ->  lat=45.604715 lon=-122.491176
```

In forward mode `--hud` additionally reports the HUD offset next to the absolute `(X, Z)`.

**The origin-override gotcha.** `meta.json` records `world_origin` as whatever
was passed to `--anchor-world-x/-z` (often `0,0`). A *deployed* world normally
shifts pixel `(0,0)` elsewhere via `worldOriginXOverride` / `worldOriginZOverride`
in its server `topo.json` (and the client `topohorizon.json`). Pass that with
`--origin X Z` or the results are off by the shift — the tool warns when the
meta origin is `(0,0)` and you didn't supply one.

## Data attribution

Elevation: Copernicus GLO-30 (ESA/DLR), USGS 3DEP, Oregon DOGAMI. Water:
© OpenStreetMap contributors. Respect each source's licensing/attribution when
distributing worlds built from their data.
