# topo-horizon chat commands

Two namespaces, distinguished by prefix:

- **`/topohorizon ...`** — server-side. Requires `controlserver` privilege.
  Runs on the host process; output goes through the chat system (visible to
  the caller, logged to `server-main.log` under `[TopoHorizon]`).
- **`.topohorizon ...`** — client-side. No privilege check. Runs locally in
  the client process; output goes to `client-main.log` and (where wired) a
  scratch file in `/tmp/`.

The two trees share a name (`topohorizon`) but are completely independent —
the engine dispatches on the prefix, so they never collide.

`/frustumtest` is a top-level client command kept from the M1 era (see end
of this doc).

---

## Server commands (`/topohorizon`)

All require `controlserver`. Run from the in-game chat or the server console.

### `/topohorizon dumpsummary <chunkX> <chunkZ>`

Dump the cached M1 LOD summary (4×4 height + surface-block-id grid) for the
chunk column at `(chunkX, chunkZ)`. Reports `"No summary cached"` if the
chunk has never been peeked or naturally loaded.

### `/topohorizon here`

Same as `dumpsummary` but for the chunk the caller is standing in. Prints
the caller's exact block position and computed chunk coords first.

### `/topohorizon stats`

Print the M1 summary store stats: total summaries, pending dirty count, and
the on-disk path (`summary.lod`).

### `/topohorizon tallest`

List the 20 chunks with the highest sampled heights across the M1 store.
Useful for finding bogus `RainHeightMap` outliers that escape the
median-substitution filter in `TryComputeSummary`.

### `/topohorizon benchmark <count>`

Issue `count` (1..1000) `PeekChunkColumn(Terrain)` requests for chunks
starting 100 chunks NE of the caller. Reports total wall-clock, average
ms/chunk, and effective rate when all peeks have completed. The peeks run
asynchronously, so the result message arrives after the command returns.

### `/topohorizon m2extract`

M2.2 diagnostic: extract a `LodColumnGrid` for the caller's currently-loaded
chunk and report `(detail0 cols, segs total, segs non-empty, max segs/col,
ms)` + a sample of the center column's segments. Confirms the
column-extractor produces sane data for actual world chunks.

### `/topohorizon m2store`

M2.5a–b column-store + worker diagnostics, plus a serialize round-trip
check on the caller's chunk. Five lines (as of M2.7):

```
[M2.5a] column store: N chunks total (R chunks / M regions resident).
[M2.7] coarse cache (disk): C entries on disk, K regions resident; pending extracts: E.
[M2.5b] region worker: Q queued; loads Xl/Yl; puts Xp/Yp.
[M2.6e] peek queue: P candidates pending; F chunks in flight.
chunk (cx,cz) is stored. grid: detail 0, K cols, S segs. serialize round-trip OK.
```

- **column store** — `N` is the in-memory presence index of every stored
  detail-0 chunk key (cheap, no disk). `R/M` is the currently-resident set,
  bounded by `MaxResidentRegions = 256` (see `LodColumnStore.cs`).
- **coarse cache (disk)** — `C` is the count of cached `(cx, cz, detail)`
  triples on disk across detail levels 1..4. Disk-persistent as of M2.7
  via `LodCoarseStore`. `K` is the currently-resident regions (cap 64).
  `E` is the number of off-thread extracts in flight; should sit at 0-1
  in steady state.
- **region worker** — single thread that handles both region loads (from
  PushColumns misses) and region puts (from off-thread extract writebacks).
  `Q` is the current work-queue depth. `Xl/Yl` = completed loads /
  total scheduled loads. `Xp/Yp` = completed puts / total scheduled puts.
  Catching-up state shows `Xl < Yl` or `Xp < Yp` briefly; healthy state
  shows them in step (gap ≤ ~10).
- **peek queue** — `P` is the number of chunks queued for peek
  (`lodCandidates.Count`); `F` is in flight (`lodInFlight.Count`).
  Capped at `MaxInFlightPeeks=64` to avoid VS worldgen cascade contention
  (see `doc/pregen-throughput.md`).
- **chunk + serialize round-trip** — caller's chunk presence + a
  `LodColumnGridMsg` round-trip check. `OK` confirms the grid can be
  serialized to wire/disk format and back without data loss.

The canonical "is the column store healthy?" smoke test. Also the only
way to watch `pregen` / `buildcoarse` progress: run it before, wait some
minutes, run it again, compare the deltas.

### `/topohorizon repeek <radius>`

