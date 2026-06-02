# The "missing terrain" / vertical-cliff problem

**Status**: open architectural issue. Documented 2026-06-02 after working
through what initially looked like a depth-bias overdraw bug. The
surface symptom is visible vertical "cliff" faces at the seam between
real chunks and LOD chunks. The actual cause is structural: our LOD
geometry is discrete cuboid columns rather than a continuous mesh.

## What you see

Looking out at the horizon, there's a band where the LOD ring meets the
real-chunk disc. In that band you see what looks like a tall vertical
wall, even when the underlying terrain is approximately flat. The wall
wraps the player like a ring.

## What it actually is

The vertical face is the **side of an LOD column**, exposed because
nothing renders in front of it.

The right mental model (user's analogy):

> Imagine you're 100 meters above a perfectly flat world. Now someone
> cuts a ring out of the ground 1000 meters from you in all directions.
> Now you can see the exposed earth on the sides where the land is now
> missing. At no point was a vertical cliff ever constructed.

The vertical face we see is not a cliff in the world. It's the side of
the LOD's cuboid representation, exposed because the foreground ground
between the player and that LOD column doesn't render as continuous
mesh.

## Why it happens: cuboid vs continuous

| Renderer | Geometry | Camera ray at low angle |
|---|---|---|
| VS real chunks | Continuous triangulated surface | Hits triangulated ground; smooth |
| Our LOD | Discrete 1-block-wide cuboid columns, each with top + four sides + bottom | Hits **column tops** when ray aims at them; hits **column sides** when ray angle is shallow enough to graze past |

Camera ray from `(player_xz, player_y, 0)` aimed slightly below horizon:

- For X within the real-chunk disc: ray hits the real-chunk mesh.
  Real-chunk pixel wins. LOD behind it is depth-occluded. No problem.
- For X past the real-chunk disc: ray would hit LOD geometry. The next
  thing it hits is either a column top (if it threads onto the small
  top face) or a column side (if it grazes between tops).

Because the column sides extend from `TopY` down to `BottomY` (often
Y=0), they're tall. From a near-horizontal viewing angle they read as
a continuous "wall" wrapping the player.

This is purely an artifact of representing LOD as cuboid columns. If
we instead emitted a continuous tessellated surface that connected
adjacent column tops, every below-horizon camera ray would hit
triangulated ground and there would be no exposed sides.

## Why VS's fog behavior is not the primary cause

Earlier sessions tracked the related "fog gap" problem: VS chunks fade
to fog color (sky-tinted opaque pixels) in the band 0.85 * viewDist →
viewDist. That's a secondary issue — it causes the seam to look
sky-colored even when LOD geometry exists. We patched it with the
top-only depth-bias inversion: LOD tops win in that band so the
visible color is distant terrain, not fog.

The depth-bias patch made tops show through fog correctly. The
"missing terrain" wall is **independent** of the fog gap:

- Fog gap is about *color* (sky-colored band where there should be
  distant terrain).
- Missing terrain wall is about *geometry* (you can see the side of a
  column where there should be continuous ground).

A different VS fog behavior (e.g., true alpha-fade) wouldn't fix the
wall — you'd still see column sides anywhere the camera ray didn't
land on a column top.

## Why DH appears smooth (and how they cheat)

DH represents LOD as cuboid voxels too. They have the same potential
for visible column sides. They mitigate, not solve:

| DH lever | Effect |
|---|---|
| Tight 1-block-wide LOD at the seam | Column sides are tiny — read as terrain texture, not walls |
| Aggressive color matching to MC's per-block textures + biome tints | When a side does show, it looks like more of the same terrain instead of a structural face |
| Detail-coarsening only at far distance | Big coarse columns are pushed past the angular-visibility threshold |
| MC's relatively smooth vanilla terrain | Fewer low-elevation pockets near the disc to expose sides through |

MC's vanilla terrain is gentler than IWRW-driven VS. Vintage Story's
Portland-style worlds have rivers, lake shores, cliffs, dropoffs near
the player. Camera rays graze over those low pockets and hit far LOD
column sides — exactly the artifact we see.

So: DH has the same problem. They've engineered around it. Our problem
is amplified by the IWRW terrain variance.

## Paths forward

### Path A — match DH's mitigations (smallest change)

- Stretch the detail-0 band further out (cheb 40 → maybe 80) so denser
  LOD covers more of the visible horizon.
- Brighten side-face shading toward top brightness so visible sides
  read as terrain rather than vertical face. (M2.8 `dbg flat on`
  already demonstrated this works.)
- Improve the per-column color picker to better match VS's per-block
  texture + biome tint.

The wall doesn't go away. It becomes perceptually unreadable. Same
strategy DH uses.

### Path B — replace cuboids with continuous tessellated surface (structural fix)

Instead of one cuboid per column, the mesher emits **triangles
connecting adjacent column tops**. The mesh becomes a stepped
heightmap surface. Camera rays hit triangulated ground, not column
sides.

Cost:
- Significant rewrite of `LodColumnMesher` to emit a tessellated
  heightmap surface from column data.
- Lose the ability to represent overhangs / caves / floating islands
  (which detail-0 voxels can in principle, though we don't surface
  them currently).
- Lose part of the directional-shading depth cue (it can be
  reintroduced via lit normals in the shader instead of baked colors).

This is what the M1 "summaries" data source did conceptually. Its
visual was smoother for exactly this reason — it was a heightmap mesh,
not cuboids.

### Path C — hybrid (best of both, more work)

Render two layers:
- A **continuous heightmap mesh** at column-top heights, providing the
  smooth surface that hides cuboid sides.
- The **cuboid columns** underneath / within, for cliffs, overhangs,
  structural breaks where the heightmap mesh would tear.

DH conceptually does this with a height-based "ground LOD" plus
discrete blocks for trees and special features.

## Why this matters before more polish

Paths A, B, and C all imply different downstream choices. Choosing
between them is the gate for:

- Whether `LodColumnMesher` stays cuboid (Path A) or becomes
  triangulated (Path B, C).
- Whether `LodColumnGrid` is the right wire format or we need a
  surface-mesh-friendly variant.
- How we color-match VS chunks at the seam.
- Whether the existing detail-0..4 quadtree downsampling makes sense
  (a heightmap mesh wants a different downsample shape).

Until we pick a path, further polish work — finer color matching,
better detail-band selection, more debug toggles — is iterating on a
representation we may or may not keep.

## Aligned mental model checkpoint

The user explicitly stated this:

> I am certain it is NOT a cliff. We see the sides of the LOD columns
> because there should be terrain there. At no point was a vertical
> cliff ever constructed. There is NO vertical difference.

That is the right model. Anything that reads as a cliff in the seam
band is rendering artifact, not data. Future iterations should not be
phrased as "fixing the cliff" — they should be phrased as "the LOD
needs to render as continuous ground in directions where there's
ground in the real world."

## See also

- `doc/lod-overlap-plan.md` — original analysis of the fog-color band
  problem. Distinct from this issue; both are visible at the seam.
- `doc/notes.depth-bias-vs-alpha.md` — earlier dead end. Related lesson:
  don't accept architectural premises (cuboid representation here,
  alpha-blend in that case) without doing the geometry check first.
- `doc/notes.inspect-vs-streamed.md` — inspect mode forces LOD over
  everything; it's the best way to see exactly what the cuboid
  representation produces without real-chunk interference.
- `topo-horizon/src/LodColumnMesher.cs` — where cuboid faces are
  emitted today. Path B is fundamentally a rewrite of this.
- `topo-horizon/src/LodColumns.cs` — `LodColumnGrid` storage; works
  for both cuboid and heightmap downsampling.
