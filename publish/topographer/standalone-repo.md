# Standalone public repo for Topo (mod + pipeline)

Goal: carve a clean, public code-host repo out of this monorepo containing only
the Topo mod and its map-building pipeline, so the mod-DB page can link to it for
source + map-building. Do NOT make this whole `vs` monorepo public (it holds the
unrelated topo-horizon work, vendored third-party source, world data, internal
planning docs).

## Proposed layout

```
topographer/                      # public repo root (modid; name confirmable - see decisions)
├── README.md                     # overview = adapted mod-DB Description; links pipeline + build
├── LICENSE                       # pick one (code); data attribution noted in README
├── .gitignore                    # bin/ obj/ *.zip *.user .venv/ __pycache__/
├── topo/                         # the C# mod (copied from this repo's topo/)
│   ├── Topo.csproj               # *** IWRW ProjectReference -> DLL HintPath (see below) ***
│   ├── modinfo.json
│   ├── src/*.cs
│   └── assets/
│       ├── game/worldgen/landforms.json
│       └── iwrw-topo/config/topo.json
├── pipeline/                     # the map builder (copied as-is)
│   ├── build_heightmap.py
│   ├── requirements.txt
│   └── README.md
└── docs/                         # optional: build guide, data sources, example bbox recipes
```

## Copy as-is from this monorepo

- `topo/src/`, `topo/assets/`, `topo/modinfo.json`
- `pipeline/build_heightmap.py`, `pipeline/requirements.txt`, `pipeline/README.md`

## The one real code change: decouple the build from `reference/iwrw/`

`topo/Topo.csproj` currently has:

```xml
<ProjectReference Include="../reference/iwrw/IWantRealisticWorlds - Core/IWantRealisticWorlds.csproj">
  <Private>false</Private>
</ProjectReference>
```

`reference/iwrw/` is the third-party IWRW core mod, vendored locally and NOT in
git. It won't exist in the public repo, and we should not republish someone
else's mod source. Replace the ProjectReference with a reference to the IWRW
**DLL** the builder supplies themselves (from the installed IWRW mod):

```xml
<Reference Include="IWantRealisticWorlds">
  <HintPath>$(IWRW_CORE)\IWantRealisticWorlds.dll</HintPath>
  <Private>false</Private>
</Reference>
```

Document in README: builder sets `$VINTAGE_STORY` (game install, for the VS DLLs)
and `$IWRW_CORE` (folder holding `IWantRealisticWorlds.dll`, e.g. the unzipped
IWRW mod or a local `lib/`). Then `dotnet build -c Release` produces the mod zip
(after the packaging-todo fixes: no pdb, real version).

## Exclude (do NOT copy)

- `reference/iwrw/**` - third-party source/DLL; reference its published build instead.
- `topo-horizon/**` - unrelated mod, ships separately.
- `bin/`, `obj/`, `.venv/`, `__pycache__/`, `*.zip` - build artifacts.
- World data (`/mnt/.../portland2`, etc.) and internal planning (`doc/`,
  `ONBOARDING.md`, memory) - not for publish.
- `topo/tools/` (HeightmapParity parity-check, ridges.html) - dev tooling;
  OPTIONAL. Leave out of a first publish, or include under `tools/` with a note.

## New files to author for the repo

- `README.md` - reuse the mod-DB Description (intro, requirements, build-a-map
  quick start, data sources) + a "Build the mod from source" section ($VINTAGE_STORY,
  $IWRW_CORE, `dotnet build -c Release`).
- `LICENSE` - see decisions.
- `.gitignore` - copy the patterns from this repo's root `.gitignore`
  (bin/obj/zip/.venv/pycache).

## Open decisions

1. **Repo name** - modid is now `topographer`; suggest matching the repo to it
   (`topographer`, or `vs-topographer` to namespace it as a Vintage Story mod).
2. **License** - code (mod + pipeline): MIT or Apache-2.0. Note separately that
   generated maps carry the upstream data licenses (Copernicus/USGS/DOGAMI/OSM).
3. **IWRW dependency story** - RESOLVED, see `iwrw-dependency.md`. Topo stays an
   add-on with a hard dependency on the published IWRW core (`iwantrealisticworlds`,
   >= 1.0.0-dev.7); build against its DLL via `$IWRW_CORE`, never vendor it.
4. **Ship a sample heightmap?** - optional small bundled `.bin` (e.g. a compact
   region) so a fresh install boots into real terrain without first running the
   pipeline. Decide separately; keeps the mod zip itself clean either way.
```
