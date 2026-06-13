# Clipmap LOD — appearance tuning & gaps (R24 grain, vegetation, snow)

*Created 2026-06-12. Companion to `terrain-look-resolution.md` (R18–R23 look + depth),
`terrain-look-plan.md` (the fold-decoupling plan), and `clipmap-renderer-p4c.md`. Covers
the R24 distant-grain fix as deployed, how its tuning dials interact with the cubic-voxel
look, and two pre-existing "the LOD is a terrain-and-base-colour snapshot" gaps —
missing vegetation and missing snow — with their fix options and costs.*

## 1. R24 grain fix — what each dial actually does

R24 added id-mix **blended albedo** + **fractional surface height** to the pyramid
(needs `/buildpyramid`; rebuilt 2026-06-12). Observed effects and how to tune:

- **Blended albedo is the grain fix, and it is always on.** Folded cells store the top-2
  contributing block ids + a ratio; the client blends both colours at render. This is
  what kills the cell-to-cell *colour* speckle (the mode-flip grain), and it is
  independent of every dial below. Judge the rebuild on whether the distant-forest
  *colour* speckle is reduced vs R23 — nothing else affects that.
- **`lodFractionalHeight` (default 1.0) fights the voxel look — by design.** It lowers
  each surface cell's top toward the ~50%-solid crossing (up to ~half a block), which
  rounds off the very stair-steps that make the LOD read as cubes. So `1.0` looks "much
  less voxel"; `0.1` keeps ~90% of the blockiness with a sliver of height-smoothing.
  **It is NOT the grain fix** — it only reduces *height* shimmer, at the cost of
  blockiness. Set it purely on aesthetics: **0–0.2 for a crisp cubic look.**
- **`lodAmbientOcclusion` (default 0.45)** gives the cube-defining crease shading
  (R20). It adds a little of its own fine-grain on busy terrain; if the surface still
  looks noisy after fractional height is settled, drop it toward ~0.3.
- `lodSlopeShade` (R18 hillshade) is superseded by AO; keep it 0.

**Tuning order:** lock `lodFractionalHeight` low for the voxel look, then judge colour
speckle (albedo, fixed), then trim `lodAmbientOcclusion` if the surface reads busy. All
three re-bake on **reconnect**, no rebuild.

## 2. The "clearing" past the real terrain — the LOD has no trees

Observed: in the first LOD ring just beyond the loaded chunks there's a treeless
*clearing* where the real forest should continue; farther out it looks like forest
again. This is **not** a first-ring bug or a data hole — it is the global
**vegetation omission** showing up at the seam.

- The LOD is captured **terrain-only** (`LOD peek pass = Terrain` in the server log). We
  skip the **Vegetation** worldgen pass during column capture because running it on
  peeks produced 30k+ vanilla worldgen NREs (`project_topo_horizon_vegetation_peek_nre`).
  So **the entire LOD is treeless ground** — no canopy anywhere.
- Why it reads as a clearing up close but forest far away:
  - **First ring (level 0, per-block):** real chunks render tall textured canopies, then
    hand off to flat treeless LOD ground at the loaded edge. The missing canopy *height*
    plus the colour change reads as a clearing/depression, and at per-block resolution
    you can see it's genuinely bare ground.
  - **Farther rings:** the autumn-tinted ground (grass/soil with the November climate
    tint, which `block.GetColor` *does* capture) reads as "forest colour," and there are
    no nearby real trees to contrast against, so the absent canopy isn't noticed.
- **Fix (feasible, but the bigger rebuild).** The original blocker is now mitigated:
  `VegetationPeekGuard` patches the 2 vegetation-peek NRE sites (loaded; see server log).
  So re-enabling vegetation capture — real distant trees (canopy height + leaf colours)
  — is viable. Cost: vegetation lives in the **level-0 capture**, so it needs a
  `fillbase` re-capture *and* a `/buildpyramid`, i.e. the engine-bound rebuild, not the
  buildpyramid-only one. Deferred pending a decision.

## 3. Snow — a seasonal render overlay we don't replicate

Observed: near (real) trees carry winter snow (late November), but the LOD shows bare
autumn colours, no snow. Not forgotten and not deliberately dropped — snow lives outside
the colour path we sample:

- We **do** capture seasonal **foliage** colour (autumn leaves) because that comes from
  `block.GetColor`'s climate tint.
- We **don't** capture snow because VS snow coverage isn't a block colour — it's a
  dynamic seasonal **render overlay** (a snow-accumulation level applied to blocks at
  render time from season/temperature, not a change to the block). The LOD bakes a
  static colour snapshot with no concept of snow accumulation.
- **Fix (shader-only, no rebuild).** Approximate it in the LOD fragment shader: blend the
  LOD colour toward white driven by the current season/temperature and a snowline
  elevation (`vWorldY` is already available). Not per-block accurate, but it would match
  the white winter horizon. Deferred pending a decision.

## 4. Status

- **R24 grain fix deployed** (pyramid rebuilt). Distant colour speckle addressed via
  blended albedo; fractional height is an aesthetic dial (keep low for the voxel look).
- **Open appearance gaps**, both pre-existing and independent of the grain work:
  - *Vegetation* (treeless LOD → seam clearing): fix = re-enable Vegetation peek now that
    `VegetationPeekGuard` exists; cost = `fillbase` + `/buildpyramid`.
  - *Snow* (no winter coverage on the LOD): fix = season/snowline whitening in the LOD
    shader; cost = client-only, no rebuild.
- Earlier-arc items still deferred: P4b server streaming (multiplayer), P5 far-depth
  pass (`clipmap-renderer-p4c.md`).
