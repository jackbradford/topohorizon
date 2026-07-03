# Topo Horizon

**Topo Horizon extends Vintage Story's visible terrain far past the normal chunk
view distance.** It renders a level-of-detail (LOD) "horizon" of the surrounding
world — distant mountains, ridgelines and coastlines you'd normally never see —
as lightweight terrain meshes drawn beyond the loaded chunks. It shines on large
worlds (e.g. real-world maps from [Topographer](https://mods.vintagestory.at/topographer))
where there's a genuine horizon worth seeing.

Also includes: realistic **aerial-perspective** distance haze, distant **snow
lines**, and a **spyglass camera zoom** (the zoom needs no LOD data and works on
any world immediately).

- **Vintage Story 1.21.x**, side **Universal** (required on both client and server).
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

Nothing is hard-coded to a particular map. The sea level is taken from the world
you load. The optional **world-edge fade** — which hides the hard "wall" at a
bounded world's coastline (otherwise distant cliffs ring the whole map) — is
enabled by the server admin setting one value, `lodWorldExtent` (the world's
terrain box `[minX, minZ, maxX, maxZ]`), in the server config; the server pushes
it to every client, so players don't configure anything. Leave it unset on an
unbounded/vanilla world and the fade simply stays off.

## Compatibility

The shader patch and the worldgen guard target Vintage Story internals, so a game
update *can* require an update here. Both are written defensively — the shader
patch is a toggle and is wrapped in try/catch, and the guard swallows only the
specific worldgen NREs — so when something shifts under them, the mod **degrades
gracefully** (a visible seam, or no distant trees) rather than crashing.

## Getting a horizon

The distant horizon is built from a **LOD pyramid** that a server admin generates
once per world with two chat commands. Until it exists the far horizon is empty —
that's expected; the aerial haze and camera zoom work regardless.

**Build the pyramid (admin, once per world):**

```
/topohorizon fillbase <radius>       # read the pregenerated terrain into the LOD base
/topohorizon buildpyramid <radius>   # fold it into the multi-level horizon pyramid
```

`<radius>` is in chunks around the command caller; use one large enough to cover
your world. Both run in the background and log progress. Re-running
`buildpyramid` bumps the pyramid's version so clients know to refresh.

**Single-player:** that's all — the client renders the horizon straight off disk.

**Multiplayer:** the full-resolution pyramid is too large to stream on connect, so
it's distributed **out of band, once**:

1. The admin packages the world's pyramid — the `columns/`, `nodes/` folders and
   `clipmap-manifest.bin` from `<serverDataPath>/topo-horizon/<saveId>/` — and
   hosts it for download (any web/file host).
2. Each player unzips it into the same relative location under **their** data dir:
   `<VintagestoryDataPath>/topo-horizon/<saveId>/`. On join the client logs the
   exact folder it expects if the base is missing — copy that path.
3. From then on the server sends only **changed** parts of the horizon as players
   terraform, so edits show up in the distance live — no re-download. If the admin
   rebuilds the pyramid, clients are told to grab the new base once.

See the bundled `topohorizon.json` for the full set of options (all also tunable
live in-game via the `.topohorizon` chat command).

## Known issues

- **Distant foliage shimmer.** Grass and small plants far from the camera can
  shimmer/twinkle faintly, most noticeable at night and through the spyglass
  zoom. This is a **base-game effect**: Vintage Story animates foliage with wind,
  and at long range each swaying plant is smaller than a screen pixel, so it
  flickers between frames — it's present in the unmodded game. Topo Horizon's
  edge-fade patch keeps distant terrain (and its foliage) drawn a little further
  out, so it can be slightly more apparent. To reduce it: turn off **Wavy
  foliage** (Settings → Graphics), or disable the edge-fade patch
  (`LodPatchTerrainEdgeFade`, at the cost of a seam at the real/LOD boundary).

## Status

Tested on **Vintage Story 1.21.x**. v1 ships the **clipmap** horizon described
above for both single-player and multiplayer. A lighter zero-setup streamed mode
(`voxel`) exists in the code for experimentation but is unsupported in v1.

## License

[MIT](LICENSE).
