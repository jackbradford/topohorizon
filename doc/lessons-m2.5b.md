# Lessons — M2.5b loose-end debug iteration (2026-05-31)

The initial M2.5b commit (`653cf15`) shipped coarse cache + off-thread
extract and visually validated correctly, but the server log immediately
revealed sustained `Server overloaded. A tick took 500-1100ms` warnings
for 5+ minutes after every restart. Three days of "fix the obvious
candidate, measure, learn it was something else" followed. Here's the
chain, ending in the actual fix.

Each bug: **observation → theory → measurement → real cause → fix.**

---

**Cross-reference:** initial M2.5b shipped as `653cf15`. The four rounds
below correspond to `1a28568` (round 1), `1767a25` (round 2 instrumentation),
`0efd8bb` + `87ad75e` (round 3), `0658a74` (round 4 — the actual fix).
Polish on top: `90dcf82` + `898e009` (see `doc/m2.5b-polish.md`).
`git show <hash>` for any.

---

## Round 1 — "the heap sort must be the cost"

**Observation.** Drain ticks 500-1100 ms after a fresh-world rescan adds
~130 k entries to per-player `Pending`. PushColumns iterates + full-sorts
all of it every drain tick.

**Theory.** `List.Sort(130k)` is ~22 ms; the per-entry loop processing
100 entries dominates the rest.

**Fix (`1a28568`).** Top-K via .NET `PriorityQueue` (priority = -dist), so
we extract the K nearest in O(n log K) ≈ 5 ms instead of full-sorting.
Also cache-first lookup (consult `coarseCache` before
`columnStore.TryGet`), and bump `MemoryCoarseCache` cap 1024 → 4096.

**Reality.** Server log after deploy: overload warnings unchanged.

**Lesson.** When a fix doesn't help, the cost was somewhere else. Don't
keep stacking optimizations on the same suspected hotspot.

---

## Round 2 — "must be SaveRegion on the main thread"

**Observation.** Region files on disk are 21-23 MB each (`du -sh` showed
576 files / 8.2 GB total). `columnStore.Put` from the off-thread extract
bounces back to the main thread via `EnqueueMainThreadTask`, where
`Put` → LRU evict → `SaveRegion` could fire a 22 MB sync write.

**Theory.** With chunks arriving at 10/sec across the LOD ring, evictions
constantly fire 100-200 ms writes on the main thread.

**Fix attempt — first instrumentation (`1767a25`).** Added Stopwatch
breakdown to `OnDrainTick`: `dirty`, `push`, `sync`, `pushcol`. Logged
post-extract `writeback` callbacks `(put, inv, enq)` if total > 50 ms.

**Reality.** Log showed `dirty=0 push=0 sync=0 pushcol=482ms` consistently.
**Zero `writeback` lines** — i.e., every writeback was under 50 ms. The
SaveRegion-on-main-thread hypothesis was **wrong**.

**Lesson.** Disk profile numbers can mislead — region files can be huge
but writes can still be fast (NVMe + protobuf serialize is much quicker
than back-of-envelope at 200 MB/s suggests). Always check the actual
timing before concluding.

---

## Round 3 — "must be the downsample inside PushColumns"

**Observation.** `pushcol=482ms` with all the cost inside the per-entry
processing loop. The downsampler chains `DownsampleOnce` 4 times to get
from detail 0 → 4 — 256 + 64 + 16 + 4 = 340 column visits, ~3.4 k segment
copies, 4 builder allocations, 4 `.ToArray()` calls.

**Theory.** The downsample-chain is doing 85× more work than needed for
nearest-neighbor sampling. One-shot multi-level pick is equivalent.

**Fix (`0efd8bb`).** Rewrote `LodColumnDownsampler.DownsampleTo` to jump
directly to `targetLevel` in a single pass. For detail 0 → 4: 4 column
visits, ~40 segment copies, 1 builder, 1 `.ToArray()`.

**Finer instrumentation in same flight (`87ad75e`).** Added per-step
`Stopwatch.GetTimestamp()` accumulators inside the per-entry loop:
`lookup` (cache + `columnStore.TryGet`), `downsample` (the call itself
+ cache `Put`), `msg` (`LodColumnGridMsg.From`).

**Reality.** Log: `lookup=150-550 ms`, `downsample=0.3-0.5 ms`, `msg=0.1 ms`.
**The downsampler fix worked perfectly**, but it wasn't the bottleneck.
The whole cost was `columnStore.TryGet` paging regions from disk — and
not SaveRegion (writes), but LoadRegion (reads). Each region is 22 MB,
protobuf-deserialize ~3-5 ms in a tight loop, multiplied by 50-100 region
faults per push tick.