Invalidate every stored chunk within `<radius>` chunks (Chebyshev) of the
caller. Removes the chunk from `columnStore` (presence index + region
grids) and invalidates the coarse cache for that chunk. The rescan tick
will then re-enqueue them for peek under the *current* `UntilPass`
setting.

Use when the peek policy has changed (e.g. switching from
`Terrain` to `Vegetation`) and existing region files hold stale data
that needs refreshing — without nuking the entire `columns/` directory.
Reports the count of invalidated chunks. Bound by `radius ≤ lodChunkRadius`.

### `/topohorizon pregen <radius>`

M2.7. Walk a chunk-Chebyshev square around the caller and queue every
chunk that isn't already in the column store for peek. The existing
rescan/peek pipeline drains the queue at `LodGenChunksPerSec` (effective
rate capped by VS Vegetation throughput — see `doc/pregen-throughput.md`).
Each completed peek extracts detail-0, downsamples the full detail
pyramid, and persists every level. Idempotent (chunks already on disk
are skipped, counted as `already stored`).

Reports `enqueued`, `already stored`, `in flight`, and an ETA based on
budget vs. queue size. Use once per world; on subsequent joins the cached
pyramid loads from disk with no recompute.

`lodCandidates` is in-memory only — a server restart wipes the queue (but
the chunks already peeked and stored on disk are preserved). To resume,
re-run `pregen` with the same radius; already-stored chunks are skipped.

### `/topohorizon buildcoarse <radius>`

M2.7 fast-path. For every chunk in `<radius>` that has detail-0 in the
column store but is missing one or more coarse detail levels in
`coarseCache`, load detail-0, downsample to all missing levels, and
`Put` each. Runs the actual work on a background `Task.Run` so the
chat command returns immediately; progress logs every 5 s.

~30-90 chunks/sec (just `TryGet(detail-0) + downsample + Put`), versus
~3 chunks/sec for a full re-peek through the Vegetation pass.
**Use to populate the coarse pyramid for chunks that pre-date the
M2.7 OnChunkPeeked downsample-pyramid change** without paying the
re-peek cost.

Typical workflow on an existing world:

1. `/topohorizon buildcoarse 256` — fast-path the chunks that have
   detail-0 already (~10-25 min).
2. `/topohorizon pregen 256` — fill in chunks that don't have detail-0
   (the actually missing data; hours).
3. Wait for `m2store`'s `peek queue: 0 candidates pending` then restart.

---

## Client commands (`.topohorizon`)

No privilege check. Type with a `.` prefix in chat.

### `.topohorizon vstat`

M2.5a-ii voxel renderer diagnostic. Output goes to **three** sinks:

1. `/tmp/lodstat.txt` (appended, ISO-timestamped header) — the reliable one.
2. `client-main.log` via `Logger.Notification`.
3. Chat UI as a `TextCommandResult.Success` (visible to the caller, not
   logged anywhere persistent).

Reports:

- Player chunk + camera world position.
- `viewDist=N (approved=A desired=D)` — see "ViewDistance quirks" below.
- `nearCutoff` in blocks. After M2.6e+ this is `0` (no fragment-stage
  disc cull); the distance-dependent depth bias does the work instead.
- Client column store size, meshed count, dirty (received-but-not-meshed) count.
- Per-frame counts: `drawn=N tileCulled=M frustumCulled=K`. The actual
  render path's bookkeeping — `drawn` is what reaches the GPU each frame.
- Distance-band histogram of stored chunks by chunk-Chebyshev distance:
  `0`, `1`, `2`, `3`, `4-7`, `8-15`, `16-31`, `32+`.
- `cheb 30-34 by quadrant` — count of boundary chunks in each cardinal
  strip (N/S/E/W) and each diagonal quadrant (NE/SE/SW/NW). Detects
  asymmetric population that would indicate a one-sided server emit
  or LRU bias.
- The 60 nearest stored chunks (was 8 pre-M2.6e), sorted by nearest-face
  block-distance, with both `near` and `far` distances, `meshed=Y/n`,
  detail level, and `tileCull=Y/n`.

The histogram, quadrant counts, and nearest-list were the single most
useful diagnostic during the M2.6e debug iteration — see
`doc/lessons-m2.5a-ii.md` and the M2.6e commits for the bug-by-bug log.

### `.topohorizon inspect on`
### `.topohorizon inspect off`
### `.topohorizon inspect detail <0-4>`
### `.topohorizon inspect radius <chunks>`
### `.topohorizon inspect status`

