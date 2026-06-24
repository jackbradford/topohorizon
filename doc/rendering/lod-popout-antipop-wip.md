# LOD pop-out (sky/void holes on movement) — RESOLVED

**Status:** RESOLVED 2026-06-24. **Scope:** client-only (`ClipmapLodRenderer`).

## Resolution — node-store cache thrash (NOT any of the theories below)

The holes are **sky/void** (terrain gone, see-through), not the band-flicker first
assumed. Root cause: `LodClientStoreRegions` capped both stores at **24 regions**
(256 nodes each), but the full 8-level clipmap disc working set is **~31 regions**
(measured: renderer `nodeCache` ~8k nodes ÷ 256). Working set > cache → the LRU
evicted still-desired regions and reloaded them every frame → the load backlog
pinned at ~4800 forever, so visible tiles' nodes never went resident → void holes
on movement. The old "active ring needs only a few regions" assumption was wrong;
24 was a RAM optimisation that starved coverage.

**Fix:** raise `LodClientStoreRegions` (HorizonConfig.cs). 24→64 = load 4830→966,
on-screen `gaps` 24→4, thrash gone (`store=done` stops climbing at rest). 64→96
(~5.3 GB) to clear the residual (64 stayed pinned 64/64 with load~966). Tunable;
watch `store=res/cap` in `.clipstat`.

**Residual, deliberately not fixed (user: "not important"):** fast flight
(Movespeed 3-4) into never-visited terrain still gaps ~20 — that's load THROUGHPUT
(single loader thread, 8 MB regions), not cache size. Future fix: parallelize
`LodNodeStore.WorkerLoop` + near-first load priority.

**Diagnostic tooling added (kept):** chat-mirror → `Logs/topohorizon-chat.log`
(engine never logs command output); `.topohorizon trace [on|off]` → one clipstat
line/frame in `Logs/topohorizon-trace.log`; `.clipstat` gained `gaps=N(off=M)`
(frustum-aware visible holes), `pending=P(nodata/load/mesh/cap)`, `store=res/cap done=N`.

---
_Original investigation notes below are superseded — every theory here was wrong._

**Status (historical):** UNRESOLVED. Two fixes shipped, neither helped.
**Date:** 2026-06-23. **Scope:** client-only (`ClipmapLodRenderer`).

---

## The symptom

Rectangular LOD areas **pop out of existence when the player MOVES**, then reappear
after a few frames. Does **not** happen while stationary, **even when rotating** the
camera. Reference screenshots: `/tmp/scr-20260622-007.png`, `/tmp/scr-20260622-008.png`
(red-outlined mid-distance bands; 008 shows a band of fragmented tile pieces with gaps
between the present ones — looks like tiles streaming in).

The rotation-invariance is the key clue: the cause is keyed off the camera **position
(translation)**, not orientation.

## Investigation so far

### Original theory (turned out WRONG / insufficient): eager-evict vs async-rebuild
The clipmap plan is a pure function of the camera **chunk** `(pcx,pcz)`
(`LodClipmapPlan.Compute`). On movement the seam-anchored rings re-snap; tiles that
change level/tile-key were `DeleteMesh`'d synchronously while their replacements stream
in asynchronously (load → worker mesh → stitch → upload, over several frames) → transient
hole. Rotation leaves the plan unchanged (only frustum cull toggles already-built tiles),
explaining why rotation is clean.

### Fix (A) — always-resident coarse base layer. SHIPPED, default **OFF**.
Coarsest level fills the whole disc (inner hole pulled to seam in `Compute` via a
`baseFillLevel` param) so a coarse floor shows through gaps; finer rings win via a
constant-NDC `lodDepthPush` pushback. **Regressed perf badly** when first shipped default-on
(whole-disc overdraw + main-thread tile-upload starvation on a 48km world) — BUT that
perf regression turned out to be partly the user's own config; the base layer itself is
the wrong shape (no cheap "cover the whole world always"). Left as an inert opt-in.
Knobs: `LodBaseLayer`(false), `LodBaseLevel`(-1=coarsest), `LodBaseDepthPush`(0.001);
cmd `.topohorizon base [on|off|level N|push V]`.

