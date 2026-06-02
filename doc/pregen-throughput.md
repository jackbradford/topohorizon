# Pregen throughput — open investigation (2026-06-01)

Status as of 2026-06-01 evening: `/topohorizon pregen` sustains roughly
**3.2 unique chunks/sec** with `LodGenChunksPerSec=10`,
`MaxInFlightPeeks=64`, `UntilPass=Vegetation`. For Portland's 263k-chunk
ring that's ~24 hours of wall clock. The user observed CPU/GPU/RAM
headroom and asked whether we can push the rate higher. We chose to
leave it alone for now; this file captures the diagnosis and the
levers so it can be picked up later.

## What we measured

Two consecutive m2store snapshots, 40 minutes apart:

| metric                 | 19:11:25 | 19:51:59 | delta   | rate     |
|------------------------|---------:|---------:|--------:|---------:|
| column store (chunks)  | 272,666  | 280,463  | +7,797  | 3.2 c/s  |
| coarse cache entries   | 522,400  | 553,556  | +31,156 | 4× col delta |
| worker puts (cumulative)| 660    | 8,444    | +7,784  | matches col delta |
| peek queue pending     | 132,513  | 124,716  | −7,797  | matches |
| in-flight peeks        | 64       | 64       | 0       | cap holds |

Key reads from the numbers:

- **3.2 c/s is real, not a budget cap.** `LodGenChunksPerSec=10` would
  permit 10 issues/sec, but the in-flight cap of 64 is the actual gate
  and it's continuously full. Each in-flight peek is taking ~20 seconds
  to complete on average (64 in flight ÷ 3.2 c/s = 20 s).
- **No wasted work.** `column store delta == worker puts delta ==
  peek-queue drop`. Previous attempts (`MaxInFlightPeeks` unbounded,
  60-second timeout) had `puts > column-store delta` because peeks
  were timing out and being re-issued via the rescan loop — that
  pathology is gone with the post-2026-06-01 5-minute timeout + 64-cap.
- **Coarse cache is free.** Every column-store put produces exactly 4
  coarse-cache entries (one per detail level 1..4), so the 4× ratio in
  the delta confirms the M2.7 OnChunkPeeked pyramid path is wired up
  correctly and persisting to disk.

## Why VS is the bottleneck

VS's worldgen pipeline isn't fully parallel even though our generation
strategy lets us issue many peeks concurrently. Three forces are
visible:

1. **Vegetation neighbor cascade.** `PeekChunkColumn(UntilPass=Vegetation)`
   requires every chunk in a 3×3 (sometimes 5×5) area around the target
   to also reach Vegetation pass. So a single peek expands to up to 9
   chunks of background work. With deep cascades from the Portland mod
   stack (IWantRealisticWorlds + topo + survival), that's the real
   work unit.
2. **Internal worldgen locks.** VS holds shared state across the
   worldgen subsystem (rock strata, deposits, tree placement). CPU
   headroom doesn't translate to throughput because threads spend most
   of their time waiting on each other rather than computing.
3. **Diminishing returns past ~64 in flight.** During the previous run
   we observed 520 simultaneous peeks at 1.5 c/s; with 64 we now see
   3.2 c/s. So *fewer* concurrent peeks delivered *more* throughput —
   the additional parallelism just multiplied cascade contention.

The shape of "throughput rises then falls as concurrency rises" is
classic worldgen-mutex behavior. We're past the linear-scaling regime.

## Levers to try later

Ranked by best-impact-per-effort first.

### 1. Tune `MaxInFlightPeeks`

- **Currently 64.** Empirically much better than 520.
- **Try 96 or 128 next.** If the sweet spot is higher, throughput rises.
  If contention reasserts, it stays flat or drops. ~10 min test window
  per setting; cheap to revert.
- **Procedure**: take an m2store snapshot, change the constant, build +
  deploy + restart, run for 10 min, take another m2store snapshot,
  compare `column store delta / time`.
- **Upper-bound risk**: too high reintroduces the 6,000-timeout flood
  observed in the unbounded run. The 5-min timeout will absorb more
  than the previous 60s did, but the wasteful re-peek pattern can come
  back if VS's internal queue saturates.

### 2. Switch `UntilPass=Vegetation` to `TerrainFeatures`

- **Where**: `HorizonServerMod.IssuePeek`, the `ChunkPeekOptions.UntilPass`
  line.
- **Expected impact**: ~5× throughput (Vegetation is the expensive
  pass — TerrainFeatures stops before tree placement).
- **Cost**: distant LOD loses trees. The disc-edge silhouette gap that
  M2.6 inspect work spent hours debugging comes back. Workable for a
  fast pre-gen as long as we accept the silhouette compromise; a future
  enhancement could pregen at TerrainFeatures and lazy-re-peek a
  configured inner ring at Vegetation for the trees that matter
  visually.
- **One-line revert if the visual hit is unacceptable.**

### 3. Spatial batching: prewarm the cascade

- **Idea**: instead of picking the nearest candidate to the player
  (current behavior), drain candidates in spiral-order tiles (e.g.,
  one 4×4 chunk patch at a time). The cascade for chunk N's
  Vegetation needs N's neighbors at Vegetation pass; if those
  neighbors were just peeked, VS can short-circuit the cascade.
- **Expected impact**: hard to predict — possibly 2-3× if cascades
  dominate, possibly nothing if VS's worldgen doesn't share work
  across peeks.
- **Cost**: ~50 lines to change `TryPopNearestCandidate` into a
  tile-based picker. Loses the "nearest-to-player-first" ordering,
  which matters when a player is exploring but not for offline pregen.
- **When to try**: if 1+2 don't get us under ~5 hr for the full ring.

### 4. Don't bother: raise `LodGenChunksPerSec` / `genBudgetPerTick`

- **Why not**: the cap is filling on every tick already. The budget
  isn't the bottleneck; VS's effective rate is. Raising the budget
  just pushes more candidates into `lodInFlight` faster, hitting the
  64-cap immediately. We already test this experimentally — the
  `enqueued=0` outputs from `pregen 128` were the smoke (rescan had
  already saturated the candidate queue before pregen even ran).

### 5. Wait for VS worldgen optimizations

- **Not our project.** Documented for completeness — if a future VS
  release ships per-chunk worldgen parallelism, this whole bottleneck
  disappears and we just bump our cap.

## How to know we're done with this investigation

- **Stop tuning when**: pregen finishes a full 256-radius in <8 hours.
  At that rate it's overnight-once-per-world and we move on.
- **Move on without further work if**: lever 1 (cap tuning) gives us
  ≥5 c/s and we accept a ~14-hour pregen as fine for a one-time job.
- **Re-open if**: future maps or denser mods push the rate below 1 c/s
  and a Portland-equivalent pregen blows past 48 hours.

## Pointers

- Pregen command: `HorizonServerMod.OnPregenCommand`.
- In-flight cap + timeout constants: `HorizonServerMod.MaxInFlightPeeks`
  (currently 64), `HorizonServerMod.InFlightTimeoutMs` (currently 5
  min).
- Peek pipeline: `IssuePeek` → `OnChunkPeeked` →
  `LodColumnExtractor.Extract` → `columnStore.SchedulePut` +
  pyramid downsample + `coarseCache.Put` per detail level.
- Roadmap context: `doc/planning.full-lod-horizon.md` (M2.7 pregen
  paragraph). M2.7 is now: pregen + disk coarse cache landed
  2026-06-01.
