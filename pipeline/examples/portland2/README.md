# Example world: `portland2` (the showcase)

`portland2` is the reference Topographer world: the **Portland / Vancouver
metropolitan area** — roughly **47 × 49 km** — rendered at **1 block = 1 metre**
from USGS 3DEP 1 m lidar. Real hills (Council Crest, the West Hills, Rocky Butte),
the Willamette and Columbia rivers, the whole street-scale terrain of a real city.

It's deliberately **big** — that scale is the point of the mod — so this is a
*worked example of how you build a world with Topographer*, not a quick or small
one. Every step here is the same for any region; only the bounding box, the name,
and the derived numbers change.

> This ships **no `.bin`** — a 1 m portland2 heightmap is ~4.6 GB, far past any mod
> host. You build it locally from public data with the command below. That's the
> mod's model: it's a worldgen *engine*, and this is the recipe for one world.

## What you'll need

- The pipeline toolchain (Python 3 + GDAL) — see [`../../README.md`](../../README.md).
- **Disk:** a few GB for the DEM tile cache + the **~4.6 GB** output `.bin`
  (+ tens of GB more if you pre-generate the world).
- **Time + patience:** it fetches 67 lidar tiles and streams a ~2.3-billion-cell
  grid. Not fast. See *Caveats*.
- Vintage Story **1.21+** with the **IWRW core** mod and **Topographer** installed.

## Step 1 — build the heightmap

```sh
# one-time: set up the pipeline venv (see ../../README.md)
cd pipeline
python3 -m venv .venv && .venv/bin/pip install -r requirements.txt

# build portland2 -> <VINTAGE_STORY_DATA>/Heightmaps/portland2.{bin,meta.json}
VINTAGE_STORY_DATA=~/.config/VintagestoryData sh examples/portland2/build.sh
```

That runs (see [`build.sh`](build.sh)):

```
build_heightmap.py --bbox 45.407,-122.927,45.843,-122.324 --source 3dep \
    --block-size 1 --vertical-block-size 1 --sea-level-block 110 --utm-zone 10 \
    --name portland2
```

OpenStreetMap rivers/lakes and beach grading are applied automatically. It prints
the grid size (**47233 × 48660 px**) and the max elevation — note both.

**Inspect `portland2_preview.png` before doing anything else.** Flat bands = `nodata`
holes over land (the WA / Clark County side of 3DEP can be patchy). If you see them,
fill from the WA DNR lidar portal — see [`../../../doc/topo-worldgen/dem-data-sources.md`](../../../doc/topo-worldgen/dem-data-sources.md).

## Step 2 — place the heightmap + mod config

The build already wrote the heightmap into `<VintageStoryData>/Heightmaps/`. Now
copy this example's config to your world:

```
<VintageStoryData>/ModConfig/IWantRealisticWorlds/topo.json   <-  examples/portland2/topo.json
```

See [`topo.json`](topo.json). The **origin overrides** in it centre portland2 on
the world centre and are specific to its pixel size — for another region recompute
`worldOriginXOverride = 512000 − width/2`, `worldOriginZOverride = 512000 − height/2`.
The `climate` block is a temperate Pacific-Northwest setting (warm valleys → cool
peaks); tune it to your region.

## Step 3 — world settings

A few values live in the world/server config, not `topo.json`. For portland2:

| Setting | Value | Why |
|---|---|---|
| **MapSizeY** | **992** | Multiple of 32, tall enough for sea (Y110) + the highest peak (~796 m) + headroom. Set it at world creation (world height) or in `serverconfig.json`. |
| **IWRW `searchRadius`** | **25030** | The map spans ~47 km; the feature must be findable to the far corners. Set in `ModConfig/IWantRealisticWorlds/core.json`. The server logs a `RequiredSearchRadius()` warning if it's too small. |
| **DefaultSpawn** | optional | Leave unset and VS picks, or set a point on land (e.g. central Portland) once you know where you want to start. |

Create the world with the **realistic-worlds** world type (IWRW). **Set the climate
before generating** — snow and vegetation are baked at generation time (temperature
itself updates live).

## Step 4 — launch

Start the server/world. Confirm in the log:

- `[IWRWTopo] Loaded portland2.bin: 47233×48660 blocks @ 1 m/block, origin (488384,487670)`
- `[IWRWTopo] climate: base 12C at Y110 … lowland 12C … -> highland …`
- `Spawned heightmap feature … covering …`, and **no** `RequiredSearchRadius` warning.

Then join and look around: sea at **Y110**, **Council Crest ≈ Y437**, temperate
green foothills (install Topographer on the client too so the climate visuals
match). Pre-generate for a filled-in world, or just explore as chunks stream.

> **Pairs with [Topo Horizon](https://mods.vintagestory.at/topohorizon):** it renders
> the distant LOD horizon past the chunk view distance — "see the horizon of your
> portland2 world." Optional, separate mod.

## Caveats (why "small to distribute" ≠ "quick to build")

- **USGS TNM API is flaky.** The 67-tile fetch (3 collections:
  `OR_OLCMetro_2019_A19`, `OR_PortlandMetro_B24`, `WA_FEMAHQ_2018_D18`) often fails
  mid-run. Tiles are cached — just **re-run `build.sh`**; once all tiles are local,
  add `--use-cached-tiles` to skip the network entirely.
- **WA / Clark County 3DEP gaps.** Inspect the preview; fill from WA DNR lidar if
  you see flat nodata over land.
- **Not byte-reproducible over time.** Source lidar and OSM edits change, so a
  future rebuild is the *same place* but not the *same bytes*.
- **It's a big build + a big world.** ~4.6 GB `.bin`, streamed build, tens of GB
  if you pre-generate. That size is the mod's appeal — plan disk and time for it.
