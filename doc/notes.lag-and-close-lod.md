# Walking-around lag + LOD visible in vicinity

**Status**: open architecture decision, recorded 2026-06-02 after M2.8 was
otherwise declared done. Two distinct issues surfaced under sustained
walking, with three distinct root causes between them. This file
captures the diagnosis, the option matrices, and the recommended
combined fix so the work can be picked up cleanly.

## The question (user)

> After walking around a bit, I didn't notice much lag at first, but it
> got worse as I walked farther from where I joined the world. I also
> saw some vast areas where there appeared to be z-fighting, perhaps?
> Like the LOD terrain was rendering on top of the real terrain, and I
> could walk right up to it. Ideally the LOD will be invisible when I'm
> in the vicinity. What options do we have for dealing with these
> issues?

## Issue 1: Lag worsens with distance walked

### Symptom

After joining at world-origin and walking briskly for ~15 minutes, the
client begins stalling for seconds at a time. Severity scales with how
far the player has wandered from join.

### Diagnostic evidence

`server-main.log` excerpt:

```
16:27:23  drain 115ms  pc: pending=6938     entries=10  step: lookup=111.8ms downsample=0.0ms
16:27:29  drain 159ms  pc: pending=6522     entries=7   step: lookup=156.1ms downsample=0.0ms
... 15 minutes of walking later ...
16:41:44  drain 190ms  pc: pending=188401   entries=9   step: lookup=183.6ms downsample=0.0ms
16:41:51  drain 161ms  pc: pending=187911   entries=7   step: lookup=153.5ms downsample=0.0ms
```

**Pending grew from 6,938 to 188,401 in 15 minutes.** The 183 ms drain
is not per-chunk work — `downsample=0.0ms` confirms the async path is
clean. The cost is the heap-K iterating all 188,401 Pending entries
each tick to find the 100 nearest to push. With `entries=9` the batch
filled before more chunks were drained, and the per-tick cost is O(N).
At 10 ticks/sec the server can barely keep up.

### Root cause

`HorizonServerMod.PushColumns` runs an O(N) heap-K over the player's
entire `Pending` queue every tick to pick the 100 nearest chunks for
the outbound batch. Pending grows whenever the rescan loop finds chunks
whose `SentDetail` doesn't match the per-distance target — which
happens at every detail-band edge the player crosses. After enough
walking, hundreds of thousands of chunks accumulate in Pending and the
per-tick heap-K cost dominates.

> **Correction (2026-06-02, post-deploy): this root cause was wrong.**
> The `step: lookup=183.6ms` figure above is `pcTickLookup`, which is
> accumulated *inside the per-entry push loop* (the `proc` phase), **not**
> the heap-K pass. After deploying the bounded-Pending fix below, the
> full-format drain log shows `heap=0 drain=0 proc=259` with
> `lookup=259ms` — i.e. the heap scan was always trivial; all the cost is
> the per-entry store lookups. Those lookups (`TryGetIfResident`, `Has`,
> `ScheduleLoad`) are O(1) in-memory ops, so the time is **lock
> contention**: `LodColumnStore.HandlePut` deserialized a 22 MB region
> file *inside* `lockObj` (via `GetRegion(create:true)`), and
> `EvictIfNeeded` serialized 22 MB inside the lock on dirty eviction. The
> worker holding `lockObj` across 20–80 ms of disk I/O stalled the main
> tick's ~100 lock-protected lookups per push. It only bit where regions
> weren't resident — far from spawn / un-pregenerated areas (peeks fire →
> non-resident Puts + eviction churn). The real fix was to move that disk
> I/O off the lock; see *Combined recommendation → follow-up* below.
> Bounded Pending is still worth keeping (it caps the heap scan and the
> Pending memory), it just wasn't the lag.

### Options for issue 1

| Option | Effort | Effect | Notes |
|---|---|---|---|
| **A. Bound Pending size.** Drop entries past cheb-radius N (or oldest N). | ~5 lines | Caps per-tick lookup cost. | Lossy — dropped chunks re-added on next rescan, so they stream eventually but more slowly. |
| **B. Bucket Pending by chunk-cheb.** Each tick, drain from the lowest-cheb non-empty bucket. | ~80 lines | Removes the O(N) scan; bucket-pick is O(1). | Modest re-architecture but mechanical. |
| **C. Maintain a per-player priority queue.** Sorted set keyed by distance; insert O(log N) on rescan, pop O(log N) per tick. | ~120 lines | Optimal. | Has to be invalidated on player movement (distances change) — complex. |
| **D. Move heap-K off main thread.** Background thread maintains the "next 100" rolling. | ~60 lines | Latency 1-tick behind but per-tick cost trivial. | Same dual-thread pattern we've used 3 times. |
| E. Reduce `LodChunkRadius` from 256 to e.g. 128. | 1 config | Cuts ring chunks 4× → Pending grows slower. | UX regression (smaller LOD horizon). |

