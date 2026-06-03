# Topo world-gen — limits, sizing, and generation-time estimation

What constrains how large a world `topo` can generate (especially at
1 block = 1 m from 1 m lidar), and how long generating it takes.

## TL;DR

- **Heightmap size cap (the binding one):** the loader holds the *entire*
  grid in one `short[]`, and VS's runtime does **not** enable
  `gcAllowVeryLargeObjects` → the 2 GiB single-object limit applies →
  **≈ 1.07 billion cells ≈ 32.7 km × 32.7 km at 1 m.** Stay meaningfully
  under it (≤ ~30 km × 30 km ≈ 900 M cells ≈ 1.8 GB) for safety.
  > **Convention:** "**N km square**" / "**N × N km**" means N km *on each
  > side* (area N² km²). The cap is on **total cells = width × height**
  > (≈1.07 B at 1 m), independent of shape — so a rectangle like 20 km ×
  > 50 km (1.0 B cells) is equally valid.
- **Generation time** (pre-genning real chunks) ≈ `chunk_columns / R`,
  with `R ≈ 20–25 columns/s` (worldgen-bound on this box). A 30 km × 30 km
  1 m world ≈ **~11 h**.
- **World height** must exceed the tallest column or peaks clamp flat.
- **`searchRadius`** must grow with the map (≈ half the larger dimension).

## 1. Heightmap size — the hard ceiling

`Heightmap.Load` does `new short[width * height]` and reads the whole
`.bin` into it, held in RAM for the world's lifetime. Three ceilings, in
the order you hit them:

| Ceiling | Value | At 1 m/block | Notes |
|---|---|---|---|
| **2 GiB single-object** (default .NET; `gcAllowVeryLargeObjects` is **OFF** in VS) | `short[]` ≤ ~2^31 bytes → **~1.07 B cells** | **~32.7 km square** | The real limit today. Larger allocations throw. |
| **int32 element count / array max** | ~2.146 B cells | ~46.3 km square | Only reachable if very-large-objects were enabled (it isn't). |
| **RAM** | host-dependent | 1.07 B cells = 2.1 GB resident | Plus the VS server itself; loaded at startup, never freed. |

**Proven-good reference:** Portland — 20218 × 20087 = 406 M cells =
**812 MB** `.bin`, loads fine.

So with the current whole-array loader on the stock runtime, **a 1 m world
is capped at ~32.7 km square, and ~30 km square is the comfortable
ceiling.** Bigger needs one of:
- a **coarser** `block_size_meters` (e.g. 10 m → 10× linear extent for the
  same cell count — see the coarse-wide LOD idea in `../plan.sf-bay-world.md`),
- enabling `gcAllowVeryLargeObjects` in `VintagestoryServer.runtimeconfig.json`
  (buys up to the ~46 km int32 cap + the RAM to back it), or
- **re-architecting** the loader to tile / memory-map the grid (lazy
  per-region reads instead of one `short[]`) — the path to 100 km/side;
  see [scaling-beyond-30km.md](scaling-beyond-30km.md).

> ⚠️ This supersedes earlier notes that cited ~46 km. The **2 GiB object
> cap (~32.7 km square at 1 m)** is the real limit. In particular the
> SF-Bay "fine core" locked at ~35.6 km (~1.25 B cells ≈ 2.5 GB) is
> **over** the cap and must shrink to ≤ ~30–32 km (or use one of the
> escapes above). See `../sf-bay-world/phase-a-build-checklist.md`.

## 2. World height (vertical clamp)

`TopoFeature.GetDirectHeight` computes
`VS_Y = seaLevelBlock + round(meters / verticalMetersPerBlock)` then
**clamps to `[1, peakHeight]`**, where `peakHeight` derives from the
world's `MapSizeY`. So any terrain taller than the world flattens at the
top. Requirement:

```
MapSizeY  ≥  seaLevelBlock + (max_elevation_m / verticalMetersPerBlock) + headroom
```

At 1 m vertical with sea level Y110: a 1400 m peak needs `MapSizeY ≥ 1510`;
a 784 m peak (Mt Tam) needs `≥ 894`. `MapSizeY` must be a multiple of 32.
Taller worlds cost ~`MapSizeY/32` sub-chunks per column in memory / gen /
save / LOD-column size, so don't over-provision (e.g. 1024 for an 894 m
core, not 1600).

