# Distant peaks look "squashed / too far" — the vertical-height illusion

**Status**: investigated and resolved-as-not-a-bug. Documented 2026-06-15 after a
report that distant hills rendered by the TopoHorizon clipmap LOD (specifically
Council Crest seen from the Vancouver, WA side of the portland2 world) looked
*squashed vertically* and *further away than they appear to the naked eye*.

**TL;DR**: It is **not** an LOD bug. The far LOD renders Council Crest at the
correct height (within ~1 m at the distance it draws) and at the correct vertical
scale. The "squashed / too far" impression is the *faithful* geometry of a broad
hill seen from ~14 km — a silhouette that is genuinely ~11x wider than it is tall —
amplified by the game's wide field of view (vs. the eye's foveal "zoom") and by
distance fog washing out contrast. The remediation is a viewing change, not a
geometry fix: the spyglass **camera zoom** (`CameraZoomMod`, keys `L` / `[` / `]`)
was built as the direct outcome of this investigation, and lowering `LodFogScale`
restores distant contrast.


## The symptom

> "Some of the peaks of the hills seem too far away. I'm familiar with what Council
> Crest looks like from Vancouver, WA — the feature is there and it's rendered in
> the LODs via TopoHorizon, but the rendering seems squashed vertically. It's more
> easily visible when I look at the real Council Crest with my actual eyes."

"Squashed vertically" (height-to-width ratio too small) is a specific clue: it is
*not* uniform shrink (which FOV alone would cause) and *not* fading (which fog
alone would cause). It points at either a height/aspect defect in the pipeline or
at the true proportions of the subject. We chased three concrete suspects.


## Suspect 1 — vertical scale in the mesher (CLEAN)

`LodColumnMesher.BuildMesh` places every vertex at the segment's true world Y:

```
int b = s.BottomY;  int t = s.TopY;
float bf = b, tf = t;          // LodColumnMesher.cs (surface-segment loop)
```

1 block = 1 m, and the heights are stored as integer world Y (`ushort`) all the way
through the pyramid — there is **no vertical exaggeration and no vertical
quantization**. (The R24 `fractionalHeight` path can only nudge the surface top
*down* by < 1 block.) So nothing in meshing compresses Y. Ruled out.


## Suspect 2 — peak erosion in the downsampler (PLAUSIBLE, then REFUTED by data)

This was the leading hypothesis. The pyramid coarsens a heightfield by a per-Y
solid-vs-air **majority** vote:

```
// LodColumnDownsampler.DownsampleTo, phase 1
int airCount = totalCols - solidCount;
outBidByY[y] = airCount > bestCount ? 0 : majority;   // solid wins ~>=50% of footprint
```

and the clipmap applies it **hierarchically** — each pyramid level folds the level
below in 2x2 steps (`LodPyramidBuilder.FoldFromChildren` -> `LodNodeAggregator.
FoldChildren` -> `DownsampleTo(+1)`). For a pure heightfield that reduces to a clean
rank filter: **each fold replaces a 2x2 block with its 2nd-largest height** (solid
wins a Y iff >= 2 of 4 children are solid there). Repeated, that is a peak-eroding
operation — it discards the single highest sample at every level — so in principle
it pulls isolated summits down toward the median height of the cell.

A level-`L` node has block-step `2^L` m (`BlockStep = 1 << DetailLevel`). At the
Vancouver -> Council Crest distance the LOD draws at **level 5 (32 m step)** — see
the geometry section for the distance/level derivation.

### The measurement

Rather than argue from theory, we simulated the exact fold on the real heightmap.
Council Crest is at world (X≈17126, Z≈38398) in `portland2.bin`
(47233x48660, sea level Y110, `vs_y = 110 + meters`). Reading a 2560 m window and
applying the "2x2 -> 2nd-largest" fold repeatedly:

```
summit: 328 m above sea (vs_y 438)
  drops  50 m below summit within ~191-309 m horizontally (mean 239 m)
  drops 100 m below summit within ~362-801 m horizontally (mean 513 m)
  drops 150 m below summit within ~446-966 m horizontally (mean 723 m)

level  step(m)   majority-fold peak   drop vs true   max-fold peak
  0       1            328                 0 m            328   (true summit)
  4      16            328                 0 m            328
  5      32            327                 1 m            328   <- renders here (~14.4 km)
  6      64            326                 2 m            328
  7     128            322                 6 m            328
  8     256            313                15 m            328
```

