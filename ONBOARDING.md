# Vintage Story Topo Mods — Onboarding

Two mods for Vintage Story 1.21.x:

- **`topo`** — server-side worldgen, drives terrain from real-world DEM
  heightmaps via the IWRW core.
- **`topo-horizon`** — Universal (client+server), Distant-Horizons-style
  LOD renderer for distant terrain. Phase 0 prototype renders a coarse
  DEM-derived mesh; long-term direction is per-chunk summaries from real
  generated block content. See `doc/planning.full-lod-horizon.md` for
  goals and roadmap.

This document covers the development environment, the build/run loop,
generating heightmaps, configuring worlds, and the moving parts you'll
touch most often.

---

## Repo layout

```
.
├── topo/                                             worldgen mod (server-side)
│   ├── Topo.csproj                                   .NET 8, builds RealisticWorlds.Topo.dll
│   ├── modinfo.json                                  modid=topo, depends on iwantrealisticworlds
│   ├── src/
│   │   ├── Heightmap.cs                              loads .bin + .meta.json
│   │   ├── TopoFeature.cs                            IFeature + ILayeredFeature
│   │   ├── TopoFactory.cs                            singleton spawn in anchor plate
│   │   ├── TopoConfig.cs                             user config schema
│   │   └── TopoMod.cs                                ModSystem entry point
│   └── assets/
│       ├── game/worldgen/landforms.json              flattens vanilla landforms
│       └── iwrw-topo/config/topo.json                bundled default config
├── topo-horizon/                                     LOD renderer mod (Universal)
│   ├── TopoHorizon.csproj                            .NET 8, builds TopoHorizon.dll
│   ├── modinfo.json                                  modid=topohorizon, requiredOnServer:false
│   └── src/
│       ├── HorizonMod.cs                             ModSystem entry point
│       ├── HorizonConfig.cs                          user config schema
│       ├── HorizonRenderer.cs                        IRenderer; builds + draws LOD mesh
│       ├── DebugCubeRenderer.cs                      known-good wireframe-cube bisect probe
│       └── Heightmap.cs                              loader (copied from topo for Phase 0)
├── pipeline/
│   ├── build_heightmap.py                            DEM → .bin + .png + .meta.json
│   └── .venv/                                        Python deps (gitignored)
├── doc/
│   ├── notes.custom-mesh-rendering.md                VS custom-mesh rendering reference
│   └── planning.full-lod-horizon.md                  topo-horizon goals + roadmap
├── reference/                                        upstream clones (gitignored)
│   ├── iwrw/
│   └── vsmodexamples/
├── topographical-map-gen-mod-for-vintage-story.md    design notes
└── ONBOARDING.md                                     this file
```

---

## One-time setup

This is what's already on the box; written down so you (or anyone else) can
recreate it.

### .NET 8 SDK (mod build)

User-local install — no sudo needed.

```bash
cd /tmp
wget https://dot.net/v1/dotnet-install.sh -O dotnet-install.sh
chmod +x dotnet-install.sh
./dotnet-install.sh --channel 8.0 --install-dir $HOME/.dotnet
```

In `~/.profile`:

```bash
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH"
export VINTAGE_STORY="$HOME/.local/share/vintagestory"
export VINTAGE_STORY_DATA="$HOME/.config/VintagestoryData"
```

Verify: `dotnet --list-sdks` should show 8.0.x.

### Python venv (heightmap pipeline)

```bash
python3 -m venv pipeline/.venv
pipeline/.venv/bin/pip install rasterio numpy pillow requests tqdm shapely
```

### Vintage Story game

Download the Linux tarball from <https://account.vintagestory.at/downloads>
(needs your VS license). Pick a **1.21.x** build — IWRW core targets that
range. Extract:

```bash
tar -xzf vs_archive_<version>_linux.tar.gz -C ~/.local/share/
# This creates ~/.local/share/vintagestory/
```

You can skip `install.sh` for headless work; it's only needed if you want
desktop launchers or to bump `vm.max_map_count`.

### Reference clones (optional, for code-reading)

