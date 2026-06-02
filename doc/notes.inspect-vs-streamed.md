# Inspect mode vs. pregen-streamed LOD: what's the same and what's new

**Status**: written 2026-06-01 mid-pregen, in answer to:

> Sanity check: what I saw in inspect mode — we'll have all that data
> after the pre-gen? So any rendering issues will be our client-side
> optimizations?

Short version: **the per-chunk voxel data is identical**; what comes
out of pregen and onto disk is the same shape inspect mode rendered.
A few things were not exercised by inspect, and those are where new
visuals can still show up post-pregen.

## Why the data is identical

Both inspect mode and pregen go through the same two pieces of code:

| Stage | Class | What it does |
|---|---|---|
| Voxel extraction from a real chunk | `LodColumnExtractor` | Per-column segment-list scan, RLE pack |
| Detail-1..4 generation | `LodColumnDownsampler` | Per-Y majority vote in 2×2 quadtree |

Inspect mode calls them on chunks the **client** has loaded (which
have completed VS's full worldgen through Vegetation pass, since
they're real loaded chunks). Pregen calls them on chunks the
**server** has run `PeekChunkColumn(UntilPass=Vegetation)` on. Both
inputs are chunks at the same worldgen stage; both outputs go through
the same extractor + downsampler. So:

- A chunk that looked right under inspect mode at detail 0 will look
  identical at detail 0 when streamed post-pregen. ✓
- A chunk that looked right at detail 4 in inspect will look identical
  at detail 4 when streamed. ✓
- The mesher rules (cull walls when neighbor is covered or missing,
  emit tops at segment-Y boundary) are the same code path. ✓

In short: **per-chunk voxel quality is locked in.** What inspect
showed you is what you get.

## What inspect did NOT test

Three things you'll see for the first time after pregen + restart:

### 1. Long-distance detail-3/4 at the ring edge

Inspect default radius was **16 chunks** (~512 blocks). The streamed
ring goes out to **chunk-radius 256** (~8192 blocks). You validated
that detail-4 looks correct at 16 chunks away; you did not validate
that it looks correct at 200+ chunks away through atmospheric haze,
under oblique camera angles, against the sky.

Likely-fine prediction (the data is the same), but it's the
first untested visual surface.

### 2. The disc-edge seam

Inspect mode used **negative depth bias** to make LOD always win over
real chunks — you were specifically forcing it to render on top.
That's the opposite of the streamed case, where LOD is supposed to
*yield* to real chunks except in the fog-fade band at the disc edge.

The fog-gap issue is the **one known unresolved item** and is a
**server emit policy issue**, not a rendering bug — see
`doc/lod-overlap-plan.md` for the ~5-line fix slated for after pregen
completes.

### 3. The distance-banded detail-level transitions

Inspect mode rendered every chunk at one user-forced detail level
(0..4 via `inspect detail N`). Streamed mode picks per-chunk detail
based on Chebyshev distance to the player (closer = finer). The
**transitions** between bands — e.g., the visual line where chunks
flip from detail-1 to detail-2 — were not tested in inspect.
Probably a non-issue (each level individually looked clean) but could
surface as a visible "ring" if band boundaries are too sharp.

## What categories of issue can still happen post-pregen

| Category | Cause | Where to look |
|---|---|---|
| Disc-edge fog gap | Server doesn't emit chunks in the fade band | `doc/lod-overlap-plan.md` — the `IsInsideVoxelDisc` change |
| Slow join refresh / pop-in on join | Mesh budget `MaxChunkMeshesPerFrame=2` | `VoxelLodRenderer.cs` |
| Pop-in while walking | Client store LRU evicts then re-streams from server | `HorizonClientStoreMod.cs` |
| Visible detail-band rings | Per-distance detail selection too sharp | `VoxelLodRenderer.cs` band selection |
| Frustum / tile cull artifacts | AABB or band-edge math | `vstat`'s `tileCulled` diagnostic |
| Bandwidth feels slow on first join | Server push rate vs. client store fill | `doc/notes.client-cache-tradeoffs.md` |

None of these are "the LOD data is wrong" problems. They're all
streaming-policy, rendering-policy, or shader-bias problems — i.e.,
**client-side optimizations or server-side emit policy**, not
extractor or downsampler bugs.

## Bottom line

After pregen completes:

- ✓ Per-chunk voxel quality is exactly what inspect showed.
- ✓ The downsample pyramid is on disk for every chunk in the ring.
- ✓ Joining is a "pure read" — no recompute, no peek, no Vegetation cascade.
- ⚠️ The disc-edge fog gap is still there (data is on disk, but server
  doesn't emit it; fix is documented).
- ❓ Long-distance detail-3/4 is the only place you might see something
  visually new.

So yes — for everything except the documented overlap fix, **remaining
work is shader/mesh/streaming-policy optimization, not data
correctness.**

## See also

- `doc/commands.md` — `inspect` subtree details + `vstat` diagnostics.
- `doc/notes.lod-storage.md` — what's on disk after pregen.
- `doc/lod-overlap-plan.md` — the one known remaining server-side fix.
- `doc/pregen-throughput.md` — why pregen runs at ~3 c/s.
- `doc/notes.client-cache-tradeoffs.md` — whether/when streaming
  bandwidth becomes a concern.
- `topo-horizon/src/LodColumnExtractor.cs` — the extractor shared
  between inspect and pregen.
- `topo-horizon/src/LodColumnDownsampler.cs` — the downsampler shared
  between inspect and pregen.
- `topo-horizon/src/VoxelLodRenderer.cs::RenderInspectFrame` — inspect
  rendering path (negative bias, all chunks emit).
- `topo-horizon/src/VoxelLodRenderer.cs::OnRenderFrame` — streamed
  rendering path (distance-banded detail, distance-bias inversion).
