# Clipmap LOD — unified seam depth-composite (plan)

*Created 2026-06-15. Companion to `seam-and-water-resolution.md` (the real<->LOD
seam arc R4f-R17), `terrain-look-resolution.md` (R18-R23 look + the far-depth
saga), `lod-appearance-gaps.md` (R24+), and `clipmap-renderer-p4c.md` (renderer
log). Implements the "best long-term solution" sketched at the end of the seam
research: fold the **real->near** transition into the same offscreen-FBO +
depth-composite machinery the **near->far** transition got in R28-R29.*

## 1. Why

Today the two LOD transitions are handled by completely different mechanisms, and
that asymmetry is the source of most of the seam's accumulated complexity.

**near -> far (R27-R29) is a clean separate pass.** The far LOD renders into our
own depth-equipped FBO with a *pushed-out near plane* (so the 0.5-48 km horizon
gets real depth precision instead of fighting over the top sliver of the engine's
0.1 m-near depth range), then a fullscreen-quad composite draws it into the
primary buffer and lets the hardware depth-test occlude it with real terrain.
Note the far and near "passes" render the **same** clipmap tiles -- the split is
purely about depth precision, not two datasets.

**real -> near is NOT a pass.** It's a pile of interacting in-buffer hacks:

1. The whole LOD co-renders into the **shared scene depth buffer** in the Opaque
   stage, behind/under the real chunks, with a circular hole punched for the real
   disc (CPU tile cull + a fragment `vXZDist < nearCutoff` discard).
2. We **rewrite VS's own `chunkopaque`/`chunkliquid` shaders at runtime** so real
   terrain renders opaque to a hard edge instead of fading out (the fade revealed
   the LOD through it: grey forest band, water x-ray).
3. A per-vertex **depth bias** (`clipPos.z += w * biasMul * 0.0001`) makes the LOD
   *lose* to real chunks in the ~256 m overlap band, faded to 0 just past the disc
   (R23) so far risers don't get clipped past NDC 1.0.
4. An optional screen-space **Bayer dither** cross-fade (off by default since R31).
5. Water gets its own cull (`waterCutoff`), flat colour, and fresnel patch.

The deep problem is #1: **sharing one depth buffer with the real chunks is the
constraint that forces everything else.** `terrain-look-resolution.md §4` spells it
out -- we can't push the LOD near plane out (which would fix far precision for the
*whole* LOD) because the overlap band relies on LOD depth *matching* real-chunk
depth so the bias can order them. That single constraint is the only reason the
far pass has to exist as a special case, the only reason the bias/clamp/clip dance
(R21-R23) was needed, and a standing source of z-fight shimmer.

If real->near also went through an FBO + composite, the LOD would never touch the
scene depth buffer directly. Then:

- The LOD near plane can be pushed out **globally** -> uniform far precision, and
  the near/far split collapses back into one "LOD pass".
- Occlusion of the LOD by real terrain happens in the composite via a sampled /
  re-encoded depth compare -> the per-vertex bias gymnastics go away.
- The real->near cross-fade (if we want one) becomes an **analytic alpha ramp** we
  own in the composite shader, instead of patching VS's shaders + a screen dither.

This doc specifies that unification and the depth math it rests on, then a staged
rollout that keeps every existing path intact behind a flag.

## 2. Design

One mode, `LodSeamDepthComposite` (flag, default off, live-toggle
`.topohorizon seamcomposite`). When on, per frame:

1. **Render the entire LOD into our depth-FBO** (`farFbo`, reused from R28) with the
   *pushed-near* projection `projFar = SetNearFar(engine, LodFarNearPlane,
   LodFarPlaneBlocks)`. Keep the inner-disc hole (`nearCutoff` fragment discard +
   the `TileInsideNearDisc` CPU cull) and the water cull -- those are about
   *content/coverage*, not depth. **Zero the per-vertex depth bias** (we recover
   eye-distance from the FBO depth, so a baked-in bias would corrupt the recovery).
   The FBO resolves the LOD's internal occlusion at high precision.
