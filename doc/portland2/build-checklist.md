# portland2 — build checklist

Executable steps to stand up portland2 (params + rationale in
[README.md](README.md)). Order matters: **Phase 0 (mmap) is a hard
prerequisite** — the world can't load without it.

## Phase 0 — memory-map the heightmap loader (REQUIRED) — ✅ DONE (2026-06, commit 1e6fa8c)

- [x] mmap in `topo/src/Heightmap.cs`: `MemoryMappedFile` +
      `MemoryMappedViewAccessor`; `GetMetersAtPixel` reads int16 at
      `16 + 2*((long)pz*Width + px)` (long throughout). No more `short[]`.
- [x] `topo/src/TopoFeature.cs` reads via `GetMetersAtPixel` (Data[] removed).
- [x] **Parity verified** with the standalone, VS-free harness
      `topo/tools/HeightmapParity` (diffs mmap vs whole-array read
      cell-by-cell): **PARITY OK on portland.bin** — all 406,118,966 cells
      match, checksums equal, out-of-range returns 0. Topo mod builds clean.
- [ ] (Defer unless needed) tile `TopoFeature` if `searchRadius ~25000`
      hurts IWRW spawn-find — evaluate when portland2 first runs.

## Phase 1 — acquire DEM

- [ ] 3DEP 1 m for the bbox (S 45.407 / W −122.927 / N 45.843 / E −122.324)
      via `build_heightmap.py --source 3dep` (TNM API). **Verified:** this
      bbox returns **67 tiles / 3 projects** — `OR_OLCMetro_2019_A19`,
      `OR_PortlandMetro_B24` (2024), `WA_FEMAHQ_2018_D18` (WA QL2). So we
      **stitch ≥3 collections** (all UTM/NAVD88 → align cleanly).
- [ ] **Audit for nodata over land** (esp. Clark County, WA — the WA QL2
      project is partial there). nodata = 0 = flat sea level: inspect the
      output `portland2.png` for flat bands. If holes:
- [ ] Fill WA gaps from the **WA DNR Lidar Portal**
      (`lidarportal.dnr.wa.gov`, QL2 → 1 m DTMs) — drop tiles into the
      pipeline cache (or extend the fetcher). (Seamless **S1M** does **not**
      cover this bbox yet — 0 tiles, verified 2026-06 — so it's not a fill
      option here.) See `../topo-worldgen/dem-data-sources.md`.

## Phase 2 — build the heightmap

**Command** (bbox = south,west,north,east):
```
pipeline/.venv/bin/python pipeline/build_heightmap.py \
    --bbox 45.407,-122.927,45.843,-122.324 \
    --source 3dep \
    --block-size 1 --vertical-block-size 1 \
    --sea-level-block 110 \
    --utm-zone 10 \
    --name portland2 \
    --output-dir /home/dev/.config/vs-worlds/portland2/Heightmaps
```
- [x] Build is **streamed/out-of-core** (VRT + row-bands, commit acc183c) →
      RAM bounded ~1 GB; no need to free RAM. `--band-rows` (default 2048)
      tunes it. Writes `portland2.{bin,meta.json}` + `portland2_preview.png`
      (no full `.png`; the preview replaces it).
- [ ] Record exact **`width_px` / `height_px`** and the reported **max
      elevation** (printed `BIN ... max=`) — finalizes the tight MapSizeY.

## Phase 3 — finalize world placement + height

- [ ] **MapSizeY** = smallest ÷32 above `110 + max_elev_m + ~64` — keep it
      **tight**, not generous (~700 m → **832**, not 1024). Why: VS sea
      level = `0.431·MapSizeY`, and a higher VS sea level skews the climate
      (lowlands warm). Expect ~Y437 Council Crest / ~Y710–810 max. See the
      README "Worldgen" section.
- [ ] **Origin** = `(512000 − width/2, 512000 − height/2)` ≈ (488500, 487750).
- [ ] **searchRadius** ≈ `⌈max(width,height)/2⌉ + margin` ≈ 25000
      (confirm against the startup `RequiredSearchRadius()` log).
