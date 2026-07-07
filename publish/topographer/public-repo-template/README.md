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

> **Want the whole thing, end to end, for a real place?**
> [`pipeline/examples/portland2/`](pipeline/examples/portland2/README.md) is a
> complete worked example — it builds the Portland/Vancouver metro (~47 × 49 km at
> 1 m) and covers every config value. It's the showcase world, and the honest
> walkthrough of what building one takes. The steps below are the general shape.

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
3. **Point the mod at it** — set `name` in
   `<VintageStoryData>/ModConfig/IWantRealisticWorlds/topo.json` (created on first
   run with sensible defaults, including a temperate [climate](#climate) you can
   tune):
   ```json
   { "name": "myworld" }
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

## Climate

Vintage Story's built-in climate is tuned for its compressed worlds — on real
1-block-per-metre terrain its altitude cooling freezes everything above ~150 m.
Topographer replaces it with an **elevation climate model**: you describe the
climate at the **lowest** terrain and the **highest**, and it interpolates by
height between them. Latitude is dropped, so the whole map is one climate that
varies only with elevation — warm valleys grading to cooler peaks.

It's configured by the `climate` block in `topo.json` (the shipped default is a
temperate example):

```jsonc
"climate": {
  // Block-Y each endpoint anchors to. null = auto-derive from the heightmap's
  // lowest / highest surface (recommended).
  "lowElevation":  null,
  "highElevation": null,

  // Each endpoint: a winter/summer temperature pair (°C) + rainfall (0..1).
  "lowland":  { "tempWinterC": 4,  "tempSummerC": 20, "rainfall": 0.55 },
  "highland": { "tempWinterC": -3, "tempSummerC": 14, "rainfall": 0.80 }
}
```

- The **mean** of each winter/summer pair drives worldgen (snow line, vegetation);
  the **spread** becomes the seasonal swing.
- Tune the two endpoints to your region. A **flat** region (e.g. Kansas): set both
  the same. A **mountainous** one (e.g. the Cascades): spread them apart.
- Remove the whole `climate` block to fall back to Vintage Story's default climate
  (not recommended for real terrain — the hills freeze).
- The mod is **server-authoritative** but **Universal**: install it on clients too
  so their in-game temperature and foliage colour match the world. Clients need no
  config — the server syncs the values on join. Clients without it can still play;
  they just see Vintage Story's default (cold-at-altitude) visuals.

Set the climate **before generating** the world (worldgen bakes snow and
vegetation at generation time; temperature updates live).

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
