# Clipmap LOD — unified seam depth-composite resolution (R34)

*Created 2026-06-15. Outcome companion to
[`seam-composite-plan.md`](seam-composite-plan.md) (the design + depth math).
Sits in the arc after `seam-and-water-resolution.md` (R4f-R17, the original
real<->LOD seam), `terrain-look-resolution.md` (R18-R23 look + far-depth), and
`lod-appearance-gaps.md` (R24+). Milestone tag: `m3-clipmap-r34`.*

## 1. Outcome

The **real->near** LOD transition is now a proper composite pass, the same shape as
the **near->far** transition got in R28-R29 -- they are finally one mechanism. The
whole LOD renders into an offscreen depth-FBO with a pushed-out near plane, then a
fullscreen composite re-encodes each fragment's depth to engine scale and lets the
hardware depth-test occlude it with real terrain. In-game eval (jack, portland2,
clipmap mode): **"looks so much better"** than the R4f..R33 shared-buffer seam at
every distance, so R34 ships **default on** (`LodSeamDepthComposite = true`).

All client-side, no pyramid rebuild. Toggle live with `.topohorizon seamcomposite`
to A/B against the old seam.

## 2. What changed vs the shared-buffer seam

| | R4f..R33 (shared buffer) | R34 (depth-composite) |
|---|---|---|
| LOD depth source | the scene depth buffer, engine 0.1 m near plane | our own FBO, pushed-out near plane (`LodFarNearPlane`) |
| real-vs-LOD ordering | per-vertex NDC depth bias in the overlap band, faded past the disc (R23) | hardware `LEQUAL` against the primary buffer, after a per-fragment engine-scale depth re-encode |
| near vs far | a two-pass split (engine proj near, pushed-near far FBO) that had to exist *because* of the shared buffer | one FBO render + one composite; the split collapses |
| far precision | squeezed into the top sliver of NDC -> km-scale z-fight (the R21-R23 / R27-R29 saga) | uniform, the FBO near plane is pushed out for the *whole* LOD |

The decisive realization (plan §1): sharing one depth buffer with the real chunks
was the single constraint forcing the bias gymnastics, the far-pass special case,
and the precision ceiling. Moving the LOD entirely off the scene depth buffer and
arbitrating in the composite removes all three at once.

## 3. Why it reads better in-game

- **No overlap-band z-fight shimmer.** The old per-vertex bias put LOD and real at
  near-equal depth in the ~256 m overlap; the analytic re-encode + the single
  `LodSeamCompositeBias` tie-break makes real win cleanly with no shimmer.
- **Clean far field at all angles.** The pushed-out near plane now applies to the
  whole LOD, so the view-dependent far-depth artifacts (the R21-R23 slice/clip
  stack, the R27-R29 km z-fight) don't recur -- distant hills hold their shape
  head-on and at the screen edge alike.
- **The seam is just occlusion.** Where real terrain is opaque it wins the depth
  test; past the loaded disc the LOD shows. No bias zero-crossing to shimmer at, no
  coarse LOD drawing *over* real trees (the old R26 "clearing" failure mode).

## 4. What stayed the same (and why)

- **The `chunkopaque`/`chunkliquid` edge-fade patch is still on.** VS fades its chunk
  edge to transparent and *discards* the faded fragments, which write no depth -> a
  composited LOD would show through the faded ring (the original x-ray/grey-band
  bug). So we still render real terrain opaque-to-edge. Retiring the patch needs the
  analytic cross-fade (plan §6), which samples the primary depth buffer -- deferred.
- **Water cull, flat LOD water colour, void-fill, snow, AO/albedo** are all about LOD
  *content/coverage*, independent of how depth is resolved -- unchanged.
- **The seam dither** stays off by default (R31); the hard edge reads fine and the
  composite doesn't change that.

## 5. Config & tuning

| key | default | role |
|---|---|---|
| `lodSeamDepthComposite` | **true** (R34) | master switch; false = R4f..R33 shared-buffer seam |
| `lodSeamCompositeBias` | 0.00003 | window-depth tie-break so real wins in the overlap band; raise if seam shimmer appears |
| `lodFarNearPlane` | 128 | pushed-out near plane the FBO renders with (reused from R27) |
| `lodFarPlaneBlocks` | 60000 | FBO far plane (reused from R21) |
| `lodFarDepthBoundaryFrac` | 1.1 | far-clamp distance (reused); genuinely-far LOD clamps to this window depth |
| `lodFarDepthDebug` | false | composite with the depth test OFF -- confirms the FBO render is non-empty if the LOD goes blank |

`lodFarDepthDecouple` (R27 far-only) is now superseded when the composite is on
(the composite path takes precedence) and is kept only as a fallback.

Tuning order if anything looks off: confirm `[TopoHorizon] client build R34 ...
DEFAULT ON` in the client log; if the LOD is blank, `lodFarDepthDebug:true` to check
the FBO; if the seam shimmers, raise `lodSeamCompositeBias`; `.clipstat` for
draw/cull/tile counts.

## 6. Implementation pointers

- `ClipmapLodRenderer.OnRenderFrame`: the `seamComposite` branch renders the whole
  tile set into `farFbo` with `projFar` (pushed-near), bias zeroed
  (`biasThreshold = 0.001` so `biasFar` fades the per-vertex bias to 0 -- needed for
  clean depth recovery), `nearCutoff`/`waterCutoff` kept.
- `CompositeSeam`: binds FBO colour+depth, pushes the pushed-near + engine planes and
  the far clamp, runs the composite shader.
- `CompositeFsh`: `useFboDepth=1` path does recover -> re-encode -> `min(+bias, clamp)`
  (plan §3). The R29 far-only path keeps `useFboDepth=0` (constant depth).

## 7. What's left

- **Analytic cross-fade + retire the shader patch** (plan §6): composite with the
  depth test off, sample the *primary* depth, do the occlusion compare manually, and
  cross-fade the real->near edge with a distance-keyed alpha -- replacing both the
  engine-shader fade-kill and the (off-by-default) Bayer dither. Polish, not a
  blocker (R31 found the hard edge already reads fine).
- **Residual translation undulation** (R31): rotation-invariant, so not depth;
  likely budget-limited tile re-stitch just past the cutoff. R34 removes the
  bias/overlap interactions in that band, which should make it easier to isolate.
- P4b server streaming (multiplayer) and the primary-depth read needed for §6 remain
  the larger open items.
