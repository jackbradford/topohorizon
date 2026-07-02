# Standalone public repo for Topo Horizon

Goal: carve a clean, public code-host repo out of this monorepo containing only
the Topo Horizon mod, so the mod-DB page can link to it for source. Same workflow
as Topographer (`../topographer/standalone-repo.md`) — the monorepo stays the
source of truth, an export script mirrors the shared content into the public repo.
Do NOT make this whole `vs` monorepo public (it holds Topographer, vendored
third-party IWRW source, world data, internal planning docs).

## What's *different* from Topographer (read this first)

1. **No dependency decoupling needed.** Topographer's "one real code change" was
   swapping an IWRW `ProjectReference` for a DLL `HintPath`. **Topo Horizon's
   csproj already references only the game DLLs** (`VintagestoryAPI`,
   `VintagestoryLib`, `protobuf-net`, `0Harmony`) via `$(VINTAGE_STORY)` — it has
   **no** IWRW reference and **no** `topo/` reference. It builds standalone as-is.
   The builder sets a single env var, `$VINTAGE_STORY`, and `dotnet build`.

2. **No pipeline.** Topographer ships a map-builder (`pipeline/`). Topo Horizon is
   a pure rendering/worldgen-LOD mod; the repo is just the one mod folder. It
   *pairs* beautifully with Topographer worlds but bundles nothing from it.

3. **The gating work was product de-specialization, not packaging — now DONE +
   live-verified.** See `readiness-and-blockers.md`. The config no longer bakes in
   portland2: the default `DataSource` is `clipmap`, sea level auto-derives from the
   world, and the world-edge box is an admin-set `lodWorldExtent` in the *server*
   config pushed to clients (no value baked into the shipped mod). v1 is clipmap-only.
   What remains before upload is art (icon + screenshots), not code.

## Proposed layout

```
topohorizon/                      # public repo root (matches modid)
├── README.md                     # adapted from public-repo-template/ (how-it-works + why-invasive)
├── LICENSE                       # MIT (code) — staged in public-repo-template/
├── .gitignore                    # bin/ obj/ *.zip .vs/ *.user *.swp ... (template)
└── topo-horizon/                 # the C# mod (mirrored from this repo's topo-horizon/)
    ├── TopoHorizon.csproj        # unchanged — builds against $(VINTAGE_STORY) only
    ├── modinfo.json              # modid topohorizon (see packaging-todo for the edits)
    ├── src/*.cs
    └── assets/
        └── topohorizon/config/topohorizon.json
```

(Mirror Topographer's shape: the mod lives in its named subfolder; the root holds
the public-only README / LICENSE / .gitignore. A flat root is possible but the
subfolder keeps the export script trivial and parallels the sibling repo.)

## Copy as-is from this monorepo

- `topo-horizon/src/`, `topo-horizon/assets/`, `topo-horizon/modinfo.json`,
  `topo-horizon/TopoHorizon.csproj`.

The export is a straight mirror — no path rewrites, no reference surgery. Custom
GLSL is embedded as ASCII string literals in the C# (no shader asset files to
chase), so `assets/` is just the bundled default config.

## Exclude (do NOT copy)

- `topo/**`, `pipeline/**`, `reference/iwrw/**` — other mods / third-party; ship
  separately or not at all.
- `bin/`, `obj/`, `*.zip` — build artifacts.
- World data (`/mnt/.../portland2`, the on-disk node pyramid) and internal
  planning (`doc/`, `ONBOARDING.md`, memory) — not for publish. In particular the
  dev-only `LodClipmapNodesPath` example points at a dev-box mount; the shipped
  default is `null` and the README documents how a player sets it (or, post
  auto-derive, that they don't have to).

## New files to author for the repo (staged in `public-repo-template/`)

- `README.md` — the how-it-works / why-invasive write-up + compatibility line +
  the **Status** section describing the two v1 modes (see template; update its
  Status to the dual-mode wording, no longer "singleplayer-only / MP in progress").
- `LICENSE` — MIT.
- `.gitignore` — bin/obj/zip/.vs/.idea/*.user/*.swp/OS-junk (already staged).

## Build (document in README)

Builder needs only the game install:

```
VINTAGE_STORY=<game dir> dotnet build topo-horizon/TopoHorizon.csproj -c Release
```

produces `topo-horizon/bin/Release/TopoHorizon_v<version>.zip` (after the
packaging-todo fixes: real version, no pdb). No IWRW, no heightmap, no extra env.

## Open decisions

1. **Repo name** — `topohorizon` to match the modid (or `vs-topohorizon` to
   namespace it as a Vintage Story mod). Suggest `topohorizon`, paralleling the
   Topographer choice.
2. **License** — MIT for the code (staged). Topo Horizon ships no map data, so
   there are no upstream data licenses to carry (unlike Topographer).
3. **modid** — `topohorizon` (display "Topo Horizon"), already set in
   modinfo.json. Confirm the `mods.vintagestory.at/topohorizon` alias is free
   before the first upload (permanent once players build worlds with it).
4. **Pairing note** — the README links Topographer as the natural companion (a
   real-world map gives the horizon something worth seeing) but does NOT depend on
   it; Topo Horizon stands alone on any world.
5. **Repo-creation go-ahead** — creating + pushing the public repo is the one
   outward-facing step; gated on explicit user sign-off (same as Topographer).
