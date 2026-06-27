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
- **Topo Horizon v1 scope** — dual mode: `clipmap` (single-box premium) +
  `voxel` (streamed multiplayer). See `topohorizon/readiness-and-blockers.md`.
- **Topo Horizon de-portland** — auto-derive `Name`/extent from the world at
  runtime (small code task), not hardcoded portland2 defaults.

## Remaining before first upload

**Topographer** (see `topographer/`): bump off `-dev` to a real version + strip
pdb (`packaging-todo.md`); verify the build against the published IWRW dev.7 DLL
and lock the modinfo dep pin (`iwrw-dependency.md`); optional small demo `.bin`.

**Topo Horizon** (see `topohorizon/`): auto-derive config (de-portland); set the
canonical `DataSource` default + fix its doc comment; `requiredOnServer → true` +
generalize the description + reconcile version; verify the voxel streaming path on
a real dedicated server; mod icon + screenshots.

## The one gated, outward-facing step

Creating and pushing the public GitHub repos, and creating the mod-DB pages, are
the only irreversible/outward actions. They stay **gated on explicit user
go-ahead** — everything above is staged locally until then. Suggested order:
Topographer leads (it's closest), Topo Horizon follows once its short task list
lands, ideally close enough to cross-link on launch.
