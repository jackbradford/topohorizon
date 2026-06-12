# Clipmap LOD — terrain-look & far-depth resolution (R18–R23)

*Created 2026-06-11. Companion to `terrain-look-plan.md` (the plan this arc started
from), `seam-and-water-resolution.md` (the prior arc), and `clipmap-renderer-p4c.md`
(renderer log). Milestone tag: `m3-clipmap-r23`.*

## 1. Outcome

The far LOD now reads as **cubic voxels** (blocky, Distant-Horizons-like) and renders
**correctly at all distances and camera angles** out to the ~48 km horizon. This arc
delivered two things: the cubic-voxel *look* (R18–R20), and the fix for a stack of
three *depth* bugs that were corrupting distant geometry (R21–R23). All changes are
client-side, no pyramid rebuild.

## 2. The look — cubic voxels come from AO, not geometry

We started from `terrain-look-plan.md`, which proposed a height-mesh. We built it
(R19, `lodHeightMesh`) and it **was the wrong aesthetic**: it fixed false cliffs by
smoothing the terrain into a continuous surface, throwing away the blocky voxel look
we actually wanted (worst near the player). Kept as a toggle for comparison, not the
default.

The real reasons the cuboid mesher read as "flat slabs" instead of "cubes":

1. **Resolution mismatch.** The cuboid mesher draws columns at the LOD's *horizontal*
   step (coarse) but with *1-block vertical* precision, and each riser as **one tall
   quad**. A slope becomes a few very wide, very tall, perfectly flat quads = slabs.
   Real voxel LOD keeps cells **cube-proportioned** so a slope is a staircase of cubes.
2. **No ambient occlusion.** This is the decisive one. What makes voxel terrain *read*
   as cubes is the **shaded crease** where a cell meets a taller neighbour — not the
   geometry. Without AO even a perfect cube staircase looks like flat planes.

**R20 (`lodAmbientOcclusion`, default 0.45)** added AO to the cuboid path: per-corner
AO on surface top faces (standard 3-neighbour voxel rule, via the cross-node
`SurfaceHeightAt`) plus a vertical darkening on riser bottoms. This is what unlocked
the cubic-voxel look. `lodSlopeShade` (R18 hillshade) was a weaker earlier lever and is
effectively superseded by AO (keep it 0 with AO on).

## 3. The far-depth saga — three stacked limits

After AO, distant features rendered **view-dependently**: a fixed feature looked wrong
when stared at head-on but correct when pushed to the screen edge. That signature is
always a **depth/clip** problem, because the frustum's clip planes and the NDC depth
work on **along-axis depth** (`distance * cos(angle-from-view-centre)`), not Euclidean
distance — so rotating the camera changes a fixed feature's depth. There were *three*
limits stacked; each fix exposed the next.

### R21 — extend the far clip plane

