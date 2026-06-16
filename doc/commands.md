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

Camera **zoom** is on hotkeys, not chat commands — `L` toggles, `[` / `]`
adjust. See [Hotkeys (camera zoom)](#hotkeys-camera-zoom) below.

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

### `/topohorizon emitall <chunks>`

M2.8 experiment. Emit LOD chunks for every chunk within `<chunks>` Chebyshev
radius **regardless of the real-chunk disc** — so LOD streams inside the disc
too, where real chunks also render. `0` restores normal disc-cull behaviour.
Pair with `.topohorizon dbg realover on` on the client to keep real chunks
rendering over the LOD (LOD shows only in the gaps). Sets `LodTestEmitAllRadius`.

### `/topohorizon fillbase <radius>`

M3/P3. Load every **pre-generated** chunk within `<radius>` from the savegame
(NOT worldgen) and extract its detail-0 into the column store, so `buildpyramid`
has a complete level-0 base. Run as the sole activity; progress logs every 5 s.
(Worldgen peeking is `pregen`'s job; this only reads chunks the world already
has on disk.)

### `/topohorizon buildpyramid <radius>`

M3/P3. Fold the clipmap node pyramid (levels 1..`LodMaxNodeLevel`) from detail-0
within `<radius>` chunks of the caller. Run `fillbase` first if the level-0 base
is sparse. Runs in the background; progress in the log. This is what populates
the `nodes/` files the clipmap renderer reads.

### `/topohorizon recompress`

M3 size fix / one-time migration. Rewrite every detail-0 column region file
through the compressed codec (lossless, ~2.5–3× smaller). Run with the server
idle, before `buildpyramid`. Background; progress in the log.

### `/topohorizon m2fold`

M3 test. Fold the 4 loaded chunks of the caller's level-1 node and report the
resulting node — validates the stitch + fold path in-game.

---

## Client commands (`.topohorizon`)

No privilege check. Type with a `.` prefix in chat.

**Which client commands exist depends on `DataSource`** — each renderer
registers its own command tree, so they're mutually exclusive:

- **`voxel`** → `vstat`, `inspect`, `dbg`, `cache`.
- **`clipmap`** → `.clipstat` and `.topohorizon demo-lod / seamdither /
  seamcomposite / snow / aerial` (the "Clipmap-mode" group below). This is what
  portland2 runs.
- **`summaries`** → `/frustumtest` (legacy, top-level, at the end).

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

### `.topohorizon dbg sides on|off`
### `.topohorizon dbg over on|off`
### `.topohorizon dbg flat on|off`
### `.topohorizon dbg realover on|off`
### `.topohorizon dbg status`

M2.8 voxel-renderer debug visualisation toggles (`DataSource=voxel`). Each
isolates one rendering cause; `status` prints the current state of all four.

- **`sides`** — hide the side/bottom faces of LOD columns (tests whether an
  artifact comes from side geometry vs. the height steps).
- **`over`** — force LOD to win the depth test everywhere (LOD covers real
  chunks).
- **`flat`** — un-darken side/bottom faces so every face renders at top-face
  brightness (tests whether a "webby" look is the directional shading vs. the
  geometry).
- **`realover`** — force LOD to a positive depth bias so **real** chunks win the
  depth test (pairs with the server's `emitall`: LOD shows only where real
  chunks don't cover).

### `.topohorizon cache stats`
### `.topohorizon cache clear`

M2.9 client LOD disk-cache controls (`DataSource=voxel`).

- **`stats`** — print the client's on-disk LOD cache stats.
- **`clear`** — delete the on-disk LOD cache (purges stale `emitall` data;
  rejoin to fully clear resident chunks too).

### `.clipstat` *(clipmap-mode, top-level)*

Clipmap LOD renderer stats (`DataSource=clipmap`) — the clipmap equivalent of
`vstat`. Top-level command with its own prefix, not under `.topohorizon`.

### `.topohorizon demo-lod <level> [radius=3]`

Clipmap-mode. Render the area under you as an LOD at quadtree `level`, for
`radius` nodes around you, drawn on top of the real terrain so you can inspect
how a patch looks at that level up close. `level < 0` clears it. E.g.
`.topohorizon demo-lod 2 5`.

### `.topohorizon seamdither`

Clipmap-mode. Toggle the real-terrain↔LOD seam **dither cross-fade** (off = a
hard edge at the disc boundary). Debug toggle for the seam-blend approach.

### `.topohorizon seamcomposite`

Clipmap-mode. Toggle the R34 **unified seam depth-composite** (render the whole
LOD into a depth-FBO, then composite with a per-fragment depth re-encode). See
`doc/rendering/seam-composite-plan.md`.

### `.topohorizon snow ...`

Clipmap-mode. LOD snow-whitening controls — VS snow is a render overlay the
LOD's baked colours don't capture, so the horizon is whitened separately.

- **`.topohorizon snow`** — print status (line, band, strength, auto/manual).
- **`on`** / **`off`** — full strength / off.
- **`auto`** — snowline auto-tracks the live climate/season.
- **`threshold <°C>`** — auto-mode snow temperature; tune to match the real
  snowline.
- **`strength <0..1>`** — whitening strength.
- **`line <Y>`** — manual snowline (world Y); switches off auto.
- **`band <blocks>`** — ramp width from no-snow to full above the line.
- **`color <hex>`** — snow tint (hex RGB).

### `.topohorizon aerial ...`

Clipmap-mode. **Aerial-perspective distance tint** — replaces the LOD's flat fog
blend with realistic, graduated blue-shift haze (per-channel Rayleigh extinction
over the true, unclamped slant range, plus a low-pooling height falloff so
summits poke through). **On by default.** See
`doc/rendering/aerial-perspective.md`.

- **`.topohorizon aerial`** — print status (strength, density, beta, tint,
  height falloff, base Y).
- **`on`** / **`off`** — enable / disable the tint (back to flat fog).
- **`strength <0..1>`** — blend of the aerial model over flat fog (default
  `0.2` = a subtle veil; 0 also turns it off).
- **`density <v>`** — optical density per block (overall haze strength; default
  `0.0006`, ≈ blue 1/e at ~1.7 km).
- **`tint <0..1>`** — blue nudge of the airlight away from the engine fog colour
  (default `0.25`; the graduated shift itself comes from the per-channel
  extinction, not this).
- **`height <falloff>`** — air-density falloff per block of altitude (haze pools
  low; `0` = uniform density).

Note: this *increases* apparent distance (the realistic depth cue), the opposite
of the camera zoom below — they're complementary.

### `/frustumtest` (legacy client command, top-level)

M1 / `summaries` renderer only. Runs one snapshot of the LOD tile frustum
test in the next render frame: per-plane signed distances for a probe point
100 blocks in front of the camera, total tile count, frustum-culled count,
near-disc-culled count, and drawn count. Output goes to the chat UI and
`client-chat.log`. Not relevant when `DataSource=voxel`.

---

## Hotkeys (camera zoom)

The spyglass zoom is bound to **hotkeys**, not chat commands. All three are
registered through VS's hotkey system, so they appear in **Settings > Controls**
and are rebindable. Defaults:

| Key | Action |
| --- | --- |
| **`L`** | Toggle zoom on/off |
| **`[`** | Zoom out (wider FOV) — only while zoom is on |
| **`]`** | Zoom in (narrower FOV) — only while zoom is on |

Behaviour:

- Works by driving VS's `fieldOfView` client setting — no heightmap or LOD data
  needed, so the keys are live regardless of `DataSource`.
- While on, FOV is clamped between **1°** (most zoomed; `zoomMaxFovDegrees`) and
  **~95% of your normal FOV** (least zoomed; `round(baseFov * zoomMinFovFactor)`).
  Each `[` / `]` press steps proportionally (`zoomStepFactor`, ~15%), so the steps
  shrink as you zoom in.
- Movement and mouse-look are unaffected — only a projection parameter changes,
  no input is captured.
- Enable/disable print status to **chat and `client-main.log`** (e.g.
  `[TopoHorizon] Zoom ON — FOV 67° (base 70°)`); `[` / `]` log only.
- Your FOV is captured on enable and restored on disable, world-exit, and mod
  dispose, so the saved setting never sticks at a zoom value.

Config (client `topohorizon.json`): `zoomFeatureEnabled` (default true),
`zoomMinFovFactor` (0.95), `zoomMaxFovDegrees` (1), `zoomStepFactor` (0.15),
`zoomRememberLevel` (true). Implemented in `topo-horizon/src/CameraZoomMod.cs`;
see `doc/rendering/distant-peak-height-illusion.md` for why it exists.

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
- `doc/rendering/distant-peak-height-illusion.md` — why distant peaks look
  squashed/too-far (not a bug) and the camera-zoom remediation.
- `doc/rendering/aerial-perspective.md` — the realistic blue-shift distance
  tint that replaces the flat LOD fog (`.topohorizon aerial`).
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