**Verdict: refuted.** Council Crest is a *broad* hill (it takes ~240 m of
horizontal run to drop the first 50 m). The 2nd-largest fold barely touches a broad
summit: at the level it actually renders (5) it loses **1 m out of 328 m**. Even the
coarsest level in the pyramid (8, 256 m) loses only 15 m (~5%). The peak reaches the
LOD essentially intact — the downsampler is not what squashes it.


## Suspect 3 — projection in the far-depth passes (CLEAN)

The only place the LOD uses a projection different from the main scene is the
far-depth-decouple / seam-composite machinery (R27-R34). If those rebuilt the
projection with a wrong vertical FOV or aspect, *only the far LOD* would squash —
which would fit the symptom. They do not:

- `ClipmapLodRenderer.ExtendFarPlane` and `SetNearFar` clone the engine projection
  and rewrite **only `m[10]` and `m[14]`** (the depth terms). `m[0]` (x scale =
  aspect) and `m[5]` (y scale = vertical FOV) pass through untouched.
- The R34 seam composite shader only rewrites `gl_FragDepth`; it never changes a
  fragment's screen position.

So every LOD render path uses the same vertical scale as the main scene. If the near
terrain looks right, the far LOD's vertical scale is right too. Ruled out.


## What is actually going on — angular geometry + perception

With the geometry confirmed faithful, the "squashed / too far" impression is the
true appearance of a broad hill at distance, plus two perceptual factors:

**1. The hill really is ~11x wider than it is tall, from there.**
Vancouver waterfront (world ≈ 19740, 24330) to Council Crest (≈ 16935, 38449) is
about **14.4 km** (≈ 450 chunks, which lands in the level-5 clipmap ring). At that
range:

- vertical angle ≈ `atan(328 / 14400)` ≈ **1.3°**
- horizontal angle ≈ `atan(~3500 / 14400)` ≈ **~14°** (the hill's base is several km
  wide — it's still 100 m below the summit ~500 m out, and the full drop to the
  river plain is 1.5-3 km of run)

That is an **~11:1 wide-to-tall silhouette** — a low, broad bump. The mod is drawing
the correct proportions; a 328 m hill at 14 km simply subtends only ~1.3° of height.

**2. Wide game FOV vs. the eye's foveal "zoom."**
At a typical ~70° vertical FOV on a 1080p screen, 1.3° is only ~20 px tall. In
person, when you *look at* Council Crest your gaze foveates and your attention
perceptually enlarges it. This is the same reason mountains always look smaller in
wide-angle photos than in person — the fix is a narrower angle of view (telephoto /
zoom), not more geometry.

**3. Distance fog reduces the contrast cue.**
`LodFogScale` (default 0.6) washes distant terrain toward the sky colour. On a clear
day your eyes see the hill crisply; the residual fog flattens the edge/height cues,
which is the "more easily visible with my actual eyes" part of the report.


## The one real caveat — sharp, narrow, *very* far peaks

The fold *does* erode summits that are sharp and narrow, and the erosion grows with
LOD level (distance): the table above shows even broad Council Crest losing 6 m at
level 7 (128 m) and 15 m at level 8 (256 m). A steep butte (e.g. a 50 m drop within
~30 m) at those far rings would lose noticeably more, because the 2nd-largest rule
discards the single highest sample every fold. This is an **intentional trade-off**,
not a bug — the per-Y majority guarantees "LOD is never taller than the real
terrain," which is what keeps spikes and x-ray seams out of the horizon. If a
*pointy* peak far out looks short, this mechanism is the real (and expected) cause;
re-run the measurement below on that peak to quantify it.


## Remediation (all viewing-side; no geometry change)

