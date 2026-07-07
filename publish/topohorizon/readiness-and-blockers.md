# Topo Horizon — publish readiness & v1 plan

**Status: decisions resolved; v1 is a scoped, releasable target.** The repo
carve-out is mechanically trivial (standalone csproj — see `standalone-repo.md`).
The work that remains before the first upload is a short, concrete list of
de-specialization + verification tasks, below. This supersedes the earlier
"materially less publish-ready" framing — the open product questions it raised are
now decided.

## v1 scope — UPDATED 2026-06-29 (M4 landed)

**Status change:** the earlier framing here — "clipmap is single-box only; use the
voxel stream for multiplayer" — is now **OUTDATED**. **M4 (LOD distribution + delta
sync) wired the clipmap network path** that the old plan called the unbuilt "P4b."
Clients now obtain the base pyramid **out-of-band** (download once), and the server
ships only **changed grids** thereafter (handshake on join → connect-time catch-up →
real-time edit deltas; ReadOnly co-located fast-path for single-player / same-box).
See `../../doc/planning.lod-distribution-sync.md`. Net: **clipmap now works for both
single-player AND remote multiplayer at full pyramid fidelity.** Live-validated
2026-06-30 on portland2, incl. the true remote data path (own dataPath,
`ReadOnly=false`, out-of-band base, deltas applied+persisted, reconnect catch-up) and
live terraforming reflected in the far LOD with no lag or server tick stall — see
task 4 and `../../doc/planning.lod-distribution-sync.md` §10/§14.

**Two modes, now overlapping (not SP-vs-MP):**

| | **clipmap** (full-fidelity pyramid) | **voxel** (live-streamed) |
|---|---|---|
| Single-player / single-box | ✅ reads pyramid off disk | ✅ |
| Multiplayer | ✅ out-of-band base + delta sync (M4) | ✅ server streams (P5 ring-peek) |
| Quality | Full 8-level pyramid, finest horizon | Coarser, server-streamed |
| Onboarding | Offline pyramid build (admin) + host the base for download | Live — fills in as players explore; no build |