### Best long-term for issue 1

**B (bucketed) + A as a backstop.** Bucketing is a one-time refactor
that permanently solves the O(N) problem; bounding handles
pathological cases (e.g., teleport across the map). D is also viable
but doesn't solve the underlying O(N) — it just hides the latency.

## Issue 2: LOD visible on top of real terrain at close range

### Symptom

> Vast areas where there appeared to be z-fighting, perhaps? Like the
> LOD terrain was rendering on top of the real terrain, and I could
> walk right up to it.

Player walks past their join area, encounters areas where LOD voxels
appear overlaid on the live real-chunk terrain. Sometimes z-fighting
patterns; sometimes LOD top floating above where real terrain should be.

### Root causes (compounded)

1. **Stale cached LOD from the `emitall` experiment.** Earlier this
   session the user ran `/topohorizon emitall 64`, which makes the
   server emit LOD chunks inside the disc. The client cache persisted
   those inner-ring entries. On rejoin, the cache loads them back into
   the store and the renderer meshes them at cheb 0-15 — well inside
   the real-chunk disc — and the renderer can't tell they were
   experiment-only data vs. legitimately current.
2. **Cuboid LOD overshoots real terrain geometry.** Per-Y-majority
   downsampling for a 4×4 (detail-2) or larger region picks the
   dominant ground level. In mixed cells — e.g., a lake shore where
   most of the region is grass at Y=N+1 but some is water at Y=N — the
   LOD column top sits one block above the real water surface. The
   LOD renders as a flat "lid" floating one block above real water.
3. **Depth bias magnitude is borderline.** `clipPos.z += clipPos.w *
   biasMul * 0.0001` is right at the threshold of 24-bit depth-buffer
   resolution at distance, so z-fighting between LOD and real where
   they nominally match Y is occasionally visible.
4. **Caves and overhangs**: real chunks have empty voxels (holes) at
   surface heights that LOD's solid-column representation fills in.
   The LOD column wins via depth in those holes.

### Options for issue 2

| Option | Effort | Effect | Notes |
|---|---|---|---|
| **A. Re-introduce `nearCutoff`.** Fragment-discard LOD pixels at `xzDist < ~400 blocks`. | ~3 lines | LOD genuinely invisible within 400 blocks. Real chunks always show in vicinity. | Compatible with fog-overlap (overlap band at 896+ blocks still rendered). |
| **B. Bump depth-bias magnitude.** `0.0001 → 0.001` or use distance-scaled bias. | 1 line | LOD definitively loses to real chunks at all distances. | Doesn't fix LOD-overshoot-real-water (that's not z-fighting, that's geometry mismatch). |
| **C. Invalidate cached LOD on join for cheb < N range.** Drop chunks from cache + store before LevelFinalize. | ~20 lines | Removes stale-from-experiment chunks. | Slow re-population from server, partial fix only. |
| **D. Stop server emitting inside disc unless explicitly requested.** Already the default with `LodTestEmitAllRadius=0`. | already done | New chunks don't enter cache inside disc. | Doesn't clean existing cache. |
| **E. Eager cache invalidation via block-edit events.** When real chunks edit, drop cached LOD. | ~30 lines | Long-term cache freshness. | Doesn't fix the immediate "stale from experiment" problem. |
| **F. Cuboid → tessellated heightmap mesh** (Path B from `notes.missing-terrain.md`). | ~600 lines | Eliminates cuboid-side-floats-above-water artifact. | Big architectural change. |

### Best long-term for issue 2

**A + a cache-bust escape valve.** `nearCutoff` is the architectural
answer: LOD is *for* distance, not the foreground. With a configurable
`LodNearCutoffBlocks` (default ~400), LOD becomes invisible in the
area you're walking in, matching the user's stated intent — *"Ideally
the LOD will be invisible when I'm in the vicinity."* Pair with an
explicit `.topohorizon cache clear` command so stale cached chunks
can be purged on demand without manual file deletion.

F (Path B tessellation) is the *correct* long-term fix for issue 2.3
(overshoot at water/cliff transitions) but is a separate, larger piece
of work tracked in `doc/notes.missing-terrain.md`. nearCutoff at 400
blocks hides the artifact well enough in the meantime.

## Combined recommendation

Three small commits would address both issues with high leverage:

1. **`nearCutoff` re-introduction** — ~5 lines + config knob
   `LodNearCutoffBlocks` defaulting to ~400. Hides cached/streamed LOD
   within the disc. Likely eliminates issue 2 entirely.
