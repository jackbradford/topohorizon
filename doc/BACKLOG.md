# Backlog

Known issues and deferred work, newest-noticed first. Each item: symptom →
evidence → cause → impact → fix idea. Not blocking; triage as capacity allows.

---

## 1. Server tick stall (~13 s) on autosave — portland2

- **Symptom:** periodic multi-second server freeze affecting all connected clients.
- **Evidence:** `[Server Warning] Server overloaded. A tick took 12894ms to complete.`
  (2026-06-28 23:27:07), bracketed by save events — `Saved map regions… Saved map
  chunks… World saved!… Offthread save of 383 chunks done`.
- **Cause:** the main-thread portion of the autosave writing the ~93 GB portland2
  savegame DB. This is the known DB-persistence bottleneck for a world this size
  (see `project_portland2` notes — pregen was DB-persistence-bound). NOT caused by
  the LOD delta-sync work (the M4 `manifest.Save()` writes ~hundreds of tiny
  entries; the cost is vanilla map-region/chunk DB writes).
- **Impact:** a recurring several-second hitch for everyone on each autosave.
  Tolerable for dev, poor for real multiplayer.
- **Fix ideas:** lengthen the autosave interval; push more of the save off-thread;
  shrink the savegame (prune/compact); or accept it as a property of a world this
  large. Investigate whether VS exposes async map-region saving.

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

## 3. VTML parse errors from `.topohorizon` command descriptions (client, cosmetic)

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