## 3. searchRadius (feature reach)

The single `TopoFeature` spans the whole heightmap but lives in one IWRW
plate. Far-corner chunks must query out to the anchor plate, so IWRW core
`searchRadius` must be ≥ `TopoFactory.RequiredSearchRadius()` ≈ the
heightmap's overhang beyond its plate (≈ half the larger dimension in
blocks). Portland (20 km): needed ~10109, set 10500. A 30 km world needs
~15000. Too small → far edges render flat (and the startup log warns with
the exact minimum). Large `searchRadius` adds some spawn-find cost.

## 4. Generation-time estimation

Building the heightmap is fast (minutes — a reproject + resample). The
slow part is **pre-generating real chunks** (needed for treed terrain +
treed LOD; see `../notes.pregen-and-trees.md`), via `/wgen pregen` which
calls real `LoadChunkColumn` and self-throttles.

```
blocks_per_side   = region_meters / block_size_meters       (= region_meters at 1 m)
chunk_columns     = (width_blocks / 32) × (height_blocks / 32)
pregen_seconds    ≈ chunk_columns / R          R ≈ 20–25 columns/s (this box; worldgen-bound)
heightmap_cells   = (width_m / bpb) × (height_m / bpb)
heightmap_bytes   = heightmap_cells × 2        (≈ RAM held at startup)
```

`R` is hardware- and worldgen-complexity-dependent; measure it on the box
by watching `/debug chunk queue` during a pregen and dividing columns done
by elapsed time. (The "~23/s saturated" figure comes from the peek-rate
analysis; real `/wgen` gen is in the same ballpark.)

### Worked table — 1 m/block (bpb = 1), R = 23/s

| Region | cells | `.bin` / RAM | chunk columns | pre-gen time | fits cap? |
|---|---|---|---|---|---|
| 10 × 10 km | 100 M | 200 MB | 97.7 k | **~1.2 h** | ✓ |
| 20 × 20 km (Portland) | 400 M | 800 MB | 391 k | **~4.7 h** | ✓ |
| 30 × 30 km | 900 M | 1.8 GB | 879 k | **~10.6 h** | ✓ (comfortable) |
| 32 × 32 km | 1.02 B | 2.05 GB | 1.00 M | **~12 h** | ✓ (at the 2 GiB edge) |
| ~32.7 × 32.7 km | ~1.07 B | ~2.15 GB | ~1.05 M | ~13 h | ⚠ 2 GiB limit |
| 40 × 40 km | 1.6 B | 3.2 GB | 1.56 M | ~19 h | ✗ over 2 GiB |
| 46 × 46 km | 2.1 B | 4.2 GB | 2.07 M | ~25 h | ✗ (int32 edge; needs VLO) |

Notes:
- **Disk:** each pre-genned column is `MapSizeY/32` sub-chunks; a
  30 km × 30 km core ≈ 879 k columns ≈ ~2× Portland's stored set → many GB under
  `Saves/` + the LOD store. Budget disk accordingly.
- **You only pre-gen where you want real chunks** (treed terrain you walk
  in). Distant terrain can be coarse LOD via the `dem` path with **no**
  chunk gen at all — so the pregen-time formula applies to the *fine* area,
  not the whole horizon. See `../plan.sf-bay-world.md` (hybrid).
- These are *saturated* numbers; normal play pre-gens far slower because
  the throttle yields to live chunk loading.

## 5. Other constraints

- **Single heightmap, loaded whole** — no built-in multi-heightmap or
  tiling. The fine/coarse hybrid (`../plan.sf-bay-world.md`) needs new
  support to load two at once.
- **nodata = 0 = sea level** — DEM gaps render as flat at-sea-level ground.
  Verify land coverage; the OSM water mask handles water bodies.
- **One UTM zone** per heightmap (the pipeline reprojects to a single
  `--utm-zone`); regions spanning two zones distort at the far edge.