### Fix (B) — ready-gated tile retirement. SHIPPED, default **ON**.
Eviction no longer deletes a tile leaving `desired`; it moves it to a `retired` dict and
keeps it drawn (pushed behind active tiles by `RetiredDepthPush=0.0008` NDC) until
`ReplacementReady` (every desired tile overlapping its AABB, minus near-disc-culled ones,
is present in `tiles`) or a TTL (`LodAntiPopRetireFrames`=90f) trips; cap `RetiredCap=96`
force-drops oldest. Bounded to boundary tiles in transit → ~baseline cost.
Knobs: `LodAntiPop`(true), `LodAntiPopRetireFrames`(90); cmd `.topohorizon antipop
[on|off|ttl N]`. `clipstat` shows `antipop=retained=.. drawn=.. ttl=..`.

### RESULT (2026-06-23): with **both A and B ON, the pop-out is UNCHANGED.**
This falsifies the eviction/rebuild theory. Both fixes target that path; if neither
changes anything, the popping tiles are not going through eviction/rebuild.

## Current leading hypothesis: per-tile near-disc cull (or a shared cull/discard)

The cause must be something **every layer shares**, because the always-present coarse
base AND the retained old tile both fail to fill the gap. The shared mechanism is the
**per-tile near-disc cull** `TileInsideNearDisc(...)` (and/or the shader's `vXZDist`-based
fragment discards). It fits all three clues:
- **per-tile → rectangular** (culls whole tiles),
- **camera-XZ-centered → translation-triggered, rotation-invariant** (frustum cull, by
  contrast, also changes with rotation, and frustum-culled tiles are off-screen so you'd
  never see them vanish),
- **applied identically to active, base, AND retired tiles** → explains why A and B did nothing.

`TileInsideNearDisc` culls a tile only when its FARTHEST corner is within `nearCutoff`
(≈ `ResolveViewDist()` = `LastApprovedViewDistance`), i.e. the tile is wholly inside the
real-chunk disc — on the assumption real chunks cover it. If real chunks DON'T actually
cover it at that moment (loading race while moving, or the cutoff overshooting the real
edge), the LOD is culled with nothing behind it → void → "pop out" until it resolves.
See also `doc/rendering/lod-appearance-gaps.md`, `doc/rendering/seam-and-water-resolution.md`.

Ruled out: pure frustum cull (changes with rotation too); in-place re-stitch (keeps the
old `Ref` until ready — verified no gap); plan re-snap eviction (B retains those and it
didn't help).

## NEXT STEPS — diagnostic data needed (before any more code)

1. **`.clipstat` captured the instant a rectangle is popped out** — want `drawn / culled /
   pending / retained`. If `culled` is implicated and `pending/retained` are not → confirms
   the cull hypothesis over the rebuild one.
2. **Localize the pops:** near you (just past the real-terrain edge / the seam) vs far at
   the horizon? Behind a popped rectangle: sky/void, lower/coarser terrain, or real terrain?
3. **`.topohorizon antipop off` A/B:** worse, or no difference? (No difference ⇒ confirmed
   not the eviction path.)
4. Client logs: `ClipmapLodRenderer registered … maxLevel … ringWidth` line; any
   `retained-tile cap hit` notice; GC/heap pressure.

If the cull hypothesis holds, the likely fix is on the seam/near-disc side (match the
near-disc cull to the ACTUAL real-chunk coverage, or stop culling LOD where real chunks
aren't actually present), NOT more tile-lifecycle work. Consider adding a live toggle to
disable the near-disc tile cull purely as a confirmation test.

## Code state (uncommitted, on `master`)

Modified (all client-side): `topo-horizon/src/ClipmapLodRenderer.cs` (base fill draw +
pushback; retired dict + `CollectRetired`/`ReplacementReady`/`DrawRetiredTiles`),
`LodClipmapPlan.cs` (`baseFillLevel` param on `Compute`), `HorizonConfig.cs` (5 new knobs),
`HorizonMod.cs` (`base` + `antipop` subcommands). NOT committed. Build is clean.

## Build & deploy (client-side; restart client)

```
cd topo-horizon && /home/dev/.dotnet/dotnet build TopoHorizon.csproj -c Release -nologo
# -> bin/Release/TopoHorizon_v0.1.0-dev.zip  (also staged to /tmp by the session)
```
Deploy: copy the zip into the client Mods dir, **clear `Cache/unpack/TopoHorizon*`**,
restart the client. Defaults now in effect: base OFF, antipop ON.

## Live commands (no restart)

`.clipstat` · `.topohorizon antipop [on|off|ttl N]` · `.topohorizon base [on|off|level N|push V]`

## Related

`memory/project_topo_horizon_anti_pop.md`, `doc/rendering/lod-appearance-gaps.md`,
`doc/rendering/seam-and-water-resolution.md`, `doc/planning.clipmap-horizon.md`,
`doc/rendering/clipmap-renderer-p4c.md`.
