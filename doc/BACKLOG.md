# Backlog

Known issues and deferred work, newest-noticed first. Each item: symptom →
evidence → cause → impact → fix idea. Not blocking; triage as capacity allows.

---

## 1. Server tick stall on autosave — RESOLVED (R39+R40+R41); write-amplification follow-on

**RESOLVED (R41, measured):** the tick freeze is gone. The clipmap autosave flush now
runs **off-thread and off-lock** (`FlushDirtyOffLock` snapshots dirty regions under the
lock, writes outside it), with a synchronous `Dispose()` flush on shutdown for
persistence. Measured on portland2 (building in several spots): the edit-following
autosave still *wrote* `col=826 node=7233 manifest=1` (8060 ms) — but **off the main
thread, so ZERO `Server overloaded` warnings** (was "a tick took 10445ms"). Idle
autosaves are now ~0 ms (`present.idx` rewrite skipped unless presence changed).

**Remaining (non-blocking) follow-on — write amplification:** a building session still
does ~8 s of *background* disk writes because a 1-node change rewrites its whole ~7.6 MB
node region at each changed level (Optimal-Deflate). No longer user-visible (off the
tick), but it's disk/CPU churn that could matter on a busy multi-editor server (background
saves piling up, disk saturation). Lower-priority options if it ever bites: finer-grained
node persistence, per-region dirty-node sub-writes, or a faster compression level for live
saves. Below the earlier updates for history.

### History (R39/R40 updates)
Earlier heading was: "Server tick stall (~14 s) on autosave".

**Update (R39, measured):** the dead-weight half is fixed and confirmed — `drain /
summary / coarse = 0`, and a **no-edit autosave is now ~110 ms** (just
`columnStore.SaveAll`, dominated by the ~19 MB `present.idx` rewrite). BUT an
autosave *following edits* still stalls ~13 s, and the per-step timing pinpoints it:
`world save (clipmap): 13039ms total | col=948 node=12090`. The residual is
**`nodeStore.SaveAll` (~12 s)** — the LIVE node-pyramid persist (cannot be gated;
edits must persist), run **synchronously on the main tick**. Each edit dirties a node
region at all 8 levels and `SaveAll` rewrites the *whole 256-node region per level*
(write amplification: a 1-node edit → 8 full-region rewrites), plus the 19 MB
`present.idx` every save. Fix options: (a) off-thread the autosave flush — needs a
**synchronous flush on server shutdown** so server-side edits aren't lost on `/stop`;
(b) cut write amplification (smaller node regions, or don't re-fold+rewrite the huge
high-level node regions on every edit); (c) skip the `present.idx` rewrite when
unchanged.

**Update (R40 change-detection, measured):** `RefoldAncestors` now compares each
re-folded ancestor to the stored node and stops at the first unchanged level (a block
edit is sub-pixel at coarse levels), and the server stamps/broadcasts only the changed
levels. Confirmed working — per-edit deltas dropped from **9 grids → 2–4**, idle/no-edit
autosaves are **~100 ms** (`node=0`). BUT a *building session across several spots* still
stalled one autosave: `world save (clipmap): 10176ms total | col=921 node=9254`. The
residual is real (not waste): each edited spot legitimately dirties its level-1/2/3 node
regions, and the building touched ~15 of them — each ~7.6 MB (25 GB nodes / 3291 files),
rewritten **whole** and **synchronously** with Optimal-Deflate. Change-detection can't
shrink genuinely-changed regions, so this confirms the **off-thread (+ off-lock +
synchronous-on-shutdown) flush is the required next layer** to keep the writes off the
main tick. (Deeper follow-on if even background churn matters: cut the whole-region
write amplification — a 1-node change rewrites a 7.6 MB region.) Original diagnosis
follows.



- **Symptom:** periodic multi-second server freeze affecting all connected clients,
  on autosaves (worst on reconnect / resume-from-pause autosaves).
- **Evidence:** `[Server Warning] Server overloaded. A tick took 14242ms`. Timestamps
  place the ~14 s **between `Autosaving… Notifying mods` and TopoHorizon's save log**;
  the vanilla DB save (`Mods and systems notified, now saving` → `World saved!`) is
  **<1 s and offthread**.
- **Cause (corrected — earlier "vanilla DB writes" diagnosis was WRONG):** the stall
  is the **mod save-notify phase = TopoHorizon's `OnGameWorldSave`** (Topo and IWRW
  have no `GameWorldSave` hook — TopoHorizon is the only one). In **clipmap mode** that
  handler ran the legacy **summary store + coarse cache + `DrainDirty`** path, which
  the clipmap renderer never uses; `DrainDirty` recomputes summaries by reading chunks,
  which is slow precisely when chunks are mid-load on a reconnect.
