# Clipmap LOD — terrain-look plan (flat faces & distant grain)

*Created 2026-06-10. Companion to `clipmap-renderer-p4c.md` (renderer log) and
`seam-and-water-resolution.md` (the seam/water arc, now closed). This doc covers
the **next** LOD-polish arc: making the far terrain *read* like terrain. The core
insight comes from `simulation-vs-appearance.txt` (an external review of our fold);
this file is the worked, codebase-grounded plan derived from it.*

## 1. The two symptoms

From the 2026-06-10 horizon screenshot (`/tmp/scr-20260610-010.png`):

- **Flat vertical faces** on distant hills/escarpments (the red/blue annotations).
  A coarse LOD renders a hillside as a staircase of horizontal tops + tall vertical
  side walls; a slope that drops ~50–100 m over a short run collapses into one or two
  big vertical quads = a flat wall facing the camera. This is **geometry**, not
  shading — no per-face tint fixes a polygon that is genuinely vertical.
- **Grainy / scrambled near-ring forest** (the yellow annotation). The closest LOD
  ring is **level 0** (per-block columns, not folded), and a forest's per-block
  surface rendered as opaque cuboids reads as low-fidelity speckle next to the real
  chunks' textured canopy (the orange reference).

## 2. What R18 (hillshade) taught us

R18 added `lodSlopeShade` (default 0.6): a per-column fake surface normal derived from
neighbour **integer** heights, sun-lit, baked into the top-face colour
(`LodColumnMesher.cs`). It was the cheap first lever for "flat tops read flat."

Measured outcome:

- It does **not** address the flat *faces* — those are side walls; hillshade is
  tops-only, and by shading tops while walls stay flat-lit it can even *emphasise* the
  wall.
- **A/B (`lodSlopeShade: 0` vs `0.6`, reconnect):** turning it off was only a **small**
  improvement to the near ring. So R18 hillshade is a **minor aggravator** of the
  near-ring grain, not its cause. The bulk of the near-ring grain is inherent level-0
  per-block jaggedness.
- Why hillshade hurts at fine resolution: it computes a gradient from immediately
  adjacent columns. At 1–4 block spacing every micro-bump becomes a large gradient, so
  each column gets a near-random brightness in the clamp band = speckle. **Hillshade is
  a coarse-terrain tool; on a fine grid it amplifies noise.** It should be
  coarse-levels-only (scale strength by block-step), and ultimately fed *smoothed*
  heights (see §4).

## 3. The root cause — a non-linear fold can't anti-alias

Our downsample fold (`LodColumnDownsampler.DownsampleTo`) is well-designed for what it
was built for:

- **Block id**: per-Y **majority vote** (mode). You can't average block ids (the mean
  of stone and grass is nonsense), so mode is correct.
- **Surface height**: emerges from a per-Y **"solid ≥ threshold"** test → a
  median-ish height, robust to a lone spire. Also correct for occupancy.
- **Light**: actually **mean-filtered** over the contributing solid samples
  (`runSkySum / denom`). This one channel is already low-passed.

The problem: **mode and threshold are non-linear filters, and non-linear filters do
not anti-alias.** Averaging (a box filter) is a low-pass that attenuates the
high-frequency detail causing grain; mode/threshold do not. Worse, both are *maximally
unstable at their decision boundary*: a cell at 51% grass picks grass, its neighbour at
49% picks dirt — a hard categorical flip from a 2% difference. A column hovering near
50% occupancy at its top Y flips its surface between Y and Y+1, and at coarse LOD that
is a factor-tall jump. Rough/forest terrain hovers near ties constantly, so the fold
amplifies small variation into hard cell-to-cell flips = grain that is **baked into the
data**, independent of shading.

**The unifying idea (from `simulation-vs-appearance.txt`):** one categorical
representation is doing two different jobs — *simulation* (collision/logic: what block
is here) and *appearance* (what colour/normal to draw). Mode is right for simulation
and wrong for appearance. **Decouple them: keep the categorical channel for the block
id; low-pass the appearance channels.** We already do exactly this for light; extend it
to colour and height.

## 4. The four proposed fixes, assessed against our pipeline

Two facts about our implementation reprice the generic advice:

- `LodSegment` (`LodColumns.cs:32`) carries `BlockId` + `BlockLight` + `SkyLight`,
  **no colour** (colour is derived at render time from the block id). Heights are
  integer `ushort`.
