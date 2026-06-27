# Topographer

**Topographer builds Vintage Story worlds out of real places.** Give it a
bounding box anywhere on Earth and it generates that landscape from public
elevation data — real mountains, valleys, ridgelines and coastlines — for you to
explore in-game. Rivers and lakes are placed automatically from OpenStreetMap,
and sea level and climate are matched to the terrain's true scale.

Play your hometown, a national park, an entire mountain range — at anything from
1 block ≈ 1 metre (true scale) up to tens of metres per block for a whole region.

> Topographer is a worldgen **engine**: it ships no terrain of its own. You point
> it at a region with the included map-builder and it does the rest.

## Requirements

- **Vintage Story 1.21+**
- **[I Want Realistic Worlds (IWRW)](https://mods.vintagestory.at/iwantrealisticworlds)**
  core mod — Topographer is an add-on to it and won't load without it (it's a
  declared dependency, so the in-game mod manager installs it for you).
- A one-time **map-building toolchain** (Python 3 + GDAL) to turn a region into a
  heightmap — only needed when *creating* a map, not for players joining a server
  that already has one. See [`pipeline/README.md`](pipeline/README.md).

## Quick start

1. **Install** the IWRW core mod and Topographer into your `Mods/` folder.
2. **Build a heightmap** for your region with the pipeline (full guide in
   [`pipeline/README.md`](pipeline/README.md)):
   ```sh
   cd pipeline
   python3 -m venv .venv && .venv/bin/pip install -r requirements.txt
   VINTAGE_STORY_DATA=~/.config/VintagestoryData \
     .venv/bin/python build_heightmap.py \
       --bbox 45.45,-122.85,45.65,-122.55 \
       --block-size 1 --vertical-block-size 1 \
       --source 3dep --name myworld
   ```
   This writes `myworld.bin` / `myworld.meta.json` / `myworld_preview.png` into
   `<VintageStoryData>/Heightmaps/`. **Check the preview before a long pre-gen.**
3. **Point the mod at it** — in the world's `ModConfig/topo.json`:
   ```json
   { "name": "myworld", "floodLevelBlockOffset": 5 }
   ```
4. **Create a world** with the realistic-worlds world type. Your terrain is the
   real place. (True scale covers a large area — give a big map time to
   pre-generate, or explore as you go.)

## Where the terrain data comes from

All fetched automatically from the bounding box — nothing to download by hand:

- **Copernicus GLO-30** — 30 m, global (`--source copernicus`, default).
- **USGS 3DEP 1 m** lidar — United States, much sharper (`--source 3dep`).
- **Oregon DOGAMI** bare-earth lidar — fills US gaps (`--fill-dogami`).
- **OpenStreetMap** rivers/lakes, hydro-flattened (automatic).

## Build the mod from source

Requires the .NET 8 SDK.

- `VINTAGE_STORY` — your Vintage Story install dir (for the game DLLs).
- `IWRW_CORE` — a folder containing the IWRW core's `IWantRealisticWorlds.dll`
  (from the installed/unzipped IWRW mod).

```sh
IWRW_CORE="/path/to/iwrw" VINTAGE_STORY="/path/to/vintagestory" \
  dotnet build topo/Topo.csproj -c Release
```

The build produces the installable mod zip under `topo/bin/Release/`.

> Tested against IWRW `1.0.0-dev.7` on Vintage Story 1.21.x. IWRW's addon API is
> still evolving; if a build breaks against a newer IWRW, check its changelog.

## License

[MIT](LICENSE) for the mod and pipeline code. Generated maps carry the licenses
of their upstream data: elevation from Copernicus GLO-30 (ESA/DLR), USGS 3DEP and
Oregon DOGAMI; water from © OpenStreetMap contributors. Respect each source's
attribution when distributing worlds built from their data.