```bash
mkdir -p reference
cd reference
git clone https://github.com/itsELRe/VintageStoryMods.git iwrw
git clone https://github.com/anegostudios/vsmodexamples.git
```

These are gitignored. The IWRW core lives in `reference/iwrw/IWantRealisticWorlds - Core/`
and is referenced by `topo/Topo.csproj` as a sibling `<ProjectReference>`.

---

## Build loop

### `topo` (worldgen)

```bash
cd topo
dotnet build -c Release
```

Produces:
- `bin/Release/net8.0/RealisticWorlds.Topo.dll` (the mod binary)
- `bin/Release/Topo_v0.1.0-dev.zip` (deployable mod package)

### `topo-horizon` (LOD renderer)

```bash
cd topo-horizon
dotnet build -c Release
```

Produces:
- `bin/Release/net8.0/TopoHorizon.dll`
- `bin/Release/TopoHorizon_v0.1.0-dev.zip`

### Deploy to VS

```bash
cp topo/bin/Release/Topo_v0.1.0-dev.zip                $VINTAGE_STORY_DATA/Mods/
cp topo-horizon/bin/Release/TopoHorizon_v0.1.0-dev.zip $VINTAGE_STORY_DATA/Mods/
rm -rf $VINTAGE_STORY_DATA/Cache/unpack/Topo*
rm -rf $VINTAGE_STORY_DATA/Cache/unpack/TopoHorizon*
```

The IWRW Core zip also needs to be deployed once. Build it the same way from
`reference/iwrw/IWantRealisticWorlds - Core/`, copy to `Mods/`.

**Important:** clear the matching `Cache/unpack/...` directory whenever you
change a mod, or VS will keep loading the previously-extracted version.

`topo` is server-side only; `topo-horizon` is Universal
(`requiredOnClient: true`, `requiredOnServer: false`), so it must also be
installed in the client's `Mods/` directory — see "Running the VS client"
below.

#### Per-world deploy (Pattern A workflow)

If you're using per-world data dirs (see [Multiple worlds → Pattern A](#pattern-a-separate-data-dirs-per-world-recommended)),
`$VINTAGE_STORY_DATA` is not the server's data dir for the world you're
actually running. Replace it with the world-specific path.

The Portland world lives at `~/.config/vs-worlds/portland/`, so the
canonical deploy + cache-clear there is:

```bash
# topo-horizon (worldgen + LOD)
cp /tmp/TopoHorizon_v0.1.0-dev.zip ~/.config/vs-worlds/portland/Mods/ \
  && rm -rf ~/.config/vs-worlds/portland/Cache/unpack/TopoHorizon*

# topo (server-side worldgen) — same pattern
cp /tmp/Topo_v0.1.0-dev.zip ~/.config/vs-worlds/portland/Mods/ \
  && rm -rf ~/.config/vs-worlds/portland/Cache/unpack/Topo*
```

Staging via `/tmp` is the standard cross-user handoff (the repo lives
under `dev` at `/home/dev/var/repos/vs/` which is `drwx------`; the
`jack` user, who runs the VS client, can only see files staged in
world-readable locations like `/tmp`).

For server deploy as `dev`, copy straight from the build output:

```bash
cp /home/dev/var/repos/vs/topo-horizon/bin/Release/TopoHorizon_v0.1.0-dev.zip \
   ~/.config/vs-worlds/portland/Mods/
rm -rf ~/.config/vs-worlds/portland/Cache/unpack/TopoHorizon*
```

For client deploy (as `jack`, after `dev` has staged the zip in `/tmp`):

```bash
cp /tmp/TopoHorizon_v0.1.0-dev.zip ~/.config/VintagestoryData/Mods/
rm -rf ~/.config/VintagestoryData/Cache/unpack/TopoHorizon*
```

(The client uses its own data dir at `~/.config/VintagestoryData/`,
unrelated to the per-world server dirs — the client doesn't care which
world it connects to; the server does.)

---

## Generating a heightmap

