# How distant LOD terrain is sourced: the LOD ring peek pipeline

**Status**: reference / mental-model doc, written 2026-06-02. Captures
how topo-horizon gets the data for distant-terrain LOD, what the "LOD
ring peek" actually is, and why it interacts badly with virgin terrain.
Companion to `notes.vegetation-peek-nre.md` (the specific worldgen-NRE
bug) and `notes.lag-and-close-lod.md` (the server-tick lag work).

## The two zones around a player

VS only streams *real* chunks out to the player's view distance
(`sentRadius`, ~32 chunks ≈ 1 km on this box). Beyond that, vanilla
shows fog/sky. topo-horizon paints a coarse distant-terrain horizon out
to `LodChunkRadius` (256 chunks ≈ 8 km). So:

- **Interior disc** (≤ sentRadius): real chunks. VS owns them; the
  client can extract LOD directly from its own loaded chunks if needed.
- **The LOD ring** (sentRadius → LodChunkRadius): the annulus where *we*
  draw LOD. The server sources and streams it.

(VS itself only loads chunks out to `MaxChunkRadius` ≈ 48, so the vast
majority of the ring — 48→256 — is terrain VS never touches.)

## What "the peek" is — and what it is NOT

To draw LOD for a ring chunk we need its terrain shape (a column of
blocks). For a chunk that's been visited before, it's saved on disk and
we just read it. For a chunk that has **never been generated** (most of
an 8 km ring), there is nothing to read — the terrain doesn't exist yet.

`IWorldManagerAPI.PeekChunkColumn` ("the peek") is how the server gets
it: it runs VS's worldgen pipeline for a column up to a chosen pass,
hands the resulting blocks to a callback, and discards them — **without
installing a live chunk** (no ticking, entities, lighting, memory cost).
"Generate just enough to look at it, then throw it away."

Two clarifications that are easy to get wrong:

- **The peek is server-side data *creation*, not client delivery.** It is
  NOT "the client getting LODs from the server" — that's the separate
  downstream streaming step (`PushColumns`). The peek manufactures the
  data the server later streams.
- **In virgin terrain the peek *drives* the worldgen.** It's not "VS
  generates the chunk, then we read it." VS does not generate real chunks
  out in the ring at all. The peek itself invokes VS's worldgen on
  demand. So at the frontier there are two *independent* generation
  activities competing for CPU: VS generating **real** chunks right
  around you (the disc), and **our peeks** generating throwaway columns
  for the **ring**.

## The full pipeline (all server-side until the last two lines)

```
ring rescan per player        find ring chunks with no stored LOD column
  (RescanRingForAllPlayers)     - skips the interior disc (IsInsideVoxelDisc)
                                - gates on columnStore.Has(chunk)
        │                         → already stored? no peek needed
        ▼
  queue as candidates          lodCandidates
        │
        ▼
  drain, budgeted              OnLodGenTick + TryPopNearestCandidate
  (LodGenChunksPerSec=10/s,      nearest-first; cap MaxInFlightPeeks=64
   ~40 ms worldgen each)
        │
        ▼
  PEEK                         PeekChunkColumn(cx,cz, UntilPass=Vegetation)
  (HorizonServerMod.IssuePeek)   ← runs VS worldgen, throwaway
        │
        ▼
  OnGenerated callback         OnChunkPeeked: extract a DETAIL-0 column
  (extract + store)              grid (LodColumnExtractor) → LodColumnStore
                                 (the detail-0 source of truth, paged by
                                  16×16-chunk region files)
  ───────────────────────────────────────────────────────────────────────
  PushColumns (per tick)       pick target detail by distance
                                 (DetailForDistance), downsample detail-0 →
                                 target (LodColumnDownsampler, cached in
                                 LodCoarseStore), batch into LodColumnBatch
        │
        ▼
  client receives              HorizonClientStoreMod → ClientLodCache (disk)
        │
        ▼
  render                       VoxelLodRenderer meshes the columns as the
                                 distant horizon
```

## Detail-0-first, then downsample (and why vegetation is *separate*)

The store keeps only **detail-0** grids (full resolution, 32×32 columns
per chunk) as the source of truth. Coarser levels (1–4) are derived by
**downsampling detail-0 on demand** at send time and cached
(`LodCoarseStore`). A single detail-0 grid serves every player at
whatever coarseness their distance calls for.

This detail pipeline is **orthogonal to vegetation.** We do not run the
Vegetation pass *because* of detail-0/downsampling — the whole pipeline
works identically on a terrain-only peek. We run `UntilPass = Vegetation`
purely for **tree height in the silhouette**: without it, distant LOD
sits ~50 blocks below real forest canopy and you get a "sky-band" notch
at the disc edge. So:

- **Detail-0 → downsample**: a requirement of the architecture.
- **Vegetation pass**: an opt-in for visual accuracy, the *cost driver*,
  and the source of the worldgen NRE (see `notes.vegetation-peek-nre.md`).

Drop to a terrain-only peek and the detail/downsample machinery is
unchanged — the LOD just comes out treeless/shorter.

## Why this only hurts at the frontier

Both the peek cost and the vegetation NRE are a **first-visit, frontier
cost**:

- Once you've been somewhere, the real chunks are saved *and* the LOD
  column is stored — the rescan's `columnStore.Has` short-circuits, **no
  peek is issued**, and nothing recurs there.
- The pain is specifically "sprinting into virgin terrain faster than
  generation can keep up": VS racing to make the real chunks under you
  while our peeks race to make the ring's throwaway columns — and the
  peeks run the null-context Vegetation pass that vanilla VS doesn't
  guard against.

Two levers remove it, at different points in the pipeline:

- **Pre-generate the real chunks.** Already-generated columns are saved
  at the "Done" pass; a peek returns the stored column instead of
  re-running worldgen → the null-context generators never run → no NRE
  (the peek still happens but is a cheap read).
- **Pre-store the LOD** (pre-warm `LodColumnStore`). Then the rescan
  never queues a candidate → **no peek at all** → no worldgen *and* no
  peek CPU. This is the fuller relief.

## Key code references

- `topo-horizon/src/HorizonServerMod.cs`
  - `RescanRingForAllPlayers` — finds ring chunks to source (gates on
    `columnStore.Has`, skips `IsInsideVoxelDisc`).
  - `OnLodGenTick` / `TryPopNearestCandidate` — budgeted peek dispatch.
  - `IssuePeek` (~:980) — `PeekChunkColumn(..., UntilPass=Vegetation)`.
  - `OnChunkPeeked` (~:1000) — extract detail-0 + store.
  - `PushColumns` — per-distance downsample + stream to clients.
- `LodColumnExtractor` — peeked chunks → detail-0 `LodColumnGrid`.
- `LodColumnStore` — detail-0 source of truth (region-paged).
- `LodColumnDownsampler` / `LodCoarseStore` — derived coarse levels.
- `HorizonClientStoreMod` / `ClientLodCache` / `VoxelLodRenderer` — client.
- Config: `LodChunkRadius` (256), `LodGenChunksPerSec` (10),
  `MaxInFlightPeeks` (64), `MaxChunkRadius` (48, VS).

## See also

- `notes.vegetation-peek-nre.md` — the null-context Vegetation-pass NRE
  this pipeline triggers in virgin terrain, with the fix options.
- `notes.lag-and-close-lod.md` — the server-tick walk-lag (separate; the
  in-lock store I/O, now fixed) and the close-range LOD artifact.
