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
check on the caller's chunk. Reports four lines:

```
[M2.5a] column store: N chunks total (R chunks / M regions resident).
[M2.5b] coarse cache: C entries; pending extracts: E.
[M2.5b] region worker: Q queued; loads Xl/Yl; puts Xp/Yp.
chunk (cx,cz) is stored. grid: detail 0, K cols, S segs. serialize round-trip OK.
```

- **column store** — `N` is the in-memory presence index of every stored
  chunk key (cheap, no disk). `R/M` is the currently-resident set, bounded
  by `MaxResidentRegions = 256` (see `LodColumnStore.cs`).
- **coarse cache** — `C` is the count of downsampled (detail-N) grids
  cached for repeat sends. Bounded at 4096 entries; LRU evicts cold.
  `E` is the number of off-thread extracts in flight (worker queue depth
  on the extract path); should sit at 0-1 in steady state.
- **region worker** — single thread that handles both region loads (from
  PushColumns misses) and region puts (from off-thread extract writebacks).
  `Q` is the current work-queue depth (sum of pending loads + pending
  puts). `Xl/Yl` = completed loads / total scheduled loads.
  `Xp/Yp` = completed puts / total scheduled puts. Catching-up state
  shows `Xl < Yl` or `Xp < Yp` briefly; healthy state shows them in
  step (gap ≤ ~10).
- **chunk** — whether the caller's chunk is in the resident store. If
  not, it's extracted live for the round-trip check.
- **serialize round-trip** — `OK` confirms the chunk's grid can be
  serialized to wire/disk format and back without data loss.

Used during M2.5a-i in-game validation; still the canonical "is the
column store healthy?" smoke test.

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
- `nearCutoff` in blocks (= `viewDist + 16`).
- Client column store size, meshed count, dirty (received-but-not-meshed) count.
- Distance-band histogram of stored chunks by chunk-Chebyshev distance:
  `0`, `1`, `2`, `3`, `4-7`, `8-15`, `16-31`, `32+`.
- The 8 nearest stored chunks with their chunk coords, cheb distance, exact
  nearest-face-from-camera block distance, mesh state (`meshed=Y/n` + detail
  level), and would-be-culled flag (`cull=Y/n`).

The `cull` column matches the renderer's runtime decision exactly (same
`TileInsideNearDisc` logic, recomputed each call), so it's the authoritative
answer to "is this chunk being drawn?".

The distance-band histogram + nearest-chunks list was the single most useful
diagnostic during the M2.5a-ii debug iteration — see
`doc/lessons-m2.5a-ii.md` for the bug-by-bug log.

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
