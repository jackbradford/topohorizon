# Hydro-flattened water (heightmap v3)

**Status:** design, 2026-06-03. Replaces the absolute-depth OSM carve that made
rivers/streams look like trenches (steep, ~8 m uniform, half-filled) — see the
portland2 issues thread. Goal: every water body (river, stream, lake) sits flat
at **its own surface elevation** with a little depth and no trench, at any
altitude.

## Why the old approach failed
`build_heightmap.py` carved OSM water to **absolute** beds below sea level
(`_WATER_DEPTHS`: river −10 m→Y100, stream −3 m) and buffered stream centerlines
to a flat **8 m**, then the topo mod flooded to **one global level**
(`floodLevelBlock`). On flat near-sea floodplains that's ~fine; on a slope a
stream at Y160 gets an 8-wide cut straight down to Y107 with water only at the
bottom = a trench. A single global flood level can't fill water that sits above
it (elevated lakes/streams).

## Core idea
Carry the **water-surface elevation per cell** in the heightmap and have the mod
flood each water column to *its own* surface (plus a fixed depth carved below
for a real bed). No global flood for mapped water.

## Encoding — heightmap format **v3**
int16 meters-from-sea, as before, but:
- **Land** cell: `value = elevation_m` (≥ 0 here).
- **Water** cell: `value = −(surface_m + 1000)` → always `≤ −1000`.
  Decode: `value ≤ −1000` ⇒ water, `surface_m = −value − 1000`; else land.
  (1000 offset keeps water clearly distinct from any below-sea land.)
- Topo mod, water cell: rock top at `sea + surface − DEPTH`, water layer
  `… → sea + surface`. `DEPTH` = `waterDepthBlocks` (topo.json, default 4).
- v2 readers break on v3 → bump the magic/version; update all readers + parity.

## Surface algorithm (pipeline)
1. Reproject DEM (lidar; over water the DTM ≈ the water surface, but often
   nodata → must not be trusted per-cell).
2. Rasterize the OSM water mask (polygons + buffered lines) → `is_water`.
3. **Water surface = local valley-floor level**: a low percentile (~15th) /
   min of the DEM over a window (≈ ±80 m) at each water cell — robust to
   lidar nodata-over-water and spikes; follows river gradients downhill;
   ~flat for lakes. Computed streaming with a halo (like void-fill), or on a
   coarse drainage grid + upsample. (Exact method pinned during the test.)
4. Encode water cells as `−(surface+1000)`; land = void-filled elevation
   (void-fill **land only**, never water).
5. Drop `_WATER_DEPTHS` absolute carve. Keep the **global flood**
   (`floodLevelBlockOffset`, now **+5**) only as a catch-all for low cells the
   OSM mask *missed* — per-cell water takes precedence where present.

## Files touched
- `pipeline/build_heightmap.py` — water masking → surface + v3 encode.
- `topo/src/Heightmap.cs`, `TopoFeature.cs` — decode v3 (water → surface−depth
  rock + water to surface).
- `topo-horizon/src/Heightmap.cs` + LOD extract — decode v3.
- `topo/tools/HeightmapParity` — v3.
- `topo.json` — `waterDepthBlocks` (default 4).

## Test gate (BEFORE the 28 h pregen)
Build a **small bbox with a sloped river** (Sandy River gorge, or a Coast Range
/ Tualatin-foothills stream) at 1 m → deploy → small pregen → connect: confirm
the river holds water **flat per reach at its elevation**, with banks and a
shallow bed, **no trench**. Only then full build + pregen.

## Staged plan
1. Pipeline: surface computation + v3 encode (+ keep flood +5 catch-all).
2. Topo mod + topo-horizon decode + parity harness → v3.
3. Small-bbox build + in-game test (the gate). Iterate on window/depth.
4. Full build (batches: hydro-flatten + flood +5 + the saltpeter/deposit fix).
5. Wipe save + full `/wgen pregen 760` (~28 h).

Related: [[project-portland2]], `README.md` "Worldgen" (water section).