The renderer used the engine's projection (`capi.Render.CurrentProjectionMatrix`),
whose far clip plane is sized for VS's normal view distance, far short of the 48 km LOD.
Distant LOD past it was clipped; worse, the depth-bias clamp (see R22) **flattened** the
beyond-far part onto the far plane = a view-perpendicular grey **slice** that swung with
the camera. Fix: render the LOD with an **extended far plane** (`ExtendFarPlane` rewrites
the standard-perspective depth terms `m[10]`/`m[14]`), used for **both** the projection
uniform and the frustum extraction (else we'd cull the very tiles we want). Knob
`lodFarPlaneBlocks` (default 60000). This fixed *nearer* features.

### R22 — remove the NDC far-clamp

Farther features still sliced. Cause: a second limit in the LOD vertex shader,
`clipPos.z = min(clipPos.z, clipPos.w * 0.99999)`. That flattens any geometry past NDC
`0.99999` onto the far-plane sliver — and **because the engine near plane is tiny
(~0.1 m), NDC reaches `0.99999` only ~15 km out**, far short of the extended far plane.
So R21 fixed everything inside ~15 km, but beyond that the clamp re-sliced. The clamp
existed to stop the bias pushing geometry past a (then-infinite) far plane; with R21's
finite far plane it clips correctly, so the clamp was **removed**.

### R23 — fade the depth-bias past the disc

Removing the clamp traded the slice for **sky showing through distant hills** (worse
head-on). Cause: the LOD depth-bias adds `+0.0001` to NDC z on **side/riser faces** (to
make them lose to real chunks in the overlap). Far out the natural NDC is already
`~0.99999917`, so `+0.0001` pushes the riser faces **past NDC 1.0 → the GPU clips
them** → gaps between column tops show sky. The removed clamp had been masking this.

The bias is only meaningful in the **LOD<->real-chunk overlap band** (out to
~viewDist); beyond the loaded disc there are no real chunks to order against. Fix:
**fade `biasMul` to 0 between `viewDist` and `1.15*viewDist`** (`viewDist =
biasThreshold / 0.85`), leaving far geometry at its natural sub-1.0 depth. The in-disc
fog-ring negative-top-bias is untouched.

## 4. Depth-math reference (why it was view-dependent, and what we can't do)

For a standard GL perspective with near `n`, far `f`, a point at along-axis depth `d`:

```
NDC_z(d) = [ (f+n)*d - 2*f*n ] / [ (f-n)*d ]
```

NDC_z = -1 at `d=n`, +1 at `d=f`. Key consequences:

- **View dependence.** A fixed world point at Euclidean distance `R` has along-axis
  depth `d = R*cos(angle)`. Head-on `d ≈ R` (max), screen-edge `d = R*cos(FOV/2)` (less).
  So its NDC — and whether it's past a clip/clamp threshold — changes with rotation.
- **The near plane dominates far precision.** With `n ≈ 0.1 m`, `NDC ≈ 1 - 2n/d`, so the
  whole 0.256–48 km LOD range is squeezed into the top sliver of NDC. Depth resolution
  in world units at distance `d` is `~ (d^2 / (2n)) * eps` — hundreds of metres at 48 km.
- **Why we can't just push the LOD near plane out** (which would massively improve far
  precision and is otherwise safe — all LOD is beyond `nearCutoff ≈ 256 m`): the LOD
  **shares one depth buffer** with the real chunks, and in the overlap band (256–512 m)
  the seam relies on LOD depth *matching* real-chunk depth so the bias can order them.
  A different near plane changes LOD depth there by ~0.6 in NDC → LOD wins everywhere →
  the seam breaks. So far precision stays constrained, and if genuine far-field
  z-fighting ever appears the real fix is a **logarithmic depth** scheme, not a near
  plane change.

## 5. Config knobs added this arc (client `topohorizon.json`)

| key | default | what |
|---|---|---|
| `lodSlopeShade` | 0.6 | R18 hillshade strength on tops (superseded by AO; keep 0 with AO) |
| `lodHeightMesh` | false | R19 smooth height-mesh instead of cuboid (the rejected aesthetic; comparison only) |
| `lodAmbientOcclusion` | 0.45 | R20 AO strength — the cubic-voxel crease. 0 = old flat cuboid |
| `lodFarPlaneBlocks` | 60000 | R21 extended far clip plane for the LOD pass. 0 = engine projection. Must exceed the LOD horizon extent |

## 6. Status & what's left

**Done:** cubic-voxel look (AO) and the full far-depth stack (far plane, NDC clamp,
bias clipping). Distant LOD renders correctly at all angles; "best the LODs have ever
looked."

**Not in this arc (open):**
- **Distant grain.** Two sources: AO/shading noise on fine levels (lever:
  `lodAmbientOcclusion` lower, or make AO coarse-only) and **material colour speckle**
  from the categorical fold (the mode flips). The real fix is **blended albedo** — a
  rebuild-gated change (see `terrain-look-plan.md` fix 1) bundled with fractional height
  (fix 2). No dial fully fixes the material speckle.
- **Far-field z-fighting** (terrain-on-terrain), if it appears: logarithmic depth (see §4).
- P4b server streaming (multiplayer), P5 far-depth pass — deferred (`clipmap-renderer-p4c.md`).
