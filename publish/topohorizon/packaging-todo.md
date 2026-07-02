# Topo Horizon — packaging TODO

**✅ ALL DONE (2026-06-30).** Version reconciled to `0.1.0` (modinfo + csproj);
`.pdb` stripped (`DebugType=none`/`DebugSymbols=false`) and `.deps.json` suppressed
(`GenerateDependencyFile=false`). Verified: `TopoHorizon_v0.1.0.zip` contains only
`TopoHorizon.dll` + `modinfo.json` + `assets/topohorizon/config/topohorizon.json`.
Original checklist below for reference.

Same shape as Topographer's packaging fixes (the mod builds an installable zip via
its csproj `Package`/`ZipDirectory` target).

## 1. Reconcile the version mismatch
- `modinfo.json` = `1.0.0-dev.1`, csproj `<Version>` = `0.1.0-dev`. The zip is
  named from the csproj (`TopoHorizon_v0.1.0-dev.zip`) while VS reads
  `1.0.0-dev.1` from modinfo. Pick ONE real release version and set both.

## 2. Strip debug symbols
- The release zip ships `TopoHorizon.pdb` (~85 KB). Add `<DebugType>none</DebugType>`
  to the Release build, or exclude `*.pdb` from the `ZipDirectory` step.

## 3. Verify the zip contents
After fixing, `unzip -l topo-horizon/bin/Release/TopoHorizon_v<ver>.zip` should
show only `modinfo.json`, `TopoHorizon.dll`, and `assets/` at the archive root
(no `.pdb`). Note this mod has shaders/assets — confirm the `assets/` tree
(shaders included) is present.

NOTE: packaging is the easy part. The real gating items are in
`readiness-and-blockers.md`.
