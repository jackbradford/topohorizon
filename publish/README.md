# Publishing — release plan (Topographer + Topo Horizon)

This folder holds the plan to ship the **first live versions** of the two mods
developed in this monorepo, to **mods.vintagestory.at** with source on standalone
public GitHub repos. The monorepo itself stays private (it holds vendored IWRW
source, world data, and internal planning); each mod is mirrored out to its own
clean repo via an export script.

| | **[Topographer](topographer/)** | **[Topo Horizon](topohorizon/)** |
|---|---|---|
| What | Builds VS worlds from real-world elevation data | Renders a distant LOD horizon past the chunk view distance |
| modid | `topographer` | `topohorizon` |
| Side | Server | Universal (required on both sides — v1) |
| Dependency | IWRW core (add-on; declared dep) | none (standalone) |
| Repo content | `topo/` + `pipeline/` | `topo-horizon/` |
| csproj carve-out | ProjectReference → `$(IWRW_CORE)` DLL HintPath | **none** — already builds on `$(VINTAGE_STORY)` |
| Readiness | Close; packaging + IWRW pin | Short de-specialization + verify list |

The two **cross-sell**: Topo Horizon's headline use case is *"see the horizon of
your Topographer world."* Launching them as a pair — with a single-box clipmap
horizon over a Topographer real-world map as the screenshot — is the strongest
first impression.

## Shared workflow (both mods)

1. **Maintained mirror, not a fork.** The monorepo is the source of truth. Each
   mod has an `export-*.sh` that rsyncs its shared content into the public repo;
   public-only files (root README/LICENSE/.gitignore) live in the target repo.
2. **Build → zip via the csproj `Package` target.** Set the env vars, `dotnet
   build -c Release`, get an installable `.zip`.
3. **Upload the `.zip` as a Release** on the mod page; the DB reads modid +
   version + deps from `modinfo.json`. Tag game versions (1.21.x). MIT license.

## Decisions locked

- **Both ship.** First live versions of each. (User, 2026-06.)
- **License** — MIT (code) for both; Topographer notes upstream *data* licenses
  (Copernicus/USGS/DOGAMI/OSM) in its README, Topo Horizon ships no data.
- **modids** — `topographer`, `topohorizon` (permanent once worlds use them).
- **Topo Horizon v1 scope** — **clipmap-only** (USER, 2026-06-30). Clipmap now
  serves SP *and* MP at full fidelity (M4 base + delta sync), so the streamed
  `voxel` mode is dropped from v1 (stays in-tree, unsupported). Default
  `DataSource=clipmap`. See `topohorizon/readiness-and-blockers.md`.
- **Release version** — **0.1.0** for both mods (USER, 2026-06-30): first public
  release, drops `-dev`, leaves 1.0 headroom while VS/IWRW compat evolves.
- **Topo Horizon de-portland** — DONE + live-verified: all portland2 config
  bake-ins removed. Sea level auto-derives from the world (`capi.World.SeaLevel`);
  the world-edge box is an admin-set `lodWorldExtent` in the *server* config, pushed
  to clients via the handshake (column auto-derive was tried but overshot the terrain
  edge → phantom cliffs; see `topohorizon/readiness-and-blockers.md` task 1).

## Remaining before first upload

**Topographer** (see `topographer/`): version bumped to `0.1.0` + pdb/deps stripped
(DONE); **still open** — (a) verify the build against the published IWRW dev.7 DLL
then lock the modinfo dep pin (blocked: need the dev.7 DLL / `IWRW_CORE`), and
(b) the **modid decision** — the file still says `topo`/`Topo` while every plan doc
says `topographer` (permanent, and the pregenerated portland2 world binds to it);
optional small demo `.bin`. See `iwrw-dependency.md`.

**Topo Horizon** (see `topohorizon/`): de-portland auto-derive, `DataSource=clipmap`
default + doc, `requiredOnServer→true` + description + version `0.1.0` + pdb/deps
strip, onboarding README + base-hosting doc — **all DONE (2026-06-30)**; build clean.
**Remaining**: in-game verify the de-specialized config/auto-derive on the §14 rig;
mod icon + screenshots. (Voxel dedicated-server verify is dropped — clipmap-only v1.)

## The one gated, outward-facing step

Creating and pushing the public GitHub repos, and creating the mod-DB pages, are
the only irreversible/outward actions. They stay **gated on explicit user
go-ahead** — everything above is staged locally until then. Suggested order:
Topographer leads (it's closest), Topo Horizon follows once its short task list
lands, ideally close enough to cross-link on launch.
