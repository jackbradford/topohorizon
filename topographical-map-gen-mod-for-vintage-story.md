# Real-World Topographical Maps in Vintage Story

A reference compiled from research conducted May 2026. Covers the current state of using real-world elevation data to drive Vintage Story terrain generation, and the development environment needed to build such a pipeline on Debian 12.

## Summary

It's possible. As of February 2026 the missing piece of plumbing has appeared in the form of a core mod that accepts external heightmaps. To my knowledge nobody has yet published a polished end-to-end "load real-world coordinates → playable VS map" tool — you'd be doing some of the assembly yourself.

## Background and community history

Vintage Story's worldgen is procedural and noise-driven, using a mix of weighted octave, Perlin, and normalized simplex noise to build seven internal noise maps that drive landform, climate, rock strata, and ore placement. See the [Terrain Generation wiki page](https://wiki.vintagestory.at/Terrain_Generation) for the full pipeline.

Historically the game did not expose a clean hook for "here's an externally-supplied heightmap, please use it." A [May 2024 forum thread](https://www.vintagestory.at/forums/topic/12485-would-it-be-able-to-have-a-pre-generated-real-world/) asked exactly this question and the consensus was that it would be possible but nobody had done it yet — "it's just a matter of time."

That time arrived in February 2026.

## The IWRW core mod (the key piece)

[**I Want Realistic Worlds (IWRW)**](https://mods.vintagestory.at/iwantrealisticworlds) by `itselre`, first released 21 February 2026.

The mod's own description:

> Core mod needed for landform addons. Feed it heightmaps per column and it will properly add it to worldgen — climate maps, heightmaps, oceanmaps and beachmaps automatically added! Itself it doesn't do anything.

Key facts:

- Open source: [github.com/itsELRe/VintageStoryMods](https://github.com/itsELRe/VintageStoryMods)
- C# (.NET), the same stack as the game itself
- Currently targets Vintage Story **1.21.0 – 1.21.6**, marked dev/testing
- Single developer, ~600 downloads at the time of writing — very early
- Ships three example add-ons (Ridges, Lakes, Volcanoes) and one tool add-on (Flattened Vanilla Landforms) demonstrating the API

This is the first infrastructure I can find that lets you inject real-world elevation into worldgen cleanly, without patching the game internals or fighting the existing noise pipeline. The author injects height into the pipeline rather than replacing it, which they say keeps it compatible with most other worldgen mods (Terra Prety, Rivers, etc.).

## Alternative: WorldEdit schematics (smaller scale)

If you only want a smallish area (single mountain range, island, river valley), Vintage Story's built-in **WorldEdit** can import [schematics](https://wiki.vintagestory.at/Modding:Schematics) — JSON files describing a region of blocks. Each dimension can be up to **1024 blocks**.

You could convert a DEM to a schematic externally and import it with the `/we import` command. The tradeoff: terrain is frozen as placed blocks. There is no native climate/biome/ore behavior matching it — the game treats it as imported geometry, not generated terrain. Fine for a one-off custom map, wrong tool for "Iceland in Vintage Story."

## The pipeline you'd build

1. **Source a DEM** for the region. Good free options:
   - **SRTM 1-arcsecond** (~30 m resolution, near-global) — the easy default
   - **Copernicus GLO-30** — higher quality, similar resolution
   - **USGS 3DEP** — best resolution, US only
2. **Process the DEM** to a 16-bit PNG heightmap matching your target VS world dimensions.
3. **Decide scaling.** VS chunks are 32×32 blocks. Default world height is 256 with sea level around 110. You're compressing real elevation into a much smaller vertical range. Decide:
   - Horizontal scale (e.g. 1 px = 1 block → 30 m of real terrain per block at SRTM resolution)
   - Vertical compression factor (Mt. Everest at ~8848 m won't fit literally; you'll squash)
4. **Write an IWRW add-on** in C# that reads your heightmap PNG and returns the right Y values per column. Fork one of the example add-ons (Ridges is probably the closest pattern). This is the part nobody has written yet as a generic, reusable tool.
5. **Test, iterate.** IWRW hot-reload should work with Rider per the wiki.

## Open problems beyond elevation

- **Climate.** Real-world temperature and precipitation grids would need to feed VS's climate maps too if you want geography-appropriate biomes (Sahara hot and dry, Siberia cold, etc.). IWRW says it touches the climate map alongside height, but mapping real climate data into it is up to whoever writes the add-on. Datasets like WorldClim (BIO variables) would be the natural input.
- **Oceans and coastlines.** IWRW says it doesn't modify oceanmap generation, so continents derived from height should "just work" — but interaction with mods like Terra Prety that also touch continent generation needs testing.
- **Rivers.** Vintage Story has a separate Rivers mod with its own watershed model. Whether your imported heightmap will produce sensible rivers is an empirical question.
- **Rock strata.** Real-world geology is not something VS's strata system models in detail; you'd be making artistic choices about how to map real bedrock to VS's 22 rock types.

## Development environment on Debian 12

Everything in this stack runs native on Debian 12. No Windows or macOS required at any step.

### The game

Linux is officially supported. From the [Linux install page](https://wiki.vintagestory.at/Installing_the_game_on_Linux): download the `.tar.gz` from the Vintage Story site and run `install.sh`, which puts the game in `~/.local/share/vintagestory/`. User data lives in `~/.config/VintagestoryData/`.

### .NET SDK

Vintage Story requires:

- **.NET 8 SDK** for game version 1.21.x (current IWRW target)
- **.NET 10 SDK** for game version 1.22.x and later

Debian 12's main repos do not ship either. Add Microsoft's apt source:

```bash
wget https://packages.microsoft.com/config/debian/12/packages-microsoft-prod.deb
sudo dpkg -i packages-microsoft-prod.deb
sudo apt update
sudo apt install dotnet-sdk-8.0   # or dotnet-sdk-10.0
```

Verify with `dotnet --list-sdks`.

### IDE

Both VS Code (with the C# extension) and JetBrains Rider work on Linux. The wiki confirms hot-reload works with Rider on Linux. Pick whichever you prefer.

**Important gotcha:** install your IDE via the native `.deb` or tarball, **not** Flatpak or snap. The sandboxing breaks the `VINTAGE_STORY` environment variable and .NET tooling integration that the mod template depends on.

Set environment variables (e.g. in `~/.profile` or `~/.xprofile`):

```bash
export VINTAGE_STORY=$HOME/.local/share/vintagestory
export VINTAGE_STORY_DATA=$HOME/.config/VintagestoryData
```

The official [vsmodexamples repo](https://github.com/anegostudios/vsmodexamples) builds out of the box with `dotnet build` on Linux once these are set.

### GIS and heightmap tooling

All apt-installable on Debian 12:

```bash
sudo apt install gdal-bin python3-gdal python3-rasterio python3-numpy python3-pillow qgis
```

- **GDAL** (`gdal_translate`, `gdalwarp`, `gdaldem`) — DEM conversion, reprojection, resampling, hillshading
- **QGIS** — GUI for previewing and clipping. Debian 12 ships an older version (~3.28); for current QGIS add the [official QGIS apt repo](https://qgis.org/resources/installation-guide/#linux). The Heightmap Export plugin installs from inside QGIS and exports 16-bit PNG heightmaps directly from DEM rasters.
- **Python** with `rasterio` + `numpy` + `pillow` — probably the path of least resistance for a custom scripted pipeline (DEM → resampled raster → squashed PNG → on-disk asset that your IWRW add-on consumes).

### Development loop

1. Pull a DEM with GDAL.
2. Script the conversion to 16-bit PNG in Python.
3. Write a C# IWRW add-on in VS Code or Rider that loads the PNG and returns Y values per column.
4. `dotnet build` — drop the resulting DLL into `~/.config/VintagestoryData/Mods/`.
5. Launch the game to test.

No part of this requires leaving Debian.

## Useful references

- IWRW core mod: <https://mods.vintagestory.at/iwantrealisticworlds>
- IWRW source: <https://github.com/itsELRe/VintageStoryMods>
- VS modding env setup: <https://wiki.vintagestory.at/Modding:Setting_up_your_Development_Environment>
- VS terrain generation overview: <https://wiki.vintagestory.at/Terrain_Generation>
- VS schematics format: <https://wiki.vintagestory.at/Modding:Schematics>
- WorldEdit commands: <https://wiki.vintagestory.at/How_to_use_WorldEdit>
- Official mod examples: <https://github.com/anegostudios/vsmodexamples>
- QGIS Heightmap Export plugin: <https://plugins.qgis.org/plugins/HeightmapExport/>
