# Plan: close the disc-edge fog gap by overlapping LOD into the fade zone

**Status**: deferred until current pregen completes (~10-11 hr from the
M2.7 throughput state, see `doc/pregen-throughput.md`). Implement after
that so we can validate visually on a freshly-pregenned world without
mixed-state confusion.

## The unresolved problem

Through the M2.6 / M2.6e / M2.6e-bias / M2.7-inspect sessions we never
fully closed the visible ring at the disc edge — the band between
where VS standard chunks fade out (foggy / sky-colored) and where the
streamed LOD ring starts. After many iterations:

- `nearCutoff = 0` in the fragment shader (don't discard near LOD).
- Distance-dependent depth bias in the vertex shader: inside
  `biasThreshold = viewDist * 0.85`, LOD loses to real chunks; past
  that, LOD wins and covers the fog-colored real chunks.
- Mesher null-neighbor = covered (boundary chunks don't emit walls).

…and the user still reports a visible ring. The user's intuition:

> Would we just decrease the distance at which we start loading LOD
> chunks (while keeping the far distance the same) and accept a
> small overlap?

That's exactly the right fix. We confirmed the analysis:

## What's actually wrong

The renderer is configured to **want** LOD voxels in the
`vd*0.85 .. vd` fade band so they win the depth test and color the
fog-colored fragments with actual distant terrain. But the server's
`IsInsideVoxelDisc` skips emitting chunks whose farthest corner is
inside the disc, so **no LOD data ever reaches the client for that
band.** Renderer is willing; data isn't there. The renderer-side fix
(distance-dependent bias) is half the solution; the other half is
server emit policy.

```text
worldDist:    0 ─────── 0.85*vd ─────── vd ─────────────── ring edge
real chunks:  opaque    fog-fading      gone
LOD on disk:  yes       yes             yes                yes
LOD emitted:  no        NO ← problem    no                 YES
LOD wanted:   no        YES             YES                YES
```

The `NO ← problem` cell is the visible ring. Real chunks render as
fog/sky in that band; the LOD that should back them up isn't sent.

## The fix

In `HorizonServerMod.IsInsideVoxelDisc`, compare against
`(viewBlocks - overlapBlocks)²` instead of `viewBlocks²`:

```csharp
// Current
long discBlocksSq = (long)effectiveBlocks * effectiveBlocks;

// Proposed
int overlapBlocks = Math.Max(0, config.LodFogOverlapBlocks);
int innerEdge = Math.Max(64, effectiveBlocks - overlapBlocks);
long discBlocksSq = (long)innerEdge * innerEdge;
```

New `HorizonConfig.LodFogOverlapBlocks` default `128` (≈ 12.5% of
`vd=1024`, matching the `0.85 * vd` renderer threshold within rounding).
Per-world tunable if the server admin wants more or less aggressive
overlap.

That's the only code change. ~5 lines.

## Why this works

- **Server emits an extra annulus** of LOD chunks for the band
  `vd - overlap` to `vd`. Renderer already knows what to do with them
  (the distance-dependent bias flips sign at `vd * 0.85`, so chunks in
  the overlap band that *should* be hidden behind opaque real chunks
  are hidden by the positive bias, and chunks in the fade band where
  real has gone fog-colored are revealed by the negative bias).
- **Data already on disk.** The pregen + buildcoarse work covered the
  full radius regardless of disc; we just stopped streaming part of it.
  No new peek work, no new disk reads, no recompute.
- **No client changes.** Renderer logic is unchanged. We're feeding it
  the data it was always asking for.

## Cost analysis

For `vd = 1024`, `overlap = 128`:

| dimension          | calculation                       | result        |
|--------------------|-----------------------------------|---------------|
| inner edge moves   | 1024 → 896 blocks                 | -128 blocks   |
| inner edge chunks  | 32 → 28                           | -4 chunks     |
| annulus area       | π(32² - 28²) ≈ π·240             | ~754 chunks   |
| annulus chunks (Chebyshev) | (65² - 57²) / actual emit logic ≈ | ~800-1200 chunks |
| existing LOD ring  | (513² - 65²) ≈                    | 259k chunks   |
| % increase         | 1000 / 259000                     | **~0.4%**     |

So the cost is negligible relative to the existing ring.

Per-tick streaming cost:
- Existing PushColumns: 100 chunks/tick (capped). The annulus chunks
  are *closer* to the player than most ring chunks, so the
  distance-prioritized push queue will tend to push them first. The
  outer ring may be slightly slower to fill (10-20% delay), which is
  fine since the visible benefit is at the seam.

Per-frame meshing cost:
- ~800 extra meshes in the client store. Each ~1-3k vertices at
  detail 1 (the closest LOD detail). Hidden by depth bias under
  opaque real chunks, so they reach the fragment stage but mostly
  fail the depth test cheap. Real GPU work is minimal.

## Validation plan

After implementing:

1. **Verify the data path.** `vstat` should show the
   `cheb 30-34 by quadrant` counts plus more chunks in cheb 28-30
   (the new annulus). The smallest `near` value in the nearest-list
   should drop from ~870 (last value the user reported) to ~770 or
   so.
2. **Visual check, side-by-side.** Take a screenshot at the same
   pose before and after, looking at the gap location. The horizontal
   band that's currently sky-colored should fill with continuous LOD
   terrain.
3. **Edge cases**: stand at chunk boundary, look in cardinal vs.
   diagonal directions, verify no asymmetric gap (the existing
   diagonal vs. cardinal-fix work should already handle this; just
   re-checking).
4. **Performance check**: `last frame: drawn=N` should be ~0.5-1% higher.
   No frame rate change should be visible.

## Why we deferred

The current pregen is mid-run; introducing a server change now would
mean restarting the server (lose `lodCandidates` queue, slow down the
already-slow throughput further) and we'd be debugging a code change
on top of mid-run pregen state — not a clean experiment. Better to
let pregen finish first, then deploy the overlap, then validate on a
fully-populated world.

## When to revisit

Pick this up after `peek queue: 0 candidates pending` is reached and
the world's been restarted from disk-only state. At that point the
test is clean: do you see the fade band fill with LOD voxels, yes or
no.

If it works, the implementation lands as a single commit + a
companion roadmap update to mark M2.6e "fully solved" with the actual
correct fix (the previous "fix" commits closed the data path on the
client side; this one closes the missing pipe on the server side).

## Pointers

- Server emit policy:
  `topo-horizon/src/HorizonServerMod.cs::IsInsideVoxelDisc` (~line 960)
- Renderer bias inversion threshold:
  `topo-horizon/src/VoxelLodRenderer.cs::OnRenderFrame`, the
  `biasThreshold` uniform set to `viewDist * 0.85f` (~line 250).
- Config addition: `topo-horizon/src/HorizonConfig.cs`, add
  `LodFogOverlapBlocks` next to `LodChunkRadius`.
- Roadmap section to update on land:
  `doc/planning.full-lod-horizon.md` M2.6e paragraph.