**The v1 mode choice is now an open product decision** (it used to be forced by the
clipmap-can't-MP limitation, which is gone):

- **Option A — clipmap only.** One mode, one code path, best fidelity for SP *and*
  MP. Cost: an offline pyramid build per world + hosting the (tens-to-hundreds of GB)
  base for out-of-band download. Natural fit for curated Topographer worlds where an
  admin builds + hosts once — which is the headline cross-sell use case.
- **Option B — keep both.** clipmap for curated/premium; voxel as the zero-setup
  fallback that renders live with no build or download. More surface area, and the
  voxel/summaries streaming path to keep maintained + verified.

**DECIDED (USER, 2026-06-30): clipmap-only for v1.** One code path, best fidelity
for SP + MP; the headline use case is curated real-world maps where an admin builds
+ hosts once. Voxel stays in-tree but is undocumented/unverified for v1. Release
version **0.1.0** for both mods (drops `-dev`; leaves 1.0 headroom while VS/IWRW
compat evolves).

**Default `DataSource`: `clipmap`** (follows from clipmap-only). Set in both the
C# default (`HorizonConfig.DataSource`) and the shipped `topohorizon.json`.

## Remaining v1 tasks (the real gating list)

1. **✅ DONE + LIVE-VERIFIED (2026-06-30). De-specialize the config.** All three
   portland2 bake-ins removed: `Name` → `""` (legacy `dem` path only), `LodWorldExtent`
   → `null`, `LodClipmapNodesPath` doc-comment dev-mount example generalized. Two
   things now come from the world/server instead of hardcoded defaults:
   - **Sea level** falls back through `capi.World.SeaLevel` (new `SeaLevelBlock`
     helper) instead of a hardcoded 110 — genuinely auto-derived, no config.
   - **World-edge box** is now an explicit `lodWorldExtent` in the **SERVER config**,
     pushed to every client via a new `WorldExtent[4]` field on `LodClipmapHandshake`
     (client applies it via `ClipmapLodRenderer.SetWorldExtent`; a `hasWorldExtent`
     gate keeps the fade inert until a box arrives). **NOTE — design changed during
     live testing:** the first cut auto-derived the box from the populated column
     bounds, but the built pyramid includes a flat sea ring *past* the heightmap edge,
     so the bounds overshoot the terrain and the fade sat beyond the coastline wall
     (phantom cliffs returned). The true terrain box isn't cleanly derivable
     (heightmap `.meta.json` stores origin (0,0); the effective origin lives in Topo's
     config, invisible cross-mod). So the box is admin-set server-side (still
     de-specialized — no value baked into the shipped mod; ships unset → fade off) and
     pushed to clients. Verified live on portland2: server logs the config box, client
     applies it (`cull box X[488424..535576]…`), cliffs hidden as before.

2. **✅ DONE (2026-06-30). Canonical default `DataSource` = `clipmap`** (C# default
   + shipped `topohorizon.json`). The `DataSource` XML-doc now documents all four
   sources (clipmap default, voxel, summaries, `dem` marked legacy). The bundled
   `topohorizon.json` was rewritten clipmap-focused: `dataSource:"clipmap"`, no
   name/origin/sea-level bake-ins, voxel/summaries server-streaming keys dropped,
   auto-derive noted.

3. **✅ DONE (2026-06-30). modinfo/csproj packaging.** `requiredOnServer` → `true`;
   `description` generalized to a world-agnostic one; version reconciled to `0.1.0`
   (modinfo + csproj); `.pdb` + `.deps.json` stripped (`DebugType=none`,
   `GenerateDependencyFile=false`). Release zip verified: `TopoHorizon.dll` +
   `modinfo.json` + `assets/topohorizon/config/topohorizon.json` only.

4. **✅ VALIDATED (2026-06-30).** The clipmap remote-MP data path works end-to-end on
   portland2: a separate client dataPath with NO `LodClipmapNodesPath` override
   resolved its own dir (`readOnly=False`), matched the base epoch, connect-synced,
   rendered the far LOD from its own copied base, and applied+**persisted** live edits
   (reconnect pulled only the watermark delta). Also fixed along the way: an ambient-
   ChunkDirty delta flood, a per-edit client re-mesh freeze, and the server autosave
   tick stall (now off-thread; zero `Server overloaded`). Rig + method in
   `../../doc/planning.lod-distribution-sync.md` §14; the autosave saga in
   `../../doc/BACKLOG.md` #1. Remaining: item 4b (host the base for download); and if
   v1 keeps voxel, verify the voxel stream on a dedicated server too. Original
   description follows.

   Caveat that bites here: testing so far used the co-located `ReadOnly`
   override (`LodClipmapNodesPath` → the server's own pyramid dir), so the client
   read the server's files directly and **never ran the real remote path** — its own
   dataPath, `ReadOnly=false`, base obtained out-of-band, deltas persisted locally,
   base-epoch reconciliation. A live dedicated server alone does NOT exercise this;
   the override short-circuits it. Validate with a separate client dataPath that
   OMITS `LodClipmapNodesPath`, connecting to the dedicated server (same box is fine
   — the localhost connection still uses the real network channel and the
   non-co-located code path). Confirm: store resolves to the *client's own* dir
   (`readOnly=False`); base-epoch match → connect-time sync; far LOD renders from the
   client's copied base; an edit's delta is applied **and persisted** (log says
   "persisted", not "in-memory"); reconnect pulls only newer deltas. If v1 also keeps
   voxel, verify the voxel stream on a dedicated server too.

4b. **✅ DONE (docs, 2026-06-30). Out-of-band base distribution (clipmap MP).**
   Admin ops written up in `base-hosting.md` (package `columns/`+`nodes/`+
   `clipmap-manifest.bin`, host, client drop-in at
   `<VintagestoryDataPath>/topo-horizon/<saveId>/`, epoch bump on rebuild); the
   player-facing summary is in the public README. Remaining (deferred, §9): an
   in-game fetcher; radius-gated deltas.

5. **✅ DONE (2026-06-30). Onboarding docs** — public README rewritten for
   clipmap-only: build the pyramid once (`/topohorizon fillbase` +
   `/topohorizon buildpyramid`); SP renders off disk; MP downloads the hosted base
   once then edits sync live. Auto-derived world box + sea level noted.

## Compatibility (verified against the code — keep in README)

The invasive techniques are necessary and scoped:
- **Custom mesh rendering** — existential; no engine API renders terrain beyond
  loaded chunks.
- **Chunk-shader patch** (`Chunkopaque`/`Chunkliquid` edge-fade) — the only way to
  a seamless real↔LOD boundary; no game setting exists. Toggleable
  (`LodPatchTerrainEdgeFade`); off = visible seam, still functional.
- **Harmony `VegetationPeekGuard`** — finalizer swallowing ONLY the two vanilla
  worldgen NREs hit during a vegetation peek; enables distant tree silhouettes.
  Always-safe (no-ops in normal gen).
  (The old opt-in `ClientLapsePatch` — a client climate-visuals correction for
  custom-lapse worldgens — has been **removed** (2026-07-06): it wasn't LOD-related,
  and Topographer now owns that concern natively as a Universal mod that syncs its
  climate to the client. Keeping it here risked double-patching the same client
  `Climate.*` methods.)

Risk: the shader patch and Harmony guard target VS internals → a VS update can
require maintenance. Mitigated by defensive wrapping (try/catch, NRE-only
finalizer, toggles) → degrades gracefully rather than crashing. State a
"tested on VS 1.21.x" compatibility line.

## What transfers cleanly from Topographer
- Mirror-repo workflow (`export-topohorizon.sh`), MIT license, mod-DB upload flow,
  packaging fixes. See `../topographer/` and `../README.md`.

## Recommendation
Release both. Topographer is closest, so it can lead; Topo Horizon follows once
tasks 1–5 land (+ 4b if clipmap MP ships) — none is large now that M4 is done. They
cross-sell — Topo Horizon's headline use case is *"see the horizon of your
Topographer world,"* so launching them as a pair (with the clipmap showcase + a
Topographer map) is the strongest first impression. With M4, that showcase can be a
live multiplayer horizon, not just single-box.