2. **Composite** a fullscreen quad into the primary buffer: sample the FBO colour +
   depth, recover each fragment's eye distance, **re-encode it to engine-scale
   window depth**, write `gl_FragDepth`, and let the hardware `LEQUAL` test against
   the primary buffer occlude it with real terrain. No scene-depth *sampling* (so
   no read/write feedback) -- the occlusion is the ordinary hardware depth test;
   we only have to put the LOD fragment at the *right* engine-scale depth.

That's the whole idea: the FBO gives precision and clean self-occlusion; the
composite's depth re-encode gives correct ordering against real terrain at the
seam -- the two things the shared buffer couldn't do at once.

This subsumes R28-R29: the far band is just the part of the same FBO beyond the
real edge. R29 drew the far LOD at one *constant* window depth because the far LOD
is entirely behind all real terrain (constant depth suffices for far-vs-real, and
far-vs-far was resolved in the FBO). The unified composite keeps that as the
**far clamp** while giving the *near/overlap* band exact per-fragment depth.

What stays (for now): the `chunkopaque`/`chunkliquid` fade-kill patch. VS still
fades its chunk edge to transparent, and a *discarded* faded fragment writes no
depth -> the primary depth there is sky -> the composited LOD would show through
the faded ring (the original x-ray/grey-band bug). So we keep rendering real
terrain opaque-to-edge. Replacing the patch with an analytic ramp in the composite
is the follow-up in section 6.

## 3. The depth-composite math

A standard GL perspective with near `n`, far `f` maps a point at **along-axis eye
distance** `d` (d > 0 in front of the camera) to NDC depth:

```
NDC_z(d) = (f+n)/(f-n) - 2fn / ((f-n) * d)          [-1 at d=n, +1 at d=f]
window_z(d) = 0.5 * NDC_z + 0.5                      [0 at d=n, 1 at d=f]
```

A useful closed form (derivation: substitute and simplify -- `0.5 +
0.5*(f+n)/(f-n) = f/(f-n)`):

```
window_z(d) = (f / (f - n)) * (1 - n / d)            (*)
```

The FBO was rendered with the **pushed-near** projection, planes `(N, F) =
(LodFarNearPlane, LodFarPlaneBlocks)`. The composite samples its window depth
`z_fbo` and must reconstruct `d`, then re-encode under the **engine** planes
`(nE, fE)` recovered from `CurrentProjectionMatrix`.

### 3.1 Recover eye distance from the FBO depth

Invert `NDC_z(d)` for the pushed-near planes:

```
ndc  = 2 * z_fbo - 1
d    = 2*F*N / ( (F + N) - ndc * (F - N) )           (recover)
```

Sanity: `ndc = -1` -> `d = 2FN/((F+N)+(F-N)) = 2FN/2F = N`. `ndc = +1` -> `d =
2FN/((F+N)-(F-N)) = 2FN/2N = F`. Correct.

This recovery is the reason we **must zero the per-vertex bias** in the FBO render.
The bias adds `biasMul*0.0001` to NDC z (i.e. `~0.00005` to window depth). Near the
far field `window_z` is already `~0.99999`, where (*) is extremely steep in `d`, so
a `0.00005` window-depth error maps to a large `d` error -> wrong re-encoded depth.
Clean FBO depth in, clean `d` out.

### 3.2 Re-encode to engine-scale window depth

Plug the recovered `d` into (*) with the engine planes:

```
z_eng = (fE / (fE - nE)) * (1 - nE / d)              (re-encode)
```

`nE`, `fE` from the live engine projection:
`nE = m[14]/(m[10]-1)`, `fE = m[14]/(m[10]+1)`.

### 3.3 The far clamp (why R28's naive per-fragment depth failed for far)

For genuinely-far LOD, `d` exceeds the engine far plane `fE`, so (*) gives
`z_eng > 1` -> clamps to 1.0 in `gl_FragDepth` -> sits at sky depth -> the depth
test against the cleared sky (also ~1.0) is ambiguous and the far LOD drops out.
This is exactly the R28 bug that R29 fixed with a constant depth.

The unified fix: clamp the re-encoded depth to the window depth at the **far
boundary** `refDist = viewDist * LodFarDepthBoundaryFrac` (~1.1*viewDist, just past
the real edge):

