# Changelog

All notable changes to TopoHorizon are documented here.

## 1.0.0

Initial release.

- Distant level-of-detail terrain horizon rendered far past the normal chunk
  view distance, built from an offline LOD pyramid (`/topohorizon fillbase` then
  `/topohorizon buildpyramid`).
- Works in single-player, which reads the pyramid off disk, and in multiplayer,
  where the base is distributed out of band once and edits then sync live as
  deltas.
- Spyglass-style camera zoom (FOV down to 1 degree) that needs no LOD data and
  works on any world.
- Aerial-perspective distance haze on the far terrain, on by default at a subtle
  strength.
- Seasonal snow lines that track the live world climate by default.
- Optional world-edge fade for bounded worlds, enabled server-side via
  `lodWorldExtent` and pushed to clients automatically.
- Chunk-shader edge-fade patch (`LodPatchTerrainEdgeFade`) for a seamless
  real-to-LOD boundary, on by default and reversible.
- Most options tunable live in-game via the `.topohorizon` chat command.
- Requires Vintage Story 1.21.x. Universal side, needed on both client and
  server.
