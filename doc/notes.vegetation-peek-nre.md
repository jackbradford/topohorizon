# Vegetation-pass LOD peeks trigger vanilla worldgen NREs

**Status**: open, root-caused 2026-06-02. Discovered while chasing the
"lag when traveling far into un-pregenerated terrain" tail of
`notes.lag-and-close-lod.md` (issue 1). The server-tick lag itself was
fixed (off-lock store I/O); this is the *remaining* new-terrain cost and
a correctness bug in the LOD peek path. No fix applied yet — user chose
to document and decide later.

## Symptom

`server-worldgen.log` fills with `NullReferenceException`s during
worldgen, all labelled `pass Terrain`. Two sites:

```
NRE at ForestFloorSystem.CreateForestFloor(...) :86
   <- GenVegetationAndPatches.genTrees :500       (via TreeGenInstance.GrowTree)
   <- GenVegetationAndPatches.OnChunkColumnGen :253

NRE at BlockFruitTreeBranch.TryPlaceBlockForWorldGen(...) :299
   <- BlockPatch.Generate :292
   <- GenVegetationAndPatches.genPatches :359
   <- GenVegetationAndPatches.OnChunkColumnGen :251
```

Scale (this world, seed 344259632): **32,938 exceptions** total since
2026-06-01, **270 in a 6-minute roam** into fresh terrain. The log had
grown to **46 MB**, essentially all from this.

## Root cause

`HorizonServerMod.IssuePeek` runs the LOD ring peek with
`UntilPass = EnumWorldGenPass.Vegetation` (HorizonServerMod.cs:994 —
chosen deliberately so distant LOD includes tree height; the
`HorizonConfig` comment still says "Terrain" and is stale). That makes
`PeekChunkColumn` run VS's vegetation generators, which assume the full
real-chunk-gen context that a peek does **not** set up:

- **`ForestFloorSystem.CreateForestFloor`** (decompiled lines 84–85):
  `blockAccessor.GetClimateAt(pos, …)` returns **null** during a peek
  (climate-map regions aren't materialised, esp. at region boundaries),
  then `climateAt.Temperature` derefs null. No guard in vanilla.
- **`BlockFruitTreeBranch.TryPlaceBlockForWorldGen`** (decompiled
  285/296): same null `GetClimateAt`, and `blockAccessor.GetBlockEntity`
  returns null in a peek (peeks don't spawn block entities) →
  `obj.TreeType` derefs null.

`ChunkPeekOptions` exposes only `UntilPass`, `OnGenerated`,
`ChunkGenParams` (verified by decompile) — there is **no** option to ask
the peek to supply climate / map regions / block entities. So the gap
can't be closed through the peek API.

Why only ~270/6min and not every column: only forested / fruit-bearing
columns reach these generators, and `GetClimateAt` is null only where
the surrounding map-region climate isn't available to the peek
accessor. VS's pass runner catches each NRE, logs it, and **aborts the
rest of that column's vegetation** — so those columns come back
*partially* treed. We pay the full 2–3× Vegetation-pass cost, emit the
exception + log, and still don't reliably get the canopy the pass was
meant to add.

## Why this matters (and what it is / isn't)

- It is **not** the server-tick stall (that was the in-lock 22 MB store
  I/O, fixed 2026-06-02 — see `notes.lag-and-close-lod.md`). Post-fix
  there are zero `Server overloaded` ticks while roaming.
- The **dominant** new-terrain cost is running the Vegetation pass for
  the whole LOD ring (≈2–3× Terrain), competing with VS's own on-demand
  real-chunk gen where the player outran pre-generation. The NRE itself
  (~0.75/s) is minor CPU; its real harms are the 46 MB log and silently
  failed/partial vegetation.

## Options (with trade-offs)

| Option | Effect on NRE | Effect on lag | Cost / risk |
|---|---|---|---|
| **A. Peek to `TerrainFeatures`/`Terrain`** instead of `Vegetation`. | Eliminated (generators never run). | **Reduced** — peeks ~2–3× cheaper. | "Sky-band": distant LOD ~50 blocks below real forest tops at the disc edge. ~1 line + comment. Lowest risk. |
| **B. Harmony null-guard** `CreateForestFloor` / `TryPlaceBlockForWorldGen`. | Eliminated (skip gracefully when context is null). | Unchanged or slightly **worse** (vegetation now completes instead of aborting). | New Harmony dependency (avail: `Lib/0Harmony.dll`, unused today); patches vanilla worldgen → fragile across VS updates. Keeps the canopy silhouette. |
| **C. Pre-generate** the explored region (`/wgen`). | Avoided (real gen has full context). | Avoided (no on-demand gen under the player). | Manual step; doesn't fix the peek path for genuinely-new exploration. |
| **D. Throttle peeks** (`LodGenChunksPerSec`, `MaxInFlightPeeks`). | Less frequent. | Reduced frequency, not per-peek cost. | LOD fills in slower when exploring. |
| **A + synthetic canopy** | Eliminated. | Reduced. | Adds a climate/forest-density height bump to the LOD surface so the silhouette approximates canopy without generating trees. ~tens of lines in the extractor/downsampler. Best result, most work. |

**Leaning:** A (or A+canopy) is the only option that improves the lag
*and* removes the NRE; B is purely a correctness/log-spam fix and
doesn't help (may hurt) performance. Decision deferred.

## Evidence / repro

- Worldgen log: `~/.config/vs-worlds/portland/Logs/server-worldgen.log`
  (`grep -c ForestFloorSystem.CreateForestFloor`).
- Decompiled sources used: `/tmp/vs-decompile/VSSurvivalMod/{ForestFloorSystem,GenVegetationAndPatches,BlockFruitTreeBranch}.cs`
  (via `ilspycmd VSSurvivalMod.dll -t <Type>`; see `reference-vs-decompile`).
- Peek call site: `topo-horizon/src/HorizonServerMod.cs::IssuePeek` (~:994).

## See also

- `doc/notes.lod-ring-peek-pipeline.md` — what the LOD ring peek is and
  the full source→stream pipeline this NRE sits inside (mental model).
- `doc/notes.lag-and-close-lod.md` — the server-tick lag work this
  branched off from (issue 1, now fixed off-lock).
