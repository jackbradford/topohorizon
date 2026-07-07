# Publishing Topo — where & how (index)

## Where
Publish to **mods.vintagestory.at** (the official VS Mod DB). It's the right
home: the in-game mod manager installs from it and auto-resolves declared
dependencies, so the IWRW dependency comes along for free.

## How (VS Mod DB flow)
1. Log in at mods.vintagestory.at with your Vintage Story game/forum account.
2. "Add mod" → create the page: name, **modid (must match modinfo.json, globally
   unique)**, description (the drafted mod-DB text), tags (worldgen/terrain),
   side = **Universal** (server-authoritative; `requiredOnClient=false` so clients
   may join without it — installing it client-side just matches the climate visuals),
   links (Source/Homepage → GitHub repo, Issues → repo issues).
3. Set the **license** on the page.
4. Upload the mod **.zip as a Release**. The DB reads modinfo.json for the
   version + dependencies; tag the supported **game versions** (1.21.x). Each
   update is a new release upload.
5. Players install via the DB / in-game mod manager; IWRW auto-installs as a
   declared dependency.

## Gating items before publish (see the linked docs)
- [ ] **GitHub repo created first** — hosts source + pipeline; mod page links to
      it. → `standalone-repo.md` (gated on go-ahead — the one outward step)
- [x] **Packaging fixed** — `0.1.0` (off `-dev`), pdb + deps stripped. → `packaging-todo.md`
- [x] **IWRW dependency pinned** to `1.0.0-dev.7` — built + verified against the
      published dev.7 DLL (water ColumnLayers ported to the 4-arg API). → `iwrw-dependency.md`
- [x] **License chosen** — MIT (code). Map data carries upstream licenses
      (Copernicus/USGS/DOGAMI/OSM), noted in the README. LICENSE staged in
      `publish/public-repo-template/`.
- [x] **modid locked** — `topographer` (display name "Topographer"). Set in
      modinfo.json; alias mods.vintagestory.at/topographer is free (404). The
      modid is permanent once players build worlds with it, so it's settled
      before first upload. (Namespace `RealisticWorlds.Topo`, asset domain
      `iwrw-topo`, and heightmap basename `topo` intentionally left unchanged.)
- [x] **Sample world = the portland2 recipe, not a `.bin`** (DECIDED 2026-07-06).
      Ship no bundled `.bin` (a 1 m portland2 is ~4.6 GB — past mod-DB/GitHub
      limits, and the mod loads from the player's `Heightmaps/` dir anyway). Instead
      `pipeline/examples/portland2/` carries the build recipe + copy-paste config +
      an end-to-end walkthrough — the showcase world *and* the concrete "how to build
      a world" guide. No small purpose-built demo `.bin` and no zero-setup gratification
      (USER: portland2's scale is the appeal; the recipe doubles as the quick start).

## Decisions still open for the user
- Repo name (see standalone-repo.md — suggest matching the modid: `topographer`).
- Explicit go-ahead to create + push the public GitHub repo (outward-facing).

## Pending verification
- IWRW dep pin = `1.0.0-dev.7` — DONE: modinfo declares it and Topo builds against
  the published dev.7 DLL via `IWRW_CORE`.
- Universal/climate (2026-07-06): mod is now `side: Universal` (`requiredOnClient=false`).
  Deploy the zip to BOTH server and client Mods; a final clean in-game verify (fresh
  world + a modless client to confirm graceful degradation) before upload.

## Staged & ready
- `public-repo-template/` — README.md, LICENSE (MIT), .gitignore for the repo root.
- `export-topographer.sh` — mirrors topo/ + pipeline/ into the public repo.
- Topo.csproj unified to `$(IWRW_CORE)` DLL HintPath (builds in-monorepo and standalone).
