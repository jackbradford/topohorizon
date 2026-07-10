# TopoHorizon

**TopoHorizon extends Vintage Story's visible terrain far past the normal chunk
view distance.** It renders a level-of-detail (LOD) "horizon" of the surrounding
world, so distant mountains, ridgelines and coastlines you'd normally never see
appear as lightweight terrain meshes drawn beyond the loaded chunks.
It's great for large worlds
(e.g. real-world maps like you might generate with [Topographer](https://mods.vintagestory.at/topographer))
where there's a genuine horizon worth seeing.

Also includes a **spyglass-style camera zoom** (the zoom needs no LOD data and
works on any world immediately). I added this because I noticed the same problem
landscape photographers will be familiar with: that hills look a lot smaller in
images than they do in real life. When you're looking at a hill with your eyes,
you're focused on a much smaller FOV than your game is likely set to. So the
zoom just changes the game FOV to simulate what your attention/eyes do anyway.

- **Vintage Story 1.21.x**, side **Universal** (required on both client and server).
- **Standalone** — no other mods required. Most dramatic on large maps.

## Features

- **See 50+ km in every direction.** A level-of-detail horizon of the whole
  surrounding world drawn far beyond
  your loaded chunks, so a big world actually looks big from hillsides and summits.
- **Spyglass zoom.** A telephoto FOV zoom (down to 1°) for picking distant peaks
  out of the horizon. Needs no LOD data, so it works on any world immediately.
- **Aerial-perspective haze.** Distant terrain shifts blue-grey and softens with
  true distance, the way far hills do in real life. On by default, kept subtle.
- **Seasonal snow lines.** The horizon reads snowy above the snow line and clears
  in warm seasons. By default it tracks the live world climate, so it follows the
  seasons with no fiddling.
- **Live edits show up in the distance.** As players terraform, the horizon
  updates. The server streams only the changed parts, no re-download.
- **Single-player and multiplayer.** Single-player renders straight off disk;
  multiplayer distributes the base pyramid once, then syncs edits as deltas.
- **Configurable detail breakpoints.** Tune where each LOD level hands off to the
  next coarser one. You can do this via the config file. This and most other options live in-game via the `.topohorizon` chat command, as well.

## Requirements & How it works: there are some trade-offs

I think it's worth underscoring just how much time and disk space you'll need
to get results like in my screenshots. The world pictured is a full-scale model
of the Portland, OR metro area, and it's about 48 x 48 km in area. I pre-generated
the entire world so I'd be able to also pre-generate all the LODs, so I could
see the entire world from my initial spawn point. Pre-generating the world itself,
which is a native function of VS, took by far the most time. I think it took three
days. Generating the LODs after that only took several hours.

And after all that, it's taking up 193G of disk space.

So it's quite the investment in time and space, but the payoff is that you
can immediately see 50+ km in all directions when you first
join the world (as long as you pregenerated the world that far out), without
having to explore to get the chunks to generate. When I stand on one side of
my Portland world I can see the hills and mountains on the opposite side, ~48 km
away.

With that out of the way, I'd like to cover some of the other work-arounds
and drawbacks going on in this implementation: 

A distant-terrain horizon can't be done with the stock rendering and worldgen
APIs alone. Each technique below is kind of invasive, but they seem like the
*only* way to get the results I'm after, and each should degrade gracefully if it
ever fails.

- **Custom mesh rendering (unavoidable).** Vintage Story only draws *loaded*
  chunks, out to your view distance. A multi-kilometer horizon is, by definition,
  terrain *beyond* that. There is no engine API for it. So TopoHorizon builds
  its own LOD meshes and draws them through the client render API, plus a custom
  depth pass so distant terrain occludes correctly. Without this there'd be no mod.

- **Chunk-shader patch (for a seamless edge. Optional toggle).** Vintage Story's
  own chunk shaders fade real terrain out near the view-distance edge. With an LOD
  horizon drawn behind that fade, the boundary turns into a visible seam. There is no game setting to disable that edge-fade, so TopoHorizon
  patches the compiled `Chunkopaque`/`Chunkliquid` shaders to remove it and optionally
  dither-dissolve real terrain into the matching LOD behind it. It's behind a
  config toggle (`LodPatchTerrainEdgeFade`, on by default): turn it off and the
  mod still works, you just get a visible seam at the real/LOD boundary.
  I think there's something in here that's causing the foliage shimmer I mentioned below under *Known Issues*.

- **A narrowly-scoped Harmony guard (an optional-mode safety net).** When the mod
  sources a *never-generated* chunk by running vanilla worldgen (its optional
  `LodPeekPass=Vegetation` mode, for tree silhouettes in the far LOD without
  pre-generating first) the vegetation pass trips a couple of missing-null-check
  crashes in vanilla worldgen that only occur in this "peek" context. A Harmony
  finalizer swallows **only** those `NullReferenceException`s (re-throwing anything
  else, and no-op'ing during normal generation). It's installed always but dormant
  at the shipping defaults: the clipmap horizon reads its terrain *and trees* from
  your already-generated world via `fillbase`, so the guard only acts if you opt
  into vegetation peeks.

Nothing is hard-coded to a particular map. The sea level is taken from the world
you load. The optional **world-edge fade**, which hides the edge of the pre-generated world, is
enabled by the server admin setting one value, `lodWorldExtent` (the world's
terrain box `[minX, minZ, maxX, maxZ]`), in the server config; the server pushes
it to every client, so players don't configure anything. Leave it unset on an
unbounded/vanilla world and the fade simply stays off. I added it because the
edge of the generated world can get ugly.

## Compatibility

The shader patch and the worldgen guard target Vintage Story internals, so a game
update *can* require an update here. Both are written defensively: the shader
patch is a toggle and is wrapped in try/catch, and the guard swallows only the
specific worldgen NREs, so when something shifts under them, the mod **degrades
gracefully** (a visible seam, or no distant trees) rather than crashing.

## Getting a horizon

The distant horizon is built from a **LOD pyramid** that a server admin generates
once per world with two chat commands. Until it exists the far horizon is empty.
That's expected; the camera zoom works regardless.

**Build the pyramid (admin, once per world):**

```
/topohorizon fillbase <radius>       # read the pregenerated terrain into the LOD base
/topohorizon buildpyramid <radius>   # fold it into the multi-level horizon pyramid
```

`<radius>` is in chunks around the command caller; use one large enough to cover
your world. Both run in the background and log progress. Re-running
`buildpyramid` bumps the pyramid's version so clients know to refresh.

**Single-player:** that's all. The client renders the horizon straight off disk.

**Multiplayer:** the full-resolution pyramid is too large to stream on connect, so
it's distributed **out of band, once**:

1. The admin packages the world's pyramid. The `columns/`, `nodes/` folders and
   `clipmap-manifest.bin` from `<serverDataPath>/topo-horizon/<saveId>/`, and
   hosts it for download (any web/file host).
2. Each player unzips it into the same relative location under **their** data dir:
   `<VintagestoryDataPath>/topo-horizon/<saveId>/`. On join the client logs the
   exact folder it expects if the base is missing. Copy that path.
3. From then on the server sends only **changed** parts of the horizon as players
   terraform, so edits show up in the distance live, no re-download. If the admin
   rebuilds the pyramid, clients are told to grab the new base once.

See the bundled `topohorizon.json` for the full set of options (all also tunable
live in-game via the `.topohorizon` chat command).

## Known issues

- **Distant foliage shimmer.** Grass and small plants far from the camera can
  shimmer/twinkle faintly, most noticeable at night and through the spyglass
  zoom. To reduce it: turn off **Wavy
  foliage** (Settings > Graphics), or disable the edge-fade patch
  (`LodPatchTerrainEdgeFade`, at the cost of a seam at the real/LOD boundary).

- **Clouds, weather.** I've been testing it without clouds or precip, I haven't
  addressed other weather yet (except for snow in winter).

## Status

Tested on **Vintage Story 1.21.x**. v1 ships the **clipmap** horizon described
above for both single-player and multiplayer.

## License

[MIT](LICENSE).
