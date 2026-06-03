# Topo world-gen mod — overview

`topo` is the **server-side world-generation** mod (the IWRW / "I Want
Realistic Worlds" add-on, namespace `RealisticWorlds.Topo`) that turns a
real-world elevation grid into Vintage Story terrain. It is distinct from
`topo-horizon`, which renders the *distant LOD* of that terrain.

This directory documents the mod thoroughly, with an emphasis on **what
sizes of world it can actually generate** — especially 1 m/block worlds
derived from 1 m lidar.

- **[limits-and-sizing.md](limits-and-sizing.md)** — hard limits, the
  size cap, RAM, world-height clamp, `searchRadius`, and the
  generation-time estimation formulas + worked tables. **Read this before
  picking a region size.**
- **[dem-data-sources.md](dem-data-sources.md)** — where to get real-world
  1 m DEM data (national + CA / OR / WA / MA), and how `build_heightmap.py`
  fetches it.
- **[scaling-beyond-30km.md](scaling-beyond-30km.md)** — how to push past
  the ~30 km (1 m) cap to e.g. 100 km/side: what's inherent vs. our
  implementation, the memory-map fix, and the (minimal) LOD-side impact.

Related: `../plan.sf-bay-world.md`, `../sf-bay-world/`,
`../notes.lod-ring-peek-pipeline.md` (LOD side),
`../notes.pregen-and-trees.md`.

## How it works

```
real-world DEM tiles                       pipeline/build_heightmap.py
  (USGS 3DEP 1 m, Copernicus 30 m, …)  ──►  mosaic → reproject to UTM →
                                            resample to N m/block →
                                            OSM water mask → encode
                                                    │
                                                    ▼
                              {name}.bin  (VTOP v2: int16 m-from-sea grid)
                              {name}.meta.json (scale/origin/sea-level)
                              {name}.png  (uint16, for human inspection)
                                                    │  loaded at server start
                                                    ▼
   topo mod (server)                          Heightmap.Load → short[] in RAM
     TopoMod  ── loads heightmap, registers a singleton TopoFactory
     TopoFactory ── places ONE TopoFeature in the IWRW "anchor plate"
                    (the plate containing the heightmap's center)
     TopoFeature ── per column: VS_Y = seaLevelBlock +
                                round(meters / verticalMetersPerBlock),
                    clamped to [1, worldHeight]; floods water up to
                    seaLevel + FloodLevelBlockOffset on low columns
                                                    │ as the player/`/wgen`
                                                    ▼ requests chunks
                              real VS chunks generated on demand & saved
```

Key source files (`topo/src/`):
- `Heightmap.cs` — VTOP v2 loader (whole grid → `short[]`); `meta.json` parse.
- `TopoMod.cs` — entry point; loads config + heightmap, registers the factory,
  warns if `searchRadius` is too small.
- `TopoFactory.cs` — singleton feature placement; `RequiredSearchRadius()`.
- `TopoFeature.cs` — per-column height (`GetDirectHeight`) + water flood
  (`GetColumnLayers`).
- `TopoConfig.cs` — config knobs (below).

## Heightmap format (VTOP v2)

`.bin`: `"VTOP"` magic + uint32 version(2) + uint32 width + uint32 height +
`width·height` **int16 little-endian** signed meters from sea level
(positive = land, negative = water bed). Row-major, **row 0 = NORTH edge**.

`.meta.json` (sidecar): `block_size_meters`, `world_origin{x,z}` (VS block
coords of pixel (0,0) = NW corner), `vertical{meters_per_block,
sea_level_block}`, `elevation{sea_level_meters, nodata_value}`,
`source{dem, bbox_wgs84, bbox_utm, utm_zone, utm_epsg}`.

## Config (`ModConfig/IWantRealisticWorlds/topo.json`)

| Key | Meaning | Default |
|---|---|---|
| `name` | heightmap basename in `<dataPath>/Heightmaps/` (`{name}.bin/.meta.json`) | `"topo"` |
| `verticalMetersPerBlockOverride` | override meta's vertical m/block (null = use meta) | null |
| `seaLevelBlockOverride` | override meta's sea-level block Y | null |
| `worldOriginXOverride` / `worldOriginZOverride` | override meta's origin (used for the **MapSize-trap** shift) | null |
| `floodLevelBlockOffset` | flood water up to `seaLevel + this` on low columns (0 = off) | 5 |

Two other knobs live elsewhere and matter for big maps:
- **`core.json` `searchRadius`** (IWRW core) — must be ≥
  `TopoFactory.RequiredSearchRadius()` or far-corner chunks miss the
  feature and render flat. Scales with map size — see limits doc.
- **`serverconfig.json` `MapSizeY`** — world height; must exceed the
  tallest terrain column or peaks clamp. See limits doc.

## The MapSize trap (anchor alignment)

VS pre-gens/anchors worldgen at world ~(512000, 512000) regardless of
`MapSizeX/Y/Z`. Place the heightmap so its **center** lands there:
`worldOriginX = 512000 − width/2`, `worldOriginZ = 512000 − height/2`
(set via `worldOriginXOverride/ZOverride`). Console `/wgen pregen` also
centers on `MapSizeX/32/2`, so keep `MapSizeX` at its default. Details +
spawn math in the `project-topo-in-game-testing` memory.
