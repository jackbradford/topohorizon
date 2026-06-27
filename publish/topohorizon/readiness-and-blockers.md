# Topo Horizon — publish readiness & v1 plan

**Status: decisions resolved; v1 is a scoped, releasable target.** The repo
carve-out is mechanically trivial (standalone csproj — see `standalone-repo.md`).
The work that remains before the first upload is a short, concrete list of
de-specialization + verification tasks, below. This supersedes the earlier
"materially less publish-ready" framing — the open product questions it raised are
now decided.

## v1 scope (decided)

**Two supported modes, picked by deployment:**

| | **Single-player / single-box** | **Dedicated server (multiplayer)** |
|---|---|---|
| Mode | `DataSource="clipmap"` (premium) | `DataSource="voxel"` (streamed) |
| Quality | Full 8-level pyramid, finest horizon | Coarser, server-streamed LOD |
| Data path | Client reads the node pyramid off disk | Server streams LOD to clients (P5 ring-peek) |
| Onboarding | Build the pyramid once (admin commands) | Live — fills in as players explore; no offline build |

This is the honest shape of the current code: clipmap reads pyramid files directly
off disk (single-box only, P4b network streaming for clipmap is NOT wired), while
the older voxel/summaries path genuinely streams over the network and works on a
real dedicated server — at lower fidelity. v1 ships both and documents which to use.
(Decision recorded 2026-06: "also support MP via the streamed mode," rather than
shipping singleplayer-only or deferring for P4b.)

Implication for the default: a fresh install should render *something* without a
multi-hour admin build, so **default `DataSource="voxel"`** (live, works SP+MP) and
document **clipmap** as the premium single-box upgrade. (Confirm — the alternative
is to default clipmap and require the offline build up front.)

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

4. **Verify the streamed (voxel) path end-to-end on a real dedicated server.** The
   multiplayer claim is new to v1's promise; confirm a remote client gets a horizon
   over the network (the live ring-peek streams + renders) before the README says
   so. This is the one item that validates the MP half of the scope.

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
tasks 1–4 land (none is large). They cross-sell — Topo Horizon's headline use case
is *"see the horizon of your Topographer world,"* so launching them as a pair (with
the SP clipmap showcase + a Topographer map) is the strongest first impression.