The Python pipeline takes a lat/lon bbox, downloads DEM tiles, mosaics,
reprojects to UTM at your chosen block size, and writes a `.bin` + `.meta.json`
that the mod will load.

```bash
. ~/.profile
pipeline/.venv/bin/python pipeline/build_heightmap.py \
    --bbox 45.485,-122.779,45.665,-122.521 \
    --block-size 1 \
    --vertical-block-size 1 \
    --source 3dep \
    --name portland
```

### Key flags

| Flag | Meaning |
|---|---|
| `--bbox south,west,north,east` | WGS84 bounding box in degrees |
| `--block-size N` | Meters per VS block (horizontal). 30 = native SRTM/Copernicus. 1 = 3DEP. |
| `--vertical-block-size N` | Meters per VS block (vertical). Often equal to `--block-size`. |
| `--source copernicus\|3dep` | DEM source. Copernicus = global 30 m. 3DEP = US 1 m (lidar bare-earth). |
| `--name basename` | Output basename. Pipeline writes `<name>.bin`, `<name>.png`, `<name>.meta.json`. |
| `--output-dir PATH` | Default `$VINTAGE_STORY_DATA/Heightmaps/`. |
| `--skip-water-mask` | Skip the OSM Overpass water-polygon step. Required for the flood-fill mode (current default approach). |
| `--cache-dir PATH` | Where to cache downloaded DEM tiles. Default `~/.cache/vs-topo-tiles/`. |

### Outputs

Written to `$VINTAGE_STORY_DATA/Heightmaps/`:

- `<name>.bin` — 16-byte header + int16 LE elevations (meters from sea level).
  Consumed by the mod loader.
- `<name>.png` — same data as a 16-bit grayscale PNG for QGIS / GIMP preview.
  Not used by the mod.
- `<name>.meta.json` — block size, world origin, sea level, UTM bounds, source.

### Switching between heightmaps

In `$VINTAGE_STORY_DATA/ModConfig/IWantRealisticWorlds/topo.json`, set
`"name"` to the basename you want:

```json
{ "name": "portland", ... }
```

Restart the server to reload.

---

## Running the VS server

```bash
cd $VINTAGE_STORY
./VintagestoryServer --dataPath $VINTAGE_STORY_DATA
```

This starts a headless dedicated server bound to `localhost:42420` by default.
Watch for these log lines on a healthy startup:

```
[IWRWCore] FeatureRegistry initialized
[IWRWCore] Core mod loaded
[IWRWTopo] Loaded <name>.bin: WxH blocks @ N m/block, origin (X,Z)
[IWRWTopo] Registered topo factory; anchor plate (PX,PZ)
[IWRWCore] FeatureNetwork initialized
[IWRWCore] CustomGenTerra initialized (delta mode)
[IWRWTopo] Spawned heightmap feature in plate (PX,PZ) covering (X1,Z1) → (X2,Z2)
```

The "Spawned heightmap feature" line only fires once chunks are generated
inside the anchor plate (during initial spawn-chunk gen).

### Stopping the server cleanly

Any of:

- Type `/stop` into the server console (stdin of the running terminal).
- Press `Ctrl-C` in the server terminal.
- `pkill -TERM -f VintagestoryServer` from another shell.

All three trigger graceful shutdown — save then exit. Avoid `kill -9`; it
bypasses the save handler.

---

## Running the VS client

