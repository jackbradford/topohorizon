# Scaling beyond the ~30 km (1 m) limit — e.g. to 100 km/side

What the ~30 km × 30 km (1 m) cap actually is, whether it's inherent, and
what it takes to reach much larger worlds (say 100 km on each side).
Companion to [limits-and-sizing.md](limits-and-sizing.md).

## Headline

The cap is **almost entirely our implementation choice**, not a wall of
computing, this machine, or VS. `Heightmap.Load` reads the **entire grid
into one in-RAM `short[]`** (`new short[width*height]`); the "~32.7 km
square at 1 m" ceiling is a direct consequence of that single decision
(2 GiB single-object limit ÷ 2 bytes/cell ≈ 1.07 B cells). 100 km/side is
very achievable; the work is well-scoped and the LOD side barely cares.

## Where each limit comes from

For a hypothetical **100 km × 100 km at 1 m** (10 B cells = **20 GB**
heightmap; (100000/32)² ≈ **9.77 M** chunk columns):

| Bottleneck | Source | Inherent? | Recourse |
|---|---|---|---|
| Heightmap held as one `short[]` → 2 GiB object cap (~32.7 km), then int32 index cap (~46 km) | **Our implementation** (whole-grid load). The 2 GiB/int32 ceilings are .NET defaults, but *holding it all* is our choice. | **No** | Memory-map or tile the heightmap (below). |
| RAM to hold the grid (20 GB) | This machine (only because we load it whole) | No | mmap/tiling → resident set becomes small (paged). |
| Pre-gen CPU time (~5 days for 9.77 M columns ÷ ~23/s) | Inherent to worldgen work + this CPU + VS worldgen speed | **Partly** | *Don't* make the whole area real — coarse LOD for the far field (below). Faster CPU/more cores. |
| Disk for pre-genned chunks (~tens of GB) | Inherent (bytes), scalable | Partly | Only store the fine area; coarse far field is a tiny heightmap. |
| Build pipeline holds whole grid in numpy | Our pipeline | No | Tiled reproject/encode. |
| `searchRadius` (single feature spans whole map → ~50000) | Our / IWRW design | No | Tile the feature (one per region) if spawn-find cost bites. |
| VS world coordinate range / chunk DB | **VS — and it's fine** (millions of blocks/axis; 100 km = 3125 chunks) | Not a limit | — |

**So:** VS itself is *not* the binding constraint (it scales to 100 km
comfortably). Computing isn't either (20 GB on disk, paged, is trivial on
64-bit). The real ceiling is our whole-array load; the one genuinely
inherent cost is pre-gen CPU/disk for *real* chunks — which is avoidable
for most of the area.

## Two meanings of "100 km" — very different costs

1. **100 km of *viewable* horizon** (see that far; walk a smaller detailed
   core): **feasible today, no architectural change.** This is the
   fine-core + coarse-wide hybrid (`../plan.sf-bay-world.md`). A 100 km
   coarse heightmap at 10–30 m is **~22–200 MB** — far under the cap — and
   feeds the distant `dem` LOD with **zero** worldgen/pre-gen.
2. **100 km × 100 km at full 1 m real terrain** (walk anywhere at 1 m):
   needs the heightmap re-architecture **plus** the inherent ~5-day
   pre-gen + tens-of-GB disk.

Most "I want a huge map" goals are case 1.

## The fix (for case 2): memory-map the heightmap — ✅ IMPLEMENTED (2026-06, commit 1e6fa8c)

`topo/src/Heightmap.cs` now memory-maps the `.bin` read-only and reads each
cell via `GetMetersAtPixel` at a long byte offset (no more whole-grid
`short[]`); `TopoFeature` reads through it. Parity-verified against the old
whole-array read on portland.bin (all 406 M cells match) via the
standalone `topo/tools/HeightmapParity` harness. So the 2 GiB / int32 / RAM
caps are gone — the 1 m extent ceiling is now **disk**. Original plan below.

The clean, contained change — not a rewrite:

- Replace the `short[] Data` whole-read with a **`MemoryMappedFile`** + a
  **long-indexed** accessor: cell `(px,pz)` lives at byte offset
  `16 + 2*((long)pz*Width + px)` in the `.bin`. The OS pages in only the
  cells worldgen is currently reading; since worldgen access is spatially
  local, **resident RAM stays small regardless of total size.** This kills
  the 2 GiB cap, the int32-index cap, *and* the RAM cap in one move — the
  new ceiling becomes **disk**.
- Touches `Heightmap.cs` (storage + `GetMetersAtPixel` → `long` offsets)
  and the one direct index in `TopoFeature.GetDirectHeight`
  (`map.Data[pz*Width+px]` — which itself int-overflows at 100 km, so it
  must route through the accessor and use `long`). Roughly a day + testing.
- **Pipeline tiling (the build-side counterpart — now the binding ceiling).**
  With the loader mmap'd, `build_heightmap.py` is the new size limit: it
  holds the whole reprojected grid in one numpy array (float32 dst ≈ 9 GB
  for portland2, ~40 GB for 100 km/side), so build RAM still scales with
  map size. The symmetric fix is to **stream the build by horizontal
  row-bands** (simplest for the row-major `.bin` — append strips
  sequentially) *or* write the output as a numpy **`memmap`** and reproject
  source into windows of it; either bounds RAM to one strip regardless of
  total size. Reproject each strip with a small **halo** for seamless
  edges; accumulate coverage/preview across strips; **parity-test
  tiled-vs-whole on a small map** (like the mmap loader was validated).
  Moderate, ~½–1 day, separable. portland2 itself fits in RAM with the
  portland server stopped, so this is the larger-maps / consistency
  investment, not a portland2 blocker.
- **`searchRadius` / single feature:** if a ~50000 searchRadius hurts IWRW
  spawn-find, tile the `TopoFeature` (one per region). Test first; likely
  deferrable.

**Cheaper interim (if you only want, say, 40–50 km, not 100):** store the
grid as a **jagged `short[][]`** (one array per row-band) to dodge the
2 GiB *single-object* cap. Still RAM-bound (no good for 100 km), but lifts
the ceiling to available RAM with minimal code. mmap/tiling is the real
answer for 100 km+.

## Does it affect the LOD side?

**Barely — the LOD side is already built to scale.** `LodColumnStore` and
`LodCoarseStore` already **page region files with LRU** (256 resident),
the client store windows to `MaxColumns`, and the render radius
(`LodChunkRadius`, ~8 km) is a sliding window around the player — all
**independent of world size**. A bigger world just means more region files
on disk + normal (now off-lock) LRU churn. And the coarse-wide `dem` LOD
is literally the recommended way to render a 100 km horizon. So increasing
extent stresses the **worldgen/heightmap** side, not the LOD side.

## Effort & recommended sequence

**Medium and incremental — not a fundamental rewrite.**

1. **For "see 100 km, walk ≤30":** nothing here is needed — just build the
   coarse-wide layer (Phase B of `../plan.sf-bay-world.md`).
2. **To raise the *fine* 1 m extent:** memory-map the heightmap loader
   (the single highest-leverage step; unlocks ~arbitrary extent on its own,
   disk-bound).
3. **To *build* huge fine heightmaps:** add tiled processing to
   `pipeline/build_heightmap.py`.
4. **Only if needed:** tile the `TopoFeature` to keep `searchRadius` sane.
5. The inherent costs that remain (pre-gen CPU ~days, disk ~tens of GB)
   are paid only for the area you make *real*; everything else stays coarse
   LOD.

## See also

- `../portland2/` — the first planned world that **requires** the mmap
  change (~47×48.5 km @ 1 m ≈ 2.28 B cells, past even the int32 cap); its
  build-checklist makes mmap "Phase 0".
- [limits-and-sizing.md](limits-and-sizing.md) — the cap + sizing/time formulas.
- `../plan.sf-bay-world.md` — the fine-core + coarse-wide hybrid (case 1).
- `../notes.pregen-and-trees.md` — why real chunks (pre-gen) are needed for trees.
