# Why "draw real chunks on top of LOD" doesn't fix the seam — and what does

**Status**: dead end. Implemented 2026-06-02 (commit before revert),
deployed, looked terrible. Reverted same session. The actual fix —
detail-0 at the seam + server emit into the fog band — landed
immediately after. See the postscript at the bottom of this file for
why alpha-blend was structurally wrong, and `doc/notes.seam-fix.md`
for what actually worked.

**Status**: written 2026-06-02, in answer to a CSS-z-index analogy:

> In css, one uses z-index to make one element appear above or below
> another. There's nothing like that going on here? We can't just draw
> the real chunks over all LOD chunks?

Short version: the intuition is right and we *do* have render-order
control, but VS's chunk shader renders fog as **opaque sky-color
pixels**, not as transparency — so painting real chunks last doesn't
let LOD show through them at the seam. The architecturally clean
answer is to render LOD with alpha blending and ramp its opacity
across the fog band.

## How CSS z-index maps to 3D

| Concept | CSS | 3D rendering | Where ours uses it |
|---|---|---|---|
| Paint order | `z-index` | `RenderOrder` | LOD = 0.34, VS chunks = 0.37 — LOD paints first |
| Depth-based occlusion | (no analog; 2D) | Depth buffer + depth test | Standard "closer wins" |
| Opacity | `opacity` | Alpha channel + `GL_BLEND` | **Not currently used for LOD** |

So we already have a "z-index" analog: `RenderOrder`. LOD paints first,
real chunks paint second. Anywhere real chunks exist and are closer to
the camera, the depth test naturally hides the LOD behind them. The
inner part of the disc works exactly this way and looks fine.

## Why painting real chunks on top of LOD doesn't close the seam

At the disc edge, **VS real chunks don't render transparently — they
render as fog-colored opaque pixels.** The chunk shader does:

```glsl
outColor = mix(realColor, fogColor, fogAmount);
```

`fogColor` is a uniform (sky color, not the framebuffer underneath).
So a real chunk at the fog band:

- Computes its real terrain color.
- Mixes that with sky color according to distance.
- Outputs the result as a fully-opaque fragment.

The framebuffer underneath (LOD pixels we already painted) gets
**overwritten** with sky-tinted opaque pixels. Painting real chunks
last would just cover LOD with sky color — which is the original "fog
gap" problem we documented in `doc/lod-overlap-plan.md`.

The CSS z-index intuition assumes elements are either opaque (cover
fully) or transparent (let underneath show). VS chunks at the seam are
neither — they're **opaque-with-fog-color**. That's the trap.

## What the depth-bias hack does (current state)

`VoxelLodRenderer.cs:310-311` and `:925-928` invert the depth test for
LOD vertices past `viewDist * 0.85`:

```glsl
float t = smoothstep(threshold - fadeWidth, threshold + fadeWidth, xzDist);
float biasMul = mix(1.0, -1.0, t);  // 1.0 = lose, -1.0 = win
clipPos.z += clipPos.w * biasMul * 0.0001;
```

Past 0.85*vd, LOD wins the depth test and draws **on top** of
fog-colored real chunks. Workaround that fills the gap, but produces a
visible coarseness mismatch: LOD voxels are 2-16 blocks wide while real
chunks are per-block, so the silhouette where LOD "wins" looks ragged
against the underlying detailed geometry.

See `doc/lod-overlap-plan.md` for the pre-existing analysis of this
problem from the server-emit side.

## The clean fix: render LOD with alpha blending

**Drop the depth-bias inversion. Render LOD *after* real chunks with
alpha blending; ramp LOD opacity across the fog band.**

| Distance from camera | LOD alpha | Visual result |
|---|---|---|
| 0 → 0.85*vd | 0.0 | Invisible; real chunks fully shown. Depth test irrelevant. |
| 0.85*vd → vd | smoothstep 0.0 → 1.0 | LOD fades *in* exactly as real chunks fade *out* into fog color. The two cross-blend smoothly. |
| past vd | 1.0 | LOD fully opaque; no real chunks here anyway. |

