# Packaging TODO (before publishing to mods.vintagestory.at)

Both mods build a valid VS code-mod `.zip` via the `Package` MSBuild target
(zips `$(OutputPath)` after build). Two packaging nits to fix on each before
release.

## 1. Strip debug symbols (`.pdb`) from the release zip

The release zips currently include the compiler's `.pdb` debug-symbol file.
Harmless to players but shouldn't ship in a release.

- Topographer (modid `topographer`, `topo/`) -> `RealisticWorlds.Topo.pdb` (~15 KB) in `Topo_v*.zip`
- topo-horizon -> `TopoHorizon.pdb` (~85 KB) in `TopoHorizon_v*.zip`

(Note: the assembly/zip names still say "Topo" because the AssemblyName
`RealisticWorlds.Topo` and the csproj zip literal were intentionally left
unchanged when the modid became `topographer`. Optional cosmetic polish: rename
the zip literal to `Topographer_v*.zip`. The mod DB ignores the zip filename and
reads modid/version from modinfo.json, so this is not required.)

Fix options (pick one):
- Add `<DebugType>none</DebugType>` (or `<DebugSymbols>false</DebugSymbols>`)
  to the `Release` build so no pdb is emitted, **or**
- Exclude `*.pdb` from the `ZipDirectory` step in the `Package` target.

(Optional, same spirit: `RealisticWorlds.Topo.deps.json` also ships in the topo
zip. Not required for a VS code mod; can be excluded too.)

## 2. Set a real release version (off `-dev`)

The mod DB parses the version from `modinfo.json` and wants a clean semver
(e.g. `1.0.0`). Fix `modinfo.json` AND the csproj `<Version>` so the zip
filename matches what VS reports.

- Topographer (`topo/`): `modinfo.json` = `0.1.0-dev`, csproj `<Version>` =
  `0.1.0-dev` (consistent, both need bumping).
- `topo-horizon`: **mismatch** -> `modinfo.json` = `1.0.0-dev.1` but csproj
  `<Version>` = `0.1.0-dev`. The zip is named from the csproj
  (`TopoHorizon_v0.1.0-dev.zip`) while VS reads `1.0.0-dev.1` from modinfo.
  Reconcile the two to one release version.

## Verify after fixing

Rebuild Release and confirm each zip contains only: `modinfo.json`, the mod
`.dll`, and the `assets/` tree (no `.pdb`), at the archive root:

    unzip -l <mod>/bin/Release/<Mod>_v<version>.zip