2. **Bounded Pending** — ~5 lines. Hard cap at e.g. 30k entries; new
   rescan adds get dropped if Pending is full. Keeps heap-K cost
   bounded. Immediate issue 1 relief.
3. **`cache clear` chat command** — ~15 lines. Lets the user nuke the
   client cache without manual file deletion. Belt-and-braces for the
   stale-experiment-data scenario.

Total: ~25 lines, ~30 minutes of work. Defers the bigger architectural
items (B-bucketed Pending, F-tessellated mesh) until we see whether
they're still needed once the leverage fixes are in.

### Implemented (2026-06-02, M2.9)

All three landed and deployed:

1. **`nearCutoff`** — `HorizonConfig.LodNearCutoffBlocks` (default 400),
   read by `VoxelLodRenderer`. Confirmed in-game: no LOD over real terrain
   up close.
2. **Bounded Pending** — `HorizonConfig.LodMaxPendingPerPlayer` (default
   30000) + `HorizonServerMod.TryAddPending`. Confirmed: `pending=`
   plateaus at ~30k, `heap=0` every tick, cap-drop lines log the backlog.
3. **`cache clear`** — `.topohorizon cache clear|stats`,
   `ClientLodCache.Clear` + `HorizonClientStoreMod.ClearDiskCache` (disk
   only; in-memory store left intact to avoid blanking the streamed ring).

### Follow-up (2026-06-02, M2.9): the actual issue-1 fix

The bounded-Pending fix did **not** remove the walk-lag — see the
correction under *Issue 1 → Root cause*. The real cause was in-lock 22 MB
region (de)serialization. Fixed by moving disk I/O off `lockObj`:

- `LodColumnStore.HandlePut` now deserializes the region file **outside**
  the lock (mirrors the existing `HandleLoad`), with a resident/`evicting`
  fast path. This is the primary fix (peek writebacks, ~10/sec, were each
  an in-lock 22 MB read).
- `LodColumnStore.EvictIfNeeded` and `LodCoarseStore.EvictIfNeeded` now
  defer the dirty-victim save to the worker via a holding map (`evicting`)
  + a `Save`/`saveQueue` work item. Held regions are immutable
  (re-promotion **clones**), so the worker serializes them off-lock with no
  data race; concurrent reads/loads find the latest data via `evicting`
  rather than a stale file (this preserves correctness — a naive off-lock
  save would reintroduce missing-chunk holes). `SaveAll` flushes `evicting`
  on game-save/shutdown.

## When to revisit

- **Bucketed Pending (1B)** if `pending` regularly exceeds ~50k even
  after the bound + the rest of M2.9 work. (Note: with the off-lock fix
  in, the heap scan is no longer the bottleneck even at 30k, so this is
  now only about Pending memory, not tick cost.)
- **In-lock disk audit** if walk-lag persists: `evicting` can hold
  several 22 MB regions transiently if eviction outruns the worker's save
  throughput; watch RAM, and check whether the synchronous `Put`/`TryGet`
  paths (one-shot commands) ever land on the tick.
- **Vegetation-pass peek cost / NRE** (`notes.vegetation-peek-nre.md`) —
  the *remaining* lag when traveling into un-pregenerated terrain is VS's
  on-demand worldgen, ~doubled by our LOD ring peeking the Vegetation
  pass (which also throws 30k+ vanilla NREs from null climate / block
  entities). Root-caused 2026-06-02; fix deferred (options A–D there).
- **Tessellated heightmap (2F)** if the overshoot-at-water artifact is
  noticeable past the nearCutoff distance (~400 blocks).
- **Client-cache invalidation (2E)** if block-edit-induced
  inconsistencies between real and cached LOD become user-visible.

## See also

- `doc/notes.missing-terrain.md` — the cuboid-vs-continuous structural
  issue that underlies issue 2.2 (water-overshoot artifact).
- `doc/notes.client-cache-tradeoffs.md` — the existing design rationale
  for the client cache that fed issue 2.1.
- `doc/lod-overlap-plan.md` — the fog-overlap design that nearCutoff
  must remain compatible with.
- `doc/notes.lod-ring-peek-pipeline.md` — how distant LOD is sourced
  (the ring peek → store → stream pipeline); explains the frontier-only
  worldgen cost behind the remaining far-travel lag.
- `topo-horizon/src/HorizonServerMod.cs::PushColumns` — heap-K hot
  path that issue 1 wants to refactor.
- `topo-horizon/src/VoxelLodRenderer.cs` — where `nearCutoff` was
  previously implemented; commit history for the M2.6e deletion.