- **Fix (R39):** in clipmap mode, `OnGameWorldSave` now skips `DrainDirty` +
  `store.Save` + `coarseCache.SaveAll` (keeps only `columnStore.SaveAll` +
  `nodeStore.SaveAll` + `manifest.Save`); `OnChunkDirty`/`OnChunkColumnLoaded` no longer
  feed the unused `dirtyColumns`; and the ~2.3 M-summary store is no longer loaded at
  startup. Per-step save timing is logged (`world save (clipmap): Nms total | drain=…
  summary=… col=… coarse=… node=…`) to confirm.
- **Confirm:** read a `world save (clipmap)` timing line after a reconnect-autosave;
  total should be small (drain/summary/coarse = 0). If a residual stall remains, the
  timing pinpoints which store's `SaveAll` (col/node) — those are live for clipmap and
  would need off-thread/async saving (a deeper store change).
- **Note:** portland2's 93 GB savegame DB write is genuinely offthread (`Offthread save
  of N chunks done`) and was NOT the stall.

## 2. Heightmap loader rejects format v3 (IWRWTopo worldgen)

- **Symptom:** server logs two errors on load.
- **Evidence:** `[Server Error] [IWRWTopo] Failed to load heightmap 'portland2':
  …/Heightmaps/portland2.bin: format version 3 not supported (expected 2). Re-run
  pipeline/build_heightmap.py to regenerate.`
- **Cause:** `pipeline/build_heightmap.py` now emits heightmap format **v3**, but
  the in-game IWRWTopo worldgen loader still expects **v2**. (This is the worldgen
  heightmap path — a sibling of TopoHorizon, not the clipmap LOD; TopoHorizon's own
  DEM loader is a separate code path.)
- **Impact:** harmless for the already-pregenerated, bounded portland2 world (no new
  terrain is generated). Would produce broken/flat terrain if chunks generate past
  the pregen edge.
- **Fix idea:** bump the IWRWTopo heightmap loader to read v3 (preferred — keep the
  newer format), or regenerate the `.bin` as v2. Confirm the format-version contract
  between `build_heightmap.py` and the loader.

## 3. VTML parse errors from `.topohorizon` command strings (client, cosmetic) — RESOLVED (2026-07-01)

**RESOLVED:** removed all `<`/`>` from chat-facing command strings — the fix the
original entry proposed. The high-frequency offenders were command **result**
strings (shown in chat on every run, e.g. `SnowStatus()`'s usage-hint suffix
`(snow <on|off|auto|strength …>)` and the `->`/`>=`/`<->` in the seam/flatten/trace
status lines in `ClipmapLodRenderer.cs`); the rest were `WithDescription` strings in
`HorizonMod.cs` (shown only on `/help`). Placeholders became `[level]`/`[blocks]`
etc. and operators were reworded (`->`→`to`, `>=`→`or coarser`, `<->`→`/`). Verified:
no VTML errors after `.topohorizon snow on/off`. NOTE: `Logger.Notification` lines
(e.g. `clipmap store -> …`) and GLSL shader source are log/shader-only, never
VTML-parsed, so their `<`/`>`/`->` were left alone. Original entry below.

- **Symptom:** ~24 `[Error]` lines in the client log per session; no functional
  effect.
- **Evidence:** `Found closing tag <font> … but <on|off|auto|strength> should be
  closed first` and `Found closing tag char > but no tag was opened`.
- **Cause:** command descriptions / auto-generated usage hints in the
  `.topohorizon` command tree contain `<` and `>` (e.g. the snow subcommand usage
  `<on|off|auto|strength>`, `level >= <level>`), which VS's VTML chat renderer tries
  to parse as markup. Pre-existing; not introduced by the M4 work.
- **Impact:** log noise only; the commands work.
- **Fix idea:** escape `<`/`>` (`&lt;`/`&gt;`) or drop the angle brackets in the
  affected `WithDescription(...)` strings in `HorizonMod.cs`.

## 4. Internal dev jargon in client/server logs (cosmetic, publish polish)

- **Symptom:** `[TopoHorizon]` log lines carry internal milestone/revision markers
  and dev shorthand that mean nothing to a player reading their log.
- **Evidence:** client startup logs `[TopoHorizon] client build R41 (M4: off-thread
  off-lock autosave flush + synchronous shutdown flush — node-region writes no longer
  freeze the server tick; server-side, client unchanged from R38)`; other
  Notification lines / command text reference `M2.5a-ii`, `M2.7`, `M3/P4c`, `R34`,
  `P5b`, etc.
- **Impact:** cosmetic only; no functional effect. But it reads as unpolished in a
  published mod's log.
- **Fix idea:** trim the startup build line to something user-facing (e.g.
  `Topo Horizon 0.1.0`), and sweep the `[TopoHorizon]` `Logger.Notification`/command
  strings for internal revision/milestone tags, rewording to plain terms or dropping
  them. Leave in-code comments alone — those references are useful to developers.