- The fold runs **offline**: `DownsampleTo` → `LodNodeAggregator` →
  `LodPyramidBuilder` writes a **pre-built on-disk node pyramid**. Levels ≥1 are baked
  to disk; only the level-0 inner ring is folded/filled at runtime.

So any change to what the *fold* outputs (colour, fractional height) is a **node-format
change + offline pyramid rebuild** (we've done rebuilds before, e.g. R6 — an offline
job, not a world re-pregen, but not free).

| # | fix | what | applicability to us | cost |
|---|---|---|---|---|
| 1 | **Blended albedo** | carry an area-weighted **mean surface colour** per coarse cell (like a mipmap / our light mean) and shade from it, instead of re-deriving colour from the single mode block id | The right fix for **coarse, folded forest** material speckle. Does **nothing** for the annotated near ring (level 0 = not folded). | format change + rebuild |
| 2 | **Fractional isosurface height** | find where solid fraction crosses 0.5 with linear interpolation between bracketing Y (`solidCountAtY / totalCols` — we already have both at fold time) → sub-voxel, near-tie-stable height | De-grains height **and** supplies the smooth, neighbour-shared heights to slope between — but only slopes anything once we render a **height-mesh** (the current cuboid mesher would just sit a flat top at a fractional Y). | format change + rebuild + mesher change |
| 3 | **Normals from the smoothed field** | derive shading normals from the fractional/meshed surface, not the quantised vote heights | Names the **R18 mistake** exactly: our hillshade builds a normal from integer heights → reintroduces per-cell flips. The correct version of what R18 attempted. | mesher change |
| 4 | **TAA** | temporal AA to mop up residual sub-pixel horizon shimmer | **Out of reach for a mod**: we render one Opaque pass, own no motion vectors / history buffer, and can't jitter the engine projection. Rely on VS's FXAA/MSAA. | n/a |

Closing question the review asked — *baked or runtime normal light?* We use **baked**
light (mean sky/block) + baked flat per-face factors + R18's baked column-hillshade;
**no runtime normals** (`withNormals: false`). So fix 3 matters: our hillshade *is*
normal-based shading, just computed from quantised heights, which is the bug.

## 5. Sequenced plan for our constraints

The generic "do fix 1 first, cheaply" is **false for us** (fix 1 needs a rebuild and
doesn't help the level-0 near ring). Reordered:

1. **(done) Free A/B** — `lodSlopeShade: 0` reconnect: small near-ring improvement →
   near-ring grain is mostly inherent level-0, hillshade a minor aggravator.
2. **Integer-height height-mesh prototype (no rebuild).** Replace the top
   flat-quad + vertical-riser staircase with a **triangulated surface** connecting
   neighbour-shared column-top heights, using the **existing integer** heights. Derive
   shading from the meshed slope normal (fix 3 done right; retires the R18 column
   hillshade). This proves the geometry fix for the flat faces with **zero pyramid
   work**. Keep a thin vertical skirt where genuine cliffs / the seam / void-fill need
   it. *This is the highest-leverage next step.*
3. **One pyramid format bump + rebuild** bundling fix 2 (fractional surface height) and
   fix 1 (blended albedo) so we pay the offline rebuild **once**. Fractional height
   feeds the height-mesh (smoother slopes, de-grained surface); blended albedo calms
   the coarse-forest material speckle.
4. **Skip TAA**; lean on VS built-in AA.

Also fold in regardless: make `lodSlopeShade` **coarse-levels-only** if we keep any
column-hillshade as a fallback (it is replaced outright by step 2's meshed normals).

## 6. Status

**Superseded — see `terrain-look-resolution.md` (R18–R23, tag `m3-clipmap-r23`).**
The plan above framed the look as a height-mesh problem; in practice the height-mesh
(R19) was the wrong aesthetic (too smooth — lost the blocky voxel look), and the
cubic-voxel look came from **ambient occlusion** (R20) on the cuboid mesher instead.
The arc then turned out to be dominated by a stack of three **far-field depth** bugs
(extended far plane, an NDC clamp, and depth-bias clipping) — all documented in the
resolution file. The fold-decoupling fixes from this plan (blended albedo = fix 1,
fractional height = fix 2) remain the open, rebuild-gated work on **distant grain**.

- Deferred unchanged: P4b server streaming (multiplayer), P5 far-depth pass
  (`clipmap-renderer-p4c.md` §open-items).
