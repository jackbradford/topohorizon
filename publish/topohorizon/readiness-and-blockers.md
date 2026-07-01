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

**Lean: clipmap-only for v1**, since the headline use case is curated real-world
maps. Keep voxel only if zero-setup live MP is a v1 must-have. (Decision: USER.)

**Default `DataSource`:** clipmap-only ⇒ default `clipmap`. If both ship, the old
"default voxel so a fresh install renders without an admin build" reasoning still
applies to the no-curation case. Resolve with the mode decision above.

## Remaining v1 tasks (the real gating list)

1. **De-specialize the config — auto-derive from the world (code).** Decided
   approach: resolve `Name` (heightmap basename) and `LodWorldExtent` from the
   loaded world at runtime instead of hardcoding portland2. The server already
   knows the heightmap + its bounds (from the Topo heightmap meta); push them to
   the client on connect. Graceful fallback for a non-Topo / unbounded world: no
   heightmap → empty `Name`, `LodWorldEdge` off (no world box). Removes the three
   baked-in portland2 values (`Name="portland"`, `LodWorldExtent={487424,…}`, the
   dev-mount `LodClipmapNodesPath` example).

2. **Set the canonical default `DataSource`** (see above; lean `voxel`) and fix the
   `DataSource` XML-doc/JSON comment, which currently lists only `dem|summaries|
   voxel` and omits `clipmap`. Document all four; mark `dem` as a legacy prototype.

3. **modinfo: `requiredOnServer` → true.** It's `false` today, but *every* mode
   needs the mod running server-side — clipmap's pyramid is built by server admin
   commands, and voxel/summaries stream from the server. v1 requires it on both
   sides. Also generalize the stale `description` ("…for Topo heightmaps" → a
   world-agnostic one) and reconcile the version (see `packaging-todo.md`).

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

4b. **Operationalize out-of-band base distribution (clipmap MP).** Package the base
   pyramid (`columns/` + `nodes/` + `clipmap-manifest.bin`) and host it (web/FTP);
   document the client drop-in location (`<dataPath>/topo-horizon/<saveId>/`). Base
   epoch bumps on `/topohorizon buildpyramid` so clients know to re-download. New
   work surfaced by M4; only needed if clipmap MP ships.

5. **Onboarding docs** — write the two paths plainly in the README: SP = build the
   pyramid once (`/topohorizon fillbase` + `/topohorizon buildpyramid`), then
   clipmap; server = install + voxel, horizon fills in live.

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
- **Harmony `ClientLapsePatch`** — NOT part of the LOD quality story; an opt-in,
  **off-by-default** client climate-visuals correction for pairing with a
  custom-lapse worldgen (Topographer). Don't frame it as required.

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