This is structurally identical to CSS opacity: LOD's transparency
**reveals** real chunks underneath instead of overdrawing them. No
depth-test mess, no coarseness mismatch (because LOD is *blended* with
what's underneath rather than overwriting it).

### Implementation outline

1. `RenderOrder` 0.34 → ~0.395 (after VS chunks at 0.37, before any
   purely-translucent VS pass).
2. Enable `GL_BLEND` for the LOD draw pass; restore prior blend state
   after.
3. Use `glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA)`.
4. Drop the depth-bias inversion in the vertex shader; restore the
   simple `clipPos.z` write.
5. In the fragment shader, compute `alpha = smoothstep(threshold, vd,
   xzDist)` and emit `vec4(rgb, alpha)`.
6. Verify depth-write behavior — typically alpha-blended geometry uses
   `glDepthMask(GL_FALSE)` to avoid hiding things drawn *later*; here
   we want LOD to write depth normally past vd where it's fully opaque,
   but skip depth-write inside the fog band where it's transparent.
   Easiest: split into two draw calls (opaque past vd writes depth,
   blended 0.85*vd→vd doesn't), or just `glDepthMask(GL_FALSE)`
   everywhere and accept that LOD won't occlude geometry behind it
   (no big loss — LOD chunks don't have layered geometry).

~30-50 lines, all in `VoxelLodRenderer.cs`. No protocol change. No
data change. Same disk pyramid. Same `LodColumnBatch` wire format.

## Why we didn't do this from the start

Engineering inertia + a wrong assumption. Early M2 work treated LOD as
opaque-only (simpler, no blend state to manage). The fog gap surfaced;
we patched with depth-bias inversion because it was a smaller change
than introducing alpha blending. With pregen landing now and visual
quality being the next thing we care about, the alpha-ramp is
probably the right move.

It's also what Distant Horizons does at its seam.

## Postscript: why this approach was wrong (2026-06-02 revert)

We implemented this, deployed, and the visual got dramatically worse.
Two structural problems made it inherently the wrong fix:

### 1. The blend band contained no LOD geometry

`IsInsideVoxelDisc` emits LOD only past `viewDist` (~1024 blocks). But
the blend ramp was at `[0.85*vd, 1.0*vd]` = `[870, 1024]`. So:

- Every LOD voxel had `vXZDist >= 1024` ≥ `blendEnd`.
- `smoothstep(870, 1024, vXZDist)` was always 1.0.
- **Alpha was always 1.0.** The ramp never engaged.

This is why sweeping `start` and `end` did almost nothing — the knobs
were operating on a distance band where no LOD geometry existed. We
could have fixed this by also pulling the server emit-cutoff inward
(the `lod-overlap-plan.md` change), but the deeper problem below
would still apply.

### 2. Even with LOD in the band, blending dilutes the signal

At distance `d` between `blendStart` and `blendEnd`, real chunks have
written `mix(real_color, fog_color, f(d))` opaquely. Alpha-blend LOD
on top writes `alpha * fog_mixed_LOD + (1-alpha) * fog_mixed_real`.

That simplifies to `(1-f) * [alpha*LOD + (1-alpha)*real] + f*fog`. **The
fog term dominates** as you approach `vd` because `f` rises to 1. The
LOD signal gets diluted both by the alpha mix with real chunks AND by
the fog mix that's baked into both terms.

Depth-bias overwriting, by contrast, produces `mix(LOD, fog, f(d))` —
same fog mix, no real-chunk dilution. **LOD signal is ~2× stronger
under depth-bias than under alpha-blend** at any d in the fade band.

### The CSS-z-index analogy was misleading

I led the user down this path by saying "use opacity like CSS." But
CSS opacity works because the underlying element is either real
content or transparent. VS's real chunks **aren't transparent at the
seam — they're opaque-with-fog-color.** Blending over fog gives you
fog.

For alpha-blend to actually work, we'd need VS's real chunks to fade
to *true transparency* in the band so LOD shows through clean. That
requires modifying the upstream `chunkopaque.vsh` shader, which is
out of scope.

### What actually worked

The depth-bias coarseness mismatch (the user's original complaint —
"farthest real voxels look ragged") was fixed by giving the LOD voxels
at the seam **per-block resolution** instead of detail-1 (2-block).
Combined with the `lod-overlap-plan.md` server-emit overlap so LOD has
data in the band where bias-inverted overdraw actually occurs:

- `LodDetailLevels.DetailForDistance` returns 0 for chunks at
  cheb ≤ 40. Per-block voxels match real-chunk silhouette exactly.
- `IsInsideVoxelDisc` subtracts `LodFogOverlapBlocks` (default 128)
  from the emit-cutoff, so LOD exists in the fog band where the
  depth-bias inversion was already designed to draw it.

This is the depth-bias approach, just with the actual ragged-silhouette
root cause fixed. The reason we went chasing the alpha-blend rabbit
hole was that the user's intuition "use opacity like CSS" *sounded*
like a clean architectural answer, and we both wanted to believe it.
The honest lesson: do the where-does-the-geometry-actually-exist check
before agreeing to a rendering change.

## See also

- `doc/lod-overlap-plan.md` — the deferred fix that *was* the right
  answer, now implemented in `HorizonConfig.LodFogOverlapBlocks`.
- `topo-horizon/src/LodDetailLevels.cs` — detail-0 at seam.
- `topo-horizon/src/HorizonServerMod.cs::IsInsideVoxelDisc` — overlap.
- `doc/notes.lod-storage.md` — the underlying data is unchanged.
- `doc/notes.inspect-vs-streamed.md` — the data quality remains what
  inspect mode showed; this is purely a rendering-policy change.
- `topo-horizon/src/VoxelLodRenderer.cs` — current depth-bias path
  retained; no alpha-blend code remains.
- `VintagestoryApi: assets/game/shaders/chunkopaque.vsh` — the
  upstream shader that produces the opaque-sky-color seam.
