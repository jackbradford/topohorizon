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
| Side | Universal (server-authoritative; client optional for matching climate visuals) | Universal (required on both sides — v1) |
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

**Topographer** (see `topographer/`): `0.1.0` + pdb/deps stripped, `modid = topographer`,
built + pinned against published IWRW **dev.7** (`iwantrealisticworlds` 1.0.0-dev.7) —
all **DONE**. Also gained a configurable **elevation climate model** (2026-07-06):
warm latitude-free base + gentle altitude lapse + seasonal swing, validated in-game.
That made the mod **Universal** (`requiredOnClient=false`, `requiredOnServer=true`) —
the world is server-authoritative, and a client that also installs it gets matching
temperature/foliage instead of VS's steep-lapse cold visuals. The old opt-in
`ClientLapsePatch` in Topo Horizon was **removed** — that concern now lives in
Topographer where it belongs (not LOD-related). The default config now ships an
enabled, documented `climate` block, and `pipeline/examples/portland2/` carries the
showcase world as a build **recipe** (no bundled `.bin` — a 1 m portland2 is ~4.6 GB)
that doubles as the end-to-end "how to build a world" guide. **Still open:** a final
clean in-game verify (incl. a modless client). See `iwrw-dependency.md`.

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