- **Zoom in.** This investigation is why `CameraZoomMod` exists: `L` toggles a
  spyglass zoom, `[` widens, `]` narrows, down to a 1° FOV. Narrowing the angle of
  view makes the ~1.3° feature fill the screen the way the eye perceives it. (See
  `topo-horizon/src/CameraZoomMod.cs` and `doc/.../` config notes.)
- **Lower `LodFogScale`** (e.g. 0.3 or 0) to restore distant contrast.
- **Lower the in-game FOV setting** (Settings > Graphics) for a permanent narrower
  view, if you don't want a toggle.
- Decisive self-check: if the hill "grows" and looks right when you zoom / drop FOV,
  that confirms the geometry was correct all along and the gap was perceptual.


## Reproducing the measurement

The heightmap is `<world>/Heightmaps/portland2.bin` — a 16-byte `VTOP` header then
`width*height` little-endian int16 metres-from-sea, row-major (`vs_y = 110 + value`).
Geo-reference is in the sidecar `portland2.meta.json` (UTM 10N bbox). The fold below
is the pure-heightfield equivalent of `LodColumnDownsampler` (single block id):
`parent_height = 2nd-largest of each 2x2`, applied once per pyramid level.

```python
import numpy as np
BIN="/mnt/jbssd001/dev/portland2/Heightmaps/portland2.bin"
W,H,HEADER=47233,48660,16
mm=np.memmap(BIN,dtype='<i2',mode='r',offset=HEADER,shape=(H,W))

# Council Crest neighbourhood (snap origin to the node grid).
estX,estZ,half=16935,38449,1280
ox,oz=(estX-half)//256*256,(estZ-half)//256*256
win=np.array(mm[oz:oz+2560, ox:ox+2560],dtype=np.int32)
sm=int(win.max())                      # true summit (metres from sea)

def fold_2nd(a):                       # 2x2 -> 2nd-largest (the majority-vote fold)
    h,w=a.shape; h-=h%2; w-=w%2; a=a[:h,:w]
    b=a.reshape(h//2,2,w//2,2).transpose(0,2,1,3).reshape(h//2,w//2,4)
    b.sort(axis=2); return b[:,:,2]
def fold_max(a):                       # peak-preserving baseline
    h,w=a.shape; h-=h%2; w-=w%2; a=a[:h,:w]
    return a.reshape(h//2,2,w//2,2).max(axis=(1,3))

g2=win.copy(); gm=win.copy()
for lvl in range(1,9):
    g2=fold_2nd(g2); gm=fold_max(gm)
    print(lvl, 2**lvl, int(g2.max()), sm-int(g2.max()), int(gm.max()))
```

To find any other peak: estimate its pixel from lat/lon via the meta bbox, read a
window, take `win.max()` as the summit (the dominant local max), and read the
`drop vs true` column at the LOD level for its distance (level `L` has step `2^L` m;
pick `L` from the clipmap ring that covers `distance_chunks` — see
`LodClipmapPlan.SeamAnchoredRings`).


## Code references (as of commit 943178c)

- Vertical scale 1:1 — `topo-horizon/src/LodColumnMesher.cs` (`BuildMesh`, the
  `bf=b; tf=t` surface loop)
- Majority-vote surface rule — `topo-horizon/src/LodColumnDownsampler.cs`
  (`DownsampleTo`, lines ~169-173)
- Hierarchical 2x2 fold — `topo-horizon/src/LodPyramidBuilder.cs`
  (`FoldFromChildren`) -> `LodNodeAggregator.FoldChildren` -> `DownsampleTo(+1)`
- Level block-step `2^L` — `topo-horizon/src/LodColumns.cs` (`BlockStep = 1 <<
  DetailLevel`)
- Projection preserves FOV/aspect — `topo-horizon/src/ClipmapLodRenderer.cs`
  (`ExtendFarPlane` ~777, `SetNearFar` ~965; only `m[10]`/`m[14]` change)
- Distance fog — `LodFogScale` in `topo-horizon/src/HorizonConfig.cs`
- Remediation — `topo-horizon/src/CameraZoomMod.cs`

Related: `doc/rendering/lod-appearance-gaps.md`,
`doc/rendering/simulation-vs-appearance.txt`, `doc/rendering/terrain-look-resolution.md`.