```
z_far_clamp = window_z_engine(refDist) = (fE/(fE-nE)) * (1 - nE/refDist)
z_eng = min(z_eng, z_far_clamp)
```

- Near/overlap band (`nearCutoff < d < refDist`): `z_eng < z_far_clamp`, so the
  `min` keeps the **exact** per-fragment depth -> correct interleaving with real
  terrain (the part R29's constant depth could *not* do).
- Far band (`d >= refDist`): clamped to `z_far_clamp`, a single value just past the
  real edge, in front of the sky, behind all real terrain (the R29 behaviour, which
  is correct because the far LOD is entirely behind real terrain anyway).

One formula, both bands. `z_far_clamp < 1` keeps it off the sky.

### 3.4 Tie-break bias at the seam

In the overlap band the LOD approximates the same surface as the real chunks, so
their re-encoded depths can be within depth-buffer quantization -> z-fight shimmer.
We want **real to win** there (it's the full-res truth). Add a small positive
`depthBias` (window-depth units) to `z_eng` before the clamp:

```
z_eng = min(z_eng + depthBias, z_far_clamp)
```

This is the composite-side analog of the old per-vertex `+0.0001` bias, but a
single scalar instead of a face-typed, distance-faded vertex computation. Real
terrain (where it exists, `d <= ~viewDist`) keeps its exact engine-buffer depth and
wins the `LEQUAL`; past the real edge there's no real terrain (primary depth = sky)
so the LOD still wins. `depthBias` only needs to exceed quantization at overlap
range (~`LodSeamCompositeBias`, default ~3e-5) and is negligible elsewhere.

### 3.5 Composite fragment shader (final)

```glsl
vec4 c = texture(lodColor, uv);
if (c.a < 0.5) discard;                  // no LOD coverage (cleared)
float zf = texture(lodDepth, uv).r;
if (zf >= 1.0) discard;                  // FBO background
float ndc = 2.0*zf - 1.0;
float d   = 2.0*farF*farN / ((farF+farN) - ndc*(farF-farN));   // recover
float ze  = (engF/(engF-engN)) * (1.0 - engN/d);               // re-encode
gl_FragDepth = min(ze + depthBias, farClamp);
outColor = vec4(c.rgb, 1.0);
```

(The R29 far-only path keeps `useFboDepth=0` -> `gl_FragDepth = farClamp`
constant. Same program, branched by uniform.)

## 4. Why this is correct against the engine depth buffer

The composite draws *after* the engine has written real opaque terrain (and ideally
water) depth into the primary buffer. We render the quad with depth-test on,
depth-write on, `LEQUAL`:

- Where real terrain is closer, its primary depth < our re-encoded `z_eng` -> the
  LOD fragment fails -> real shows. (Occlusion.)
- Where there's no real terrain (the faded edge is *discarded*, or we're past the
  loaded disc), primary depth = sky (~1.0) > `z_eng` -> the LOD shows. (Horizon.)
- Within the FBO, far-vs-far and near-vs-near were already resolved at high
  precision, so each surviving fragment is the nearest LOD surface at that pixel.

We never *sample* the primary depth, so there's no read/write feedback hazard --
the hardware test does the compare. (Sampling primary depth is only needed for the
analytic cross-fade in section 6, which composites with depth-test off.)

## 5. Implementation map

- **`HorizonConfig.cs`**: `LodSeamDepthComposite` (bool, default false),
  `LodSeamCompositeBias` (float, default 3e-5). Reuses `LodFarNearPlane`,
  `LodFarPlaneBlocks`, `LodFarDepthBoundaryFrac`, `LodFarDepthDebug`.
- **`ClipmapLodRenderer.cs`**:
  - `CompositeFsh`: extend to sample `lodDepth`, branch on `useFboDepth`, do the
    recover/re-encode/clamp/bias above. New uniforms `lodDepth, useFboDepth, farN,
    farF, engN, engF, depthBias` (keep `lodColor, farLodDepth`).
  - `CompositeFarFbo` (R29): set `useFboDepth=0`, bind `lodDepth` (harmless), keep
    the constant `farLodDepth`.
  - New `CompositeSeam(viewDist, projFar)`: set `useFboDepth=1`, bind colour+depth,
    push `farN/farF` (from `projFar`), `engN/engF` (from engine proj),
    `farLodDepth = z_far_clamp`, `depthBias`.
  - `OnRenderFrame`: compute `projFar` when `decouple || seamComposite`; branch --
    when `seamComposite`, render the whole tile set into `farFbo` (proj=`projFar`,
    `farCutoff=0`, `biasThreshold` tiny-positive to zero the bias, keep
    `nearCutoff`/`waterCutoff`), restore primary, `CompositeSeam`, then re-`Use` the
    LOD shader for the demo overlay. Otherwise the existing near-pass + R28 decouple
    path runs unchanged.
  - `seamCompositeOn` runtime flag (init from config) + `ToggleSeamComposite()`.
- **`HorizonMod.cs`**: `.topohorizon seamcomposite` subcommand.

Zeroing the bias: with R26's `topBias == sideBias == 1.0`, `biasMul` is always 1.0
*before* the `biasFar` distance fade, so the only way to null it is `biasFar == 0`.
`biasFar = 1 - smoothstep(vda, 1.15*vda, xz)` with `vda = biasThreshold/0.85`.
Passing a tiny **positive** `biasThreshold` (e.g. 0.001 -> `vda ~= 0.0012`) makes
`smoothstep -> 1` for all real geometry (`xz >= nearCutoff >> vda`), so `biasFar ->
0`. (A negative threshold does *not* work -- it inverts the smoothstep edge order.)

## 6. Follow-up: analytic cross-fade (retire the shader patch)

Once the depth-composite is trusted, the real->near edge can cross-fade in the
composite instead of via the engine-shader patch + Bayer dither:

- Composite with depth-test **off**, sampling the primary depth buffer, and do the
  occlusion compare manually (re-encode vs sampled primary depth).
- Blend the LOD over the scene with an alpha keyed on world-XZ distance vs the real
  edge: 0 inside the opaque real disc, ramping to 1 across the outer ring -- a real
  analytic cross-fade, no grey, no screen dither, fully parameterized.
- Then drop the `chunkopaque`/`chunkliquid` fade-kill patch (verify the ramp covers
  the foliage `HaxyFade` and water-fresnel cases first).

This is the part that needs reading the **primary** depth texture mid-stage; the
R28 path deliberately avoided it. Scope it only after the depth-composite is solid.
R31 found the hard edge already reads fine, so this is polish, not a blocker.

## 7. Risks / open questions

- **Primary depth precision at the seam.** The compare against real terrain happens
  at engine-buffer precision (~0.05 m at 256-512 m for 24-bit). The `depthBias`
  tie-break should absorb it; if shimmer remains, raise `LodSeamCompositeBias`.
- **Stage ordering.** The composite must run after real opaque terrain writes depth.
  Our renderer is already on Opaque with `RenderOrder = 0.34`; confirm real chunks
  precede it (they do today -- the LOD already co-renders behind them).
- **Transparent real water.** Real water is a later transparent pass; the LOD water
  cull (`waterCutoff`) still handles the overlap, unchanged. Compositing the LOD as
  opaque before water draws keeps water blending over it as before.
- **Can't bench here.** No in-game client in this env (separate `jack` client +
  deploy dance, `clipmap-renderer-p4c.md §3`). Ship behind the default-off flag;
  A/B in-game with `.topohorizon seamcomposite` and `.clipstat`.
- **Residual translation undulation (R31).** Rotation-invariant, so not depth;
  likely budget-limited tile re-stitch just past the cutoff. This change removes the
  bias/overlap interactions in that band, which should make it easier to isolate,
  but isn't a direct fix.

## 8. Status

**Shipped (R34, default ON).** Plan + implementation (sections 2-5) landed and, after
in-game eval ("looks so much better" at every distance), `LodSeamDepthComposite` was
flipped to default true. Outcome + tuning notes are in
[`seam-composite-resolution.md`](seam-composite-resolution.md). The analytic
cross-fade (section 6) and retiring the `chunkopaque`/`chunkliquid` shader patch
remain the open follow-up.
