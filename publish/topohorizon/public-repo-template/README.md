# Topo Horizon

**Topo Horizon extends Vintage Story's visible terrain far past the normal chunk
view distance.** It renders a level-of-detail (LOD) "horizon" of the surrounding
world — distant mountains, ridgelines and coastlines you'd normally never see —
as lightweight terrain meshes drawn beyond the loaded chunks. It shines on large
worlds (e.g. real-world maps from [Topographer](../topographer)) where there's a
genuine horizon worth seeing.

Also includes: realistic **aerial-perspective** distance haze, distant **snow
lines**, and a **spyglass camera zoom**.

- **Vintage Story 1.21.x**, side **Universal** (required on the client).
- **Standalone** — no other mods required. Most dramatic on large maps.

## How it works — and why it's invasive

A distant-terrain horizon can't be done with the stock rendering and worldgen
APIs alone. Each invasive technique below is the *only* way to a specific result,
and each is scoped and degrades gracefully if it ever fails.

- **Custom mesh rendering (unavoidable).** Vintage Story only draws *loaded*
  chunks, out to your view distance. A multi-kilometre horizon is, by definition,
  terrain *beyond* that — there is no engine API for it. So Topo Horizon builds
  its own LOD meshes and draws them through the client render API, plus a custom
  depth pass so distant terrain occludes correctly. Without this there is no mod.

- **Chunk-shader patch (for a seamless edge; optional toggle).** Vintage Story's
  own chunk shaders fade real terrain out near the view-distance edge. With a LOD
  horizon drawn behind that fade, the boundary turns into a visible seam / "x-ray"
  ring. There is no game setting to disable that edge-fade, so Topo Horizon
  patches the compiled `Chunkopaque`/`Chunkliquid` shaders to remove it and
  dither-dissolve real terrain into the matching LOD behind it. It's behind a
  config toggle (`LodPatchTerrainEdgeFade`, on by default): turn it off and the
  mod still works — you just get a visible seam at the real/LOD boundary.

- **A narrowly-scoped Harmony guard (for distant trees).** Capturing trees in the
  far LOD means running the world's *vegetation* generation pass, which trips a
  couple of missing-null-check crashes in vanilla worldgen that only occur in this
  "peek" context. A Harmony finalizer swallows **only** those `NullReferenceException`s
  (re-throwing anything else, and no-op'ing during normal generation), so distant
  LODs can include tree silhouettes instead of falling back to bare terrain.

## Compatibility

The shader patch and the worldgen guard target Vintage Story internals, so a game
update *can* require an update here. Both are written defensively — the shader
patch is a toggle and is wrapped in try/catch, and the guard swallows only the
specific worldgen NREs — so when something shifts under them, the mod **degrades
gracefully** (a visible seam, or no distant trees) rather than crashing.

## Getting a horizon — two modes

Topo Horizon runs in one of two modes depending on how you play:

- **Single-player / single-box — `clipmap` (highest detail).** Build the LOD
  pyramid for your world once with the admin commands (`/topohorizon fillbase`
  then `/topohorizon buildpyramid`), and the client renders the full multi-level
  horizon directly from it. This is the showcase mode — most dramatic on a large
  real-world map (e.g. from [Topographer](https://mods.vintagestory.at/topographer)).

- **Dedicated server (multiplayer) — `voxel` (streamed).** The server streams a
  lighter LOD to connected clients and fills the horizon in live as players
  explore — no offline build step. Lower fidelity than clipmap, but works for
  everyone on the server out of the box. This is the default so a fresh install
  shows a horizon immediately.

Both are selected via the `DataSource` config value; see the bundled
`topohorizon.json` for the full set of options.

## Status

Tested on **Vintage Story 1.21.x**. Topo Horizon is actively developed; the
clipmap (single-box) and voxel (streamed multiplayer) modes are the supported v1
paths. Network streaming of the full-resolution clipmap pyramid is a planned
follow-up — until then, multiplayer uses the streamed `voxel` mode above.

## License

[MIT](LICENSE).