The client needs a real VS account (the server doesn't). Mods to install
on the client:

- **IWRW Core** — required. Universal, but without the assembly on the
  client side the client refuses to connect because it can't load shared
  code referenced by `topo`.
- **`topo-horizon`** — required if you want the distant-LOD view.
  Universal mod with `requiredOnServer: false`, so the server tolerates
  clients that lack it, but to actually see the LOD mesh the client
  needs the zip.
- **`topo`** itself is server-side only; do not deploy it on the client.

```bash
# As jack:
mkdir -p ~/.config/VintagestoryData/Mods
cp /tmp/IWRW-Core_v1.0.0-dev.1.zip          ~/.config/VintagestoryData/Mods/
cp /tmp/TopoHorizon_v0.1.0-dev.zip          ~/.config/VintagestoryData/Mods/
# (Stage via /tmp because /home/dev is drwx------)

cd ~/.local/share/vintagestory   # or wherever you installed it
./Vintagestory
```

In the launcher: **Multiplayer → Direct Connect → `localhost:42420`** (or
your server's IP if remote).

### .NET version mismatch

If `./Vintagestory` complains about needing `Microsoft.NETCore.App 8.0.0`:

```bash
cd /tmp
wget https://dot.net/v1/dotnet-install.sh -O dotnet-install.sh
chmod +x dotnet-install.sh
./dotnet-install.sh --channel 8.0 --install-dir $HOME/.dotnet
```

The 8 install sits alongside any older runtimes.

---

## Multiple worlds

Each world is identified by its `--dataPath`. Two patterns:

### Pattern A: separate data dirs per world (recommended)

```
~/.config/vs-worlds/
├── portland/        full VS data dir for Portland
├── bend/            full VS data dir for Bend
└── seattle/         …
```

To start a new world:

```bash
NEW=~/.config/vs-worlds/bend
mkdir -p $NEW/{Mods,Heightmaps,ModConfig/IWantRealisticWorlds}

# Symlink mods so you don't duplicate them
ln -sf ~/.config/vs-worlds/portland/Mods/* $NEW/Mods/

# Generate a heightmap into the new dir
VINTAGE_STORY_DATA=$NEW \
  pipeline/.venv/bin/python pipeline/build_heightmap.py \
    --bbox 43.95,-121.45,44.12,-121.20 \
    --block-size 1 --vertical-block-size 1 --source 3dep --name bend

# Configure the mod for the new heightmap
cat > $NEW/ModConfig/IWantRealisticWorlds/topo.json <<EOF
{
  "name": "bend",
  "verticalMetersPerBlockOverride": null,
  "seaLevelBlockOverride": 220,
  "worldOriginXOverride": <see meta JSON>,
  "worldOriginZOverride": <see meta JSON>,
  "floodLevelBlockOffset": 5
}
EOF

# Launch
./VintagestoryServer --dataPath $NEW
```

The first launch will auto-create `serverconfig.json` and the rest of the
data dir structure.

### Pattern B: swap save files in one data dir

```bash
mv $VINTAGE_STORY_DATA/Saves/default.vcdbs $VINTAGE_STORY_DATA/Saves/portland.vcdbs
# next server start creates a fresh default.vcdbs
```

Simple but you have to also remember to swap `ModConfig/.../topo.json`,
`serverconfig.json` spawn settings, etc. for each world. Patter A is
saner for more than two worlds.

---

## Configuration reference

### `topo.json` — mod config

`ModConfig/IWantRealisticWorlds/topo.json` (live) or
`topo/assets/iwrw-topo/config/topo.json` (bundled default).

| Key | Type | Meaning |
|---|---|---|
| `name` | string | Basename of heightmap files in `Heightmaps/`. |
| `verticalMetersPerBlockOverride` | int? | Override the meta's vertical scale. |
| `seaLevelBlockOverride` | int? | Override VS's auto-detected sea level. Set to `~MapSizeY * 0.43137`. |
| `worldOriginXOverride` | int? | VS world coord for pixel (0,0). Usually `(512000 - width/2)` to center the heightmap on VS's worldgen-default spawn area. |
| `worldOriginZOverride` | int? | Same for Z. |
| `floodLevelBlockOffset` | int | Blocks above sea level to flood with water (default 5). Set to 0 to disable flooding. |

### `core.json` — IWRW core config

`ModConfig/IWantRealisticWorlds/core.json`. Most fields are vanilla IWRW;
the one to know about:

| Key | Meaning |
|---|---|
| `searchRadius` | Must be ≥ the worst-corner overhang from the anchor plate. Topo logs the required value at startup. For a 20 km region centered on (512k, 512k), you need ~10500. |

### `serverconfig.json` — VS server config

In `$VINTAGE_STORY_DATA/serverconfig.json`. Fields the topo workflow touches:

| Key | Meaning |
|---|---|
| `MapSizeX`, `MapSizeZ` | Total world dimensions. **Don't** shrink to match the heightmap — VS's spawn-find logic still uses ~`MapSize/2` for its center, so leave the default 1024000 and use `worldOriginXOverride` to shift the heightmap into that area. |
| `MapSizeY` | World height. Default 256 clips terrain at Y=255. For a 1 m/block world with mountains > 150 m above sea level, bump to 512. Pushes VS sea level up to ~220. |
| `DefaultSpawn` | `{x, y, z}` block where players appear. May be ignored on first-world-creation; F3 in VS shows coords relative to *world spawn* (`MapSize/2`), not `DefaultSpawn`. |
| `MaxChunkRadius` | Max view distance the server will serve (in chunks). Default 12. Bump to 32–96 for solo play. Live-editable via `/serverconfig maxchunkradius N` on the server console. |

---

## Useful in-game commands

After connecting, type these in chat. Most need op:

```
/op <yourname>                      grant admin to yourself (run on server console first time)
/gamemode 2                         creative mode w/ fly
/time set 12000                     noon
/time speed 60                      60× day-night cycle
/weather setir clear                clear weather immediately
/tp =510884 ~ =516606               absolute teleport (= prefix forces absolute, ~ keeps current Y)
/tp ~ 350 ~                         move up to Y=350
/serverconfig maxchunkradius 48     live view-distance bump
/clearchunks 8                      regenerate chunks in 8-block radius (use after config changes)
```

---

## Heightmap region tips

- VS's worldgen anchors around world `(MapSize/2, MapSize/2)` = `(512000, 512000)` for the default 1024000 MapSize. Center the heightmap there via `worldOriginX/Z` so the player's initial spawn lands inside the data.
- F3 displays player coords **relative to world spawn**, so the readout numbers will be `(player_x - 512000)`. Convert with `+512000` to compare to absolute config values.
- 3DEP 1 m coverage is patchy on the WA side of the Columbia. For Portland metro, restrict bboxes mostly to Multnomah and Washington counties (Oregon) and accept that pixels north of the river may be sparse.
- `RequiredSearchRadius` is logged at startup. If you see a warning, set `core.json` `searchRadius` to that value.

---

## Known sharp edges

- **Mod redeploy reminder.** `dotnet build` produces a new zip in
  `topo/bin/Release/`. You must `cp` it to `$VINTAGE_STORY_DATA/Mods/`
  **and** `rm -rf $VINTAGE_STORY_DATA/Cache/unpack/Topo*` for changes to
  take effect.
- **VS reads only one `.vcdbs` per run.** To start a fresh world, either
  delete `Saves/default.vcdbs` or change `WorldConfig.SaveFileLocation` in
  `serverconfig.json`.
- **`DefaultSpawn` may be ignored on world creation.** VS's worldgen
  computes its own spawn point and the F3 readout uses *that*, not
  `DefaultSpawn`. Workaround: just remember to add `+512000` when reading
  F3 numbers for our 1024000-MapSize worlds.
- **Pixel `0`** in the BIN means "nodata or sea level" — they're
  indistinguishable. Cells in 3DEP coverage gaps and cells at true sea
  level both encode as 0 and render the same way.
- **Moving / renaming a data dir doesn't rewrite paths inside it.** VS
  bakes absolute paths into `serverconfig.json` at world-creation time.
  If you relocate a data dir (e.g. `mv ~/.config/VintagestoryData
  ~/.config/vs-worlds/portland`) and then launch with the new
  `--dataPath`, the server will still try to open the *old* paths it
  saved internally and crash with `Unable to open or create savegame`.
  `--dataPath` controls where VS looks for the data dir, not what's
  stored inside. After relocating, grep + edit:

  ```bash
  grep -n '<old-absolute-path>' new-data-dir/serverconfig.json
  ```

  Common fields to fix:
  - `WorldConfig.SaveFileLocation`
  - `ModPaths` (a list — both relative and absolute entries)
  - `LogPath` (if you set one explicitly)

  After that the server boots normally on the new path.
