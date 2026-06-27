# IWRW dependency story (decided)

## Decision

**Topo ships as an add-on to the published IWRW core mod, with a hard
dependency. Do NOT decouple, do NOT bundle IWRW.** "Standalone" means Topo gets
its own mod page + source repo — it stays an IWRW add-on, which is the normal,
idiomatic shape for this kind of mod in the VS ecosystem (many mods depend on
library/core mods).

## Why not decouple

Topo is architecturally an IWRW feature plugin, coupled at the core:

- `TopoFeature : IFeature, ILayeredFeature` — implements IWRW's feature
  interfaces; returns IWRW's `HeightOutput` / `ColumnLayer[]` / `ColumnBlockType`.
- Registers via `FeatureSpawnRegistry.Register(...)` with `FeaturePlacement`.
- Reads `RealisticWorldsMod.Config.SearchRadius`.
- Drives `CustomGenTerra.SeaLevelOverride` (IWRW's custom terrain generator).

IWRW *is* the feature-based worldgen engine (it replaces vanilla GenTerra and
feeds per-column heights/oceans/beaches/climate into worldgen). Decoupling Topo
would mean reimplementing that engine inside Topo — large, redundant, and
pointless now that IWRW is a 1-click dependency.

## The blocker is gone: IWRW is published

- Mod page: https://mods.vintagestory.at/iwantrealisticworlds
- modid: `iwantrealisticworlds`
- Latest version: **1.0.0-dev.7** (supports VS 1.21.0–1.21.6)
- Author: **itselre** (vendored modinfo says "ELRe" — cosmetic mismatch)
- License: not stated on the page.

Players get IWRW from its own mod page; the VS mod manager auto-resolves the
dependency by modid, so "where do players get it" is solved by declaring the
dependency. Same for builders (see Build below).

## Action items

### 1. Pin the dependency version (runtime)
`topo/modinfo.json` currently declares `"iwantrealisticworlds": "1.0.0-dev.1"`.
That predates the layering API Topo needs. The vendored IWRW's modinfo also says
`dev.1` but its source already contains `ILayeredFeature`/`ColumnBlockType`, so
that version string is unreliable.

→ Decision: pin the dependency to **`1.0.0-dev.7`** (latest published; has the
layering API). VS treats the dependency version as a **minimum**, so this means
"needs IWRW >= dev.7". Keep `"game": "1.21.0"` (IWRW covers 1.21.0–1.21.6).

**Pending verification before the modinfo edit:** modinfo.json is still at
`dev.1`; don't bump it until we confirm dev.7 actually builds/runs Topo. We
currently build against the *vendored* IWRW (whose modinfo claims dev.1 but whose
source already has the layering API — so that version string is unreliable). The
unified csproj makes verification easy: download the published IWRW dev.7, point
`IWRW_CORE` at its `IWantRealisticWorlds.dll`, and
`dotnet build topo/Topo.csproj -c Release`. If it builds clean (and loads in a
test world), lock modinfo to dev.7 — which also makes the README's "tested
against IWRW 1.0.0-dev.7" line true. If dev.7's API differs, find the lowest
dev.x that compiles and pin that instead.

### 2. Build against the IWRW DLL, never vendor it (source repo)
The standalone repo can't `ProjectReference` IWRW's source (third-party, and
license unstated). Build against the **DLL** from the installed published IWRW
mod: swap the ProjectReference for a `<Reference HintPath>$(IWRW_CORE)\IWantRealisticWorlds.dll`.
See `standalone-repo.md`. Do NOT commit IWRW source/DLL to the public repo or
include it in the mod zip.

### 3. Document the API-churn risk
IWRW's page states the API is "actively evolving." Topo can break on an IWRW
update. Mitigation: pin to a tested IWRW version, state it in the README
("tested against IWRW 1.0.0-dev.7 on VS 1.21.x"), and re-test before bumping.

### 4. Mod page Description
List IWRW as a **required dependency** with a link to its mod page. (Already
phrased as "add-on to IWRW" in the draft description — keep that.)

## Side note: landforms.json overlaps an official addon

Topo bundles `assets/game/worldgen/landforms.json` to flatten vanilla landforms
so the heightmap is the sole height source. IWRW also has a separate official
**"Flattened Vanilla Landforms"** addon that does the same job.

Decision (CONFIRMED): **keep Topo's own bundled override** — self-contained, keeps
Topo to a single dependency (IWRW core), and it's already tuned for Topo's needs.
We are NOT depending on the official Flattened Landforms addon.
Caveat to document: installing the official Flattened Landforms addon alongside
Topo means two mods override `game/worldgen/landforms.json` — a load-order
conflict. Note this as a known incompatibility on the mod page (don't run both).