- [ ] **DefaultSpawn** on land (e.g. central Portland) → `(originX+col,
      110+elev, originZ+row)` from the UTM pixel offset.

## Phase 4 — create the world dir + configs

- [ ] `mkdir -p /home/dev/.config/vs-worlds/portland2/{Heightmaps,Mods,ModConfig/IWantRealisticWorlds}`
- [ ] Heightmap → `portland2/Heightmaps/`. **Rebuilt** mod zips (Topo *with
      the mmap change*, IWRWCore, TopoHorizon) → `portland2/Mods/`; clear
      any `portland2/Cache/unpack/*`.
- [ ] `topo.json`: `name:"portland2"`, `worldOriginXOverride`/`ZOverride`,
      `seaLevelBlockOverride:110`, `verticalMetersPerBlockOverride:1`.
- [ ] `core.json`: `searchRadius` (Phase 3).
- [ ] `topohorizon.json`: `name:"portland2"`, `DataSource:"voxel"`, matching
      `seaLevelBlockOverride:110`/`verticalMetersPerBlockOverride:1`/origin,
      `lodPeekPass:"Terrain"`, `lodNearCutoffBlocks:400`,
      `lodChunkRadius:256`, `lodMaxPendingPerPlayer:30000`.
- [ ] `serverconfig.json`: `MapSizeY` (Phase 3), `DefaultSpawn`, fresh
      `Seed`/`WorldName`; **leave `MapSizeX/Z` default** (keeps console
      `/wgen pregen` centered on the core).
- [ ] **Climate config** (for temperate/cool-wet PNW): tune the worldconfig
      global temperature / rainfall / polar↔equator gradient at creation if
      the default band isn't temperate enough. (Topo doesn't set climate;
      conifer forests follow from a cool-wet climate.) See README "Worldgen".

## Phase 5 — launch + verify

- [ ] `VintagestoryServer --dataPath /home/dev/.config/vs-worlds/portland2`.
- [ ] Log: `[IWRWTopo] Loaded portland2.bin: W×H …`, anchor-plate,
      `Spawned heightmap feature … covering …`; `[TopoHorizon] LOD peek
      pass = Terrain`. Heed any `RequiredSearchRadius` warning.
- [ ] Confirm resident RAM stays modest (mmap paging working, not a 4.6 GB
      spike).

## Phase 6 — client + pre-gen + LOD

- [ ] Join; **`.topohorizon cache clear`** first (global client cache —
      don't let portland's cached LOD bleed in).
- [ ] Sanity: terrain matches the metro, water at **Y110**, no flat nodata
      over land (especially the WA side).
- [ ] **Pre-gen** from the server console: **`/wgen pregen 758`**
      (`⌈48500/64⌉`; centers on world center = the core). Real-gen → trees,
      `Done`, no NRE; self-throttled. Monitor `/debug chunk queue`.
      Budget **~27 h**.
- [ ] `/topohorizon repeek <radius>` → rescan re-peeks the now-treed
      `Done` chunks → treed detail-0.

## Phase 7 — acceptance

- [ ] Sea at Y110; **Council Crest ≈ Y437**; foothills plausible.
- [ ] **No** `ForestFloorSystem` NREs in `server-worldgen.log`.
- [ ] LOD treed across the pre-genned area; `.topohorizon vstat` healthy.
- [ ] No `Server overloaded` spam in normal play.

## Flags

1. **mmap correctness** — parity-test against portland before trusting it
   on portland2 (Phase 0). This is new code on the critical path.
2. **Build RAM** — ~4.6 GB array; tile the pipeline if needed (Phase 2).
3. **WA / Clark County 3DEP gap** — supplement with WA DNR lidar (Phase 1).
4. **Disk** — ~2.23 M pre-genned columns + LOD store; tens of GB+.
5. **MapSizeY** — finalize from the build's reported max elevation; 1200 is
   **not** ÷32 (use 1216 if you want ~1200; 1024 recommended).
