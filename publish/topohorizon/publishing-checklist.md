# Publishing Topo Horizon — index

Mirrors the Topographer publish docs. The earlier gating questions are now
**decided** (see `readiness-and-blockers.md`); what's left is a short task list,
not open scoping. Read `readiness-and-blockers.md` for the v1 scope, then
`standalone-repo.md` for the repo carve-out.

## Where / how
Same as Topographer: publish to **mods.vintagestory.at** (code mod, side
**Universal**, required on **both** sides for v1 — see task below). Source on a
standalone GitHub repo (`topohorizon`), linked from the mod page. Reuse the
mirror-repo + export pattern (`export-topohorizon.sh`).

## v1 scope (decided)
- [x] **Two modes** — `clipmap` (single-box premium) + `voxel` (network-streamed,
      multiplayer). Both shipped; documented per deployment. (readiness §"v1 scope")
- [x] **Onboarding path defined** — SP: build the pyramid once, then clipmap;
      server: install + voxel, fills in live. (readiness task 5)
- [x] **Canonical default** — `DataSource` lean **`voxel`** so a fresh install
      renders without an offline build; clipmap documented as the SP upgrade.
      (Confirm the default before locking.)

## Code tasks before upload (the real gating list)
- [ ] **Auto-derive `Name` + `LodWorldExtent` from the world** (de-portland).
      Fallback to unbounded on a non-Topo world. (readiness task 1)
- [ ] **Set the `DataSource` default + fix its doc comment** to include `clipmap`
      (currently omitted) and mark `dem` legacy. (readiness task 2)
- [ ] **modinfo `requiredOnServer` → true**, generalize the stale `description`,
      reconcile the version. (readiness task 3 + `packaging-todo.md`)
- [ ] **Verify the voxel streaming path on a real dedicated server** before the
      README claims multiplayer. (readiness task 4)

## Easy items
- [ ] **Packaging** — version reconcile (`modinfo` `1.0.0-dev.1` vs csproj
      `0.1.0-dev` → one real release version) + pdb strip. → `packaging-todo.md`
- [x] **License** — MIT (staged in `public-repo-template/`). No map data, so no
      upstream data licenses to carry (unlike Topographer).
- [x] **modid** — `topohorizon` (display "Topo Horizon"), set in modinfo. Confirm
      the `mods.vintagestory.at/topohorizon` alias is free before first upload.
- [ ] **Mod icon** (`modicon.png`) + screenshots for the mod page (none exist
      yet — the SP clipmap horizon over a Topographer map is the money shot).
- [x] **Compatibility line** — "tested on VS 1.21.x"; the invasive bits explained
      in the README draft.

## Staged
- `standalone-repo.md` — repo layout + carve-out (no dependency surgery needed).
- `export-topohorizon.sh` — mirrors `topo-horizon/` into the public repo.
- `public-repo-template/` — README.md (how-it-works / why-invasive + dual-mode
  Status), LICENSE (MIT), .gitignore.

## Decisions still open for the user
- Confirm the default `DataSource` (lean `voxel` for install-and-play).
- Repo name (`topohorizon` to match the modid).
- Explicit go-ahead to create + push the public GitHub repo (outward-facing) — and
  whether to launch alongside Topographer or shortly after it. See `../README.md`.