M2.7 near-field LOD inspection mode. Lets you stand anywhere and judge
whether the LOD mesher / downsampler produce correct voxels at each
detail level, by extracting your already-loaded real chunks on the
client and rendering the resulting LOD voxels on top of real chunks
with negative depth bias (LOD always wins). The streamed-LOD ring is
suppressed while inspect is on.

- **`on`** / **`off`** — toggle. Default off. While on, real chunks are
  visually hidden by the LOD voxels covering them (depth bias inverted).
- **`detail <0-4>`** — force every visible LOD chunk to render at this
  quadtree detail level. 0 = per-block (32 cols/edge); 4 = 16-block
  cuboids (2 cols/edge). Default 0.
- **`radius <chunks>`** — Chebyshev radius around the player to extract
  from. Default 16 chunks (~512 blocks). Larger = more client-side
  extract cost per frame.
- **`status`** — prints `inspect mode={ON,off} detail=N radius=N meshed=M
  dirty=D grids cached=C`. The `grids cached` count grows as the client
  extracts new chunks and shrinks as you walk away.

Workflow: stand on flat plains → `.topohorizon inspect on` → toggle
through `detail 0..4` → check shores, cliffs, overhangs at each level.
What to flag: missing top faces, vertical walls at chunk boundaries,
empty chunks, wrong colors. See the M2.7-inspect commit for the
expected-vs-broken visual list.

### `/frustumtest` (legacy client command, top-level)

M1 / `summaries` renderer only. Runs one snapshot of the LOD tile frustum
test in the next render frame: per-plane signed distances for a probe point
100 blocks in front of the camera, total tile count, frustum-culled count,
near-disc-culled count, and drawn count. Output goes to the chat UI and
`client-chat.log`. Not relevant when `DataSource=voxel`.

---

## ViewDistance quirks (referenced from `vstat`)

`LastApprovedViewDistance` reads inconsistently between client and server,
which surprised us during M2.5a-ii. Documented here so future-self doesn't
have to re-derive:

- **Client.** `LastApprovedViewDistance` only gets written when the
  server-side mode-change packet's `ViewDistance != ClientSettings.ViewDistance`
  (verified in `ClientWorldPlayerData.UpdateFromPacket`). In the common case
  the values match and the field stays at its `0` default forever. The
  renderer resolves to `Math.Max(approved, desired, 256)` to handle this.
  `vstat` prints both raw values + the resolved one.
- **Server.** `LastApprovedViewDistance`'s getter returns the
  `WorldData.Viewdistance` field — the same field
  `ServerSystemSendChunks.cs:84` uses to drive chunk-sending. So if the
  player has real chunks streaming, this field is the reliable signal.
  `WorldData.DesiredViewDistance` is a separate auto-property that's only
  written on explicit mode-change packets and can sit at `0` indefinitely
  in normal join flows — **don't use it server-side**.

---

## See also

- `doc/planning.full-lod-horizon.md` — full roadmap with M2.6/M2.7 status.
- `doc/notes.lod-storage.md` — where every byte of LOD data lives, what
  survives what kind of restart, sizing knobs.
- `doc/notes.client-cache-tradeoffs.md` — when (and whether) we'd move
  LOD persistence to the client, with bandwidth math and migration cost.
- `doc/notes.inspect-vs-streamed.md` — what inspect mode proved (and
  didn't) about post-pregen visual quality.
- `doc/notes.vs-dh-pregen.md` — why our pregen is slower than DH's and
  what we could do about it.
- `doc/notes.depth-bias-vs-alpha.md` — attempted alpha-blend approach
  (dead end — see the postscript for why).
- `doc/notes.missing-terrain.md` — the structural cuboid-vs-continuous
  problem behind the visible "vertical cliff" at the LOD seam.
- `doc/notes.lag-and-close-lod.md` — heap-K O(N) lag on long walks +
  LOD-on-top-of-real artifact at close range; option matrices and
  combined recommendation for the M2.9 round.
- `doc/pregen-throughput.md` — why pregen runs at ~3 c/s and the levers
  to push it higher.
- `doc/lod-overlap-plan.md` — deferred fix for the disc-edge fog gap;
  pick up after pregen completes.
- `doc/lessons-m2.5a-ii.md` — bug-by-bug log of the streaming debug
  iteration that produced most of the current `vstat` design.
- `doc/lessons-m2.5b.md` — debug iteration that produced the async
  region worker.
