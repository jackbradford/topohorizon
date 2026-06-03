# Pre-gen for trees: why detail-0 trees need real chunks, not Vegetation peeks

**Status**: reference, 2026-06-02/03. Resolves the apparent tension between
"detail-0 used to have trees" and "the Terrain-pass peek fix removed
trees." Companion to `notes.lod-ring-peek-pipeline.md` (the pipeline),
`notes.vegetation-peek-nre.md` (the NRE), and `notes.lag-and-close-lod.md`.

## The pivotal fact: a peek of an already-generated chunk returns it as-is

Verified in the decompiled `ServerSystemSupplyChunks` (VintagestoryLib,
the code behind `IWorldManagerAPI.PeekChunkColumn`):

- Each chunk column has a `CurrentIncompletePass` (how far it's been
  generated). A peek/load request carries an `untilPass`.
- Generators run only for passes **between** the chunk's current pass and
  `untilPass`. If `CurrentIncompletePass >= untilPass`, **no generators
  run** — the chunk is returned as-is. (`ServerSystemSupplyChunks.cs`:
  ~446 `currentIncompletePass >= untilPass → FlagToRequeue`; ~473
  `CanGenerateChunkColumn` returns false on the same condition.)

A fully-generated/saved chunk is at the **`Done`** pass. `Done >=`
anything, so **peeking a generated chunk returns its full content —
trees and all — regardless of `LodPeekPass`.** `UntilPass` only governs
how far to generate chunks that haven't been generated yet.

## Consequence — we did NOT lose working trees

With `LodPeekPass = Terrain` (the M2.9 default):

- **Already-generated chunk** → peek reads the `Done` chunk → detail-0
  captures its real wood/leaf voxels → **trees present.** This is exactly
  why "detail-0 used to have trees": the player was in already-generated
  terrain, so peeks were reading `Done` chunks.
- **Virgin chunk** → peek generates only to Terrain (pass 1) → no trees.
  *This is the only place trees are missing* — and there, the old
  Vegetation peek (pass 3) produced NRE-broken / partial trees anyway
  (null climate / block entities; see `notes.vegetation-peek-nre.md`).

So the Terrain default didn't remove trees from working (generated)
terrain; it made the **virgin frontier** explicitly treeless-but-safe
instead of treed-but-crashing.

## The strategy: real chunks are the only reliable tree source

Trees require full-context worldgen. On-demand peeks of *virgin* terrain
can't supply that (climate is null in a peek). So:

1. **Pre-generate the real chunks** for the region you care about (VS
   `/wgen`). Normal worldgen → real trees, `Done` pass, saved — and **no
   NRE** (a real gen, not a peek).
2. **Keep `LodPeekPass = Terrain`.** The LOD peeks over that region now
   read the `Done` chunks → **treed detail-0**, automatically. Flipping
   back to Vegetation buys nothing for `Done` chunks (they return trees
   regardless) and would only re-break the virgin frontier.
3. **`/topohorizon repeek <radius>`** to invalidate any treeless LOD you
   already stored, so the rescan re-peeks and picks up the now-present
   trees.

On-demand and pre-gen **compose**: pre-genned areas get trees for free,
the un-pre-genned frontier stays fast + safe (treeless), and there is no
NRE anywhere. Strictly better than abandoning on-demand or re-enabling
the Vegetation peek.

## Cost / scope

- Trees appear **only where real chunks exist.** A fully-treed horizon
  means pre-genning real chunks across the entire *viewable* extent (the
  heightmap extent) — potentially huge. See `plan.sf-bay-world.md` for the
  scale math on a bounded world.
- Detail-0 is the source of truth; coarse levels downsample from it. So a
  region pre-genned with trees yields treed LOD at every detail level; a
  region peeked treeless can't be "downsampled into" trees.
- A bulk LOD pre-gen command (sweep + peek + store offline) is a *speed-up*
  for populating the LOD store over a large pre-genned area; it is not
  required for correctness — the existing rescan+peek already does it once
  the real chunks exist.

## See also

- `doc/notes.lod-ring-peek-pipeline.md` — the source→stream pipeline.
- `doc/notes.vegetation-peek-nre.md` — the NRE + the `LodPeekPass` knob.
- `doc/plan.sf-bay-world.md` — the bounded-world plan that applies this.