**Lesson.** A correct theory ("the downsampler is wasteful") doesn't make
it the dominant cost. The instrumentation that splits the loop is what
finally pointed at the real culprit.

---

## Round 4 — "the real fix: async loads on a worker thread"

**Real cause.** PushColumns processes 100 nearest chunks per tick, drained
outward through the LOD ring over time. With ~547 regions and only 64
resident, the working set never converges — every tick brings in a new
ring band, faulting new regions, blocking the main thread on each
deserialize.

**Three-part fix (`0658a74`).**

1. **`MaxResidentRegions` 64 → 256** (~5.6 GB RAM ceiling). Larger active
   working set so the player's near-front of the LOD ring stays resident
   even as the loader rotates the back.
2. **Thread-safe `LodColumnStore`.** Single internal `lock` around all
   public mutations. Disk I/O can happen inside the lock, but the
   non-blocking path below keeps the main thread out.
3. **Background region loader.** `LodColumnStore.TryGetIfResident`
   (non-blocking, pure hash-map lookup) + `ScheduleLoad` (enqueue for
   background worker). PushColumns uses both: on miss, schedule the
   load and leave the entry in `Pending` for a future tick. A dedicated
   worker thread drains the load queue, runs `LoadRegion` off-main, and
   installs results under lock when done.

**Result.** Drain ticks consistently <100 ms (the instrumentation
threshold went silent). Zero `Server overloaded` warnings after deploy.
`/topohorizon m2store` reports the loader stats (`region loader: 0
pending; 577 loaded; 577 scheduled total`) — the active set rotates
through ~600 regions per session as the player drains chunks outward.

**Lessons.**

1. **Decouple disk I/O from the tick.** Once measurement showed disk
   reads were the cost, no per-call optimization (cache size, sort
   algorithm, downsampler reshape) could fix it — the work was simply
   too big for the budget. The right answer is an async path that drops
   the I/O off the hot path entirely.
2. **Threading is cheap when the contract is narrow.** A single lock
   around an existing store, plus one worker thread and a
   `ConcurrentQueue`, is enough. We didn't need fine-grained locks or
   lock-free structures.
3. **A non-blocking "miss" return is the simplest backpressure.**
   PushColumns naturally retries entries that were missed because they
   stay in `Pending`. No retry queue, no callback storage.

---

## Residual cost worth noting

The new `writeback` log (post-extract main-thread callback) shows
`put=60-200 ms` per call — i.e., `columnStore.Put` for a fresh peek's
chunk is still loading its region synchronously on the main thread. This
runs at ~0.5/sec (bounded by peek rate), so ~50-100 ms/sec of main thread
time, well under budget. No overload warning. **Tracked but not fixed.**

If we ever want to take this off-main-thread too, the parallel approach
applies: `Put` becomes a queue-and-defer, with a "pending puts" set the
async loader merges into the region when it lands. Worth doing if/when
peek-rate budget bumps make this visible.

---

## Diagnostic that made it all tractable

The drain-tick + per-step `Stopwatch` log was the single most valuable
piece of code added this session. Each iteration narrowed the search
space:

- Round 1: nothing showed up because there was no log yet.
- Round 2: confirmed cost was 100% in PushColumns (not other M1 phases).
- Round 3: confirmed cost was 99% in the per-entry loop, not heap/drain/send.
- Round 4: confirmed cost was 99% in `lookup`, not downsample or msg.

Without the per-step split, we would have kept "fixing" the wrong layer.
Lesson for the next big-perf milestone: **invest in measurement before
fixing.** The instrumentation is intentionally left in
`HorizonServerMod.PushColumns` (gated to log only when over the
100 ms threshold) so future regressions surface immediately.

---

## Pointers

- Code: `topo-horizon/src/LodColumnStore.cs` (lock + worker thread +
  `TryGetIfResident` / `ScheduleLoad`).
- Code: `topo-horizon/src/HorizonServerMod.cs` (`PushColumns` uses the
  non-blocking path; drain-tick instrumentation surfaces breakdown when
  over 100 ms).
- Code: `topo-horizon/src/LodColumnDownsampler.cs` (one-shot multi-level
  downsample; the `DownsampleOnce` legacy path is retained for the
  future M2.6 averaging variant).
- Roadmap: `doc/planning.full-lod-horizon.md` (M2.5b validated + loose-end-fix).
- Companion: `doc/lessons-m2.5a-ii.md` (the M2.5a-ii six-bug iteration).
