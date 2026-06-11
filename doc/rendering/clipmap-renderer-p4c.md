# M3 / P4c — Clipmap LOD Renderer: work log, diagnoses & open items

*Last updated: 2026-06-09 (covers R1–R4e). Companion to
`doc/planning.clipmap-horizon.md` (M3 design) and `§13` (pyramid size/build).*

> **The real↔LOD seam & water resolution (R4f–R17) is in
> [`seam-and-water-resolution.md`](seam-and-water-resolution.md).** This file stops
> at R4e.

## 1. What this is

`ClipmapLodRenderer` draws the **far voxel terrain horizon** (out to ~48 km — the
whole portland2 world) past the real-chunk edge, reading a pre-built on-disk
**node pyramid**. It's a client `IRenderer` on the Opaque stage; selected with
`dataSource: clipmap` + `lodClipmapNodesPath` pointing at the per-world
`topo-horizon/<saveUUID>` dir (containing `columns/` = level-0 detail-0 and
`nodes/` = levels ≥1). No server streaming — the node files are read directly off
disk (P4b multiplayer streaming is deferred).

Per frame:
1. `LodClipmapPlan.Compute` → seam-anchored nested rings of nodes around the camera.
2. Group plan nodes into **world-aligned 8×8-node tiles** per level.
3. Mesh nodes as cuboid columns (`LodColumnMesher`) on a **background worker pool**;
   the main thread stitches already-cached node meshes into one mesh per tile and
   uploads it.
4. Draw per tile (frustum + Euclidean near-disc cull).

Pyramid context: detail-0 is ~211 KB/chunk raw → ~18 KB compressed (Deflate,
~12×); full pyramid ~62 GB (was ~600 GB). Surface-skin was rejected (not lossless
for an aggregating clipmap — it gaps coarse cliffs); compression + a parallel
region-tiled fold shipped instead. See §13 of the planning doc.

## 2. Renderer rounds (changelog)

Every client build logs an unconditional stamp at startup —
`[TopoHorizon] client build R<x> ...` — grep it to confirm which dll actually
loaded (see the deploy gotcha in §3).

| round | commit | change | trigger |
|---|---|---|---|
| R1 | `f2a04c4` | seam underlap; cross-node neighbor wall-culling; softened face shading (.45/.80/.65 → .70/.92/.86); `HorizonConfig.IsClipmap` gate (server skips the summary/voxel streaming, client skips the voxel store) | first eyeball: harsh fishnet, z-fight grid of false cliffs, transition cliff, lag from the server's ~2.3 M-summary join sync |
| R2 | `a52902f` | tile-batching (draw calls **2093 → ~70**); disc-matched seam (seam `/(32·√2)` + Euclidean near-cutoff) | per-node draws = the lag; the Chebyshev-square hole's corners poked past the real Euclidean fade disc → a gap "in the river" |
| R2c | `7c7fa77` | configurable mesh budget `LodClipmapMeshBudgetPerFrame` | dial movement-smoothness vs far pop-in |
| R3 | `5f02818` | per-node CPU mesh cache (keyed by node + 4 neighbors' resident state) | movement re-ran `BuildMesh` for every node of every churned tile |
| R4 | `f6642a6` | async worker-pool meshing (workers run `BuildMesh`; main only stitches cached + uploads); colors pre-resolved on main into a `ConcurrentDictionary` so workers never touch capi | meshing on the render thread spiked frames during movement |
| R4b | `7053b8d` *(tag `m3-clipmap-r4b`)* | reuse one scratch `MeshData` (cut per-tile GC); worker threads `BelowNormal`; node-cache eviction hysteresis; upload cap 16 → 8 | intermittent GC / upload hiccups |
| R4c | `2e322a1` | bound the async backlog `MaxInFlight=256`; **+ `MaxChunkRadius` 48 → 16** (world serverconfig) | a full-system freeze (OOM): the unbounded job queue pinned grid refs; the huge real-chunk disc |
| R4d | `1db13e5` | seam fix: `ResolveViewDist` uses the server-**approved** distance; settable store caches via `LodClientStoreRegions` | seam regressed after radius-16; client RSS ~20 GB |

## 3. Diagnoses & lessons

### Deploy (this cost ~6 round-trips before we nailed it)
- jack runs the **client** as user `jack`:
  `~/var/deb/vs/vs-1-21-7/vintagestory/Vintagestory --dataPath ~/.config/vs-worlds/portland2`.
  Its `clientsettings.json` `modPaths` pointed at the **old `portland` world's**
  `Mods`, so every zip we copied into `portland2/Mods` was ignored. Fixed by
  adding `"Mods"` (→ the dataPath's own `Mods`) to `modPaths`.
- **VS reuses the cached unpack of a mod** — replacing the zip alone does *not*
  reload the code. Must `rm -rf <dataPath>/Cache/unpack/*TopoHorizon*` **and** fully
  restart the client (mods load at process start, not on a server reconnect).
- `/home/jack` is mode `700` — dev can't read it. Stage screenshots/logs/zips via
  `/tmp` (`chmod a+r`).
- The unconditional **build stamp** is what finally ended the "is the new dll even
  loaded?" ambiguity. Keep it.
- Client deploy recipe: stage zip → `/tmp` → jack copies to
  `~/.config/vs-worlds/portland2/Mods/` → clear that `Cache/unpack/*TopoHorizon*`
  → full client restart → `grep "client build R<x>"`.

### Memory / the full-system freeze
- A hard freeze (needed the power button) = **OOM + swap thrash**, not an app
  crash. Evidence: server tick stalls of 9 s then 12 s right before; the frozen
  boot's journal was lost in the power-off. Box: **32 GB RAM, originally ~1 GB
  swap**; dev **server** + jack **client** both on it (plus llama-server, gimp).
- Server side: `MaxChunkRadius:48` loaded an enormous real-chunk disc → **48 → 16**
  dropped server RSS to ~1.8 GB.
- Client side: the real-chunk disc + the node cache; and the **async job queue was
  unbounded** — fast movement enqueued nodes faster than the workers drained them,
  pinning their grid refs → capped at `MaxInFlight=256`.
- What made it safe: **add real swap** (jack added 33 GB) — this turns an OOM into a
  clean single-process kill instead of a whole-desktop freeze; it is the key
  safety net. Confirmed bounded afterwards (peak ~28.8 GB used, swap barely
  touched, no freeze).
- **The client is still ~20 GB** and that's *mostly VS's own base + the node-mesh
  cache* — the store caches are NOT the hog (the columnStore only fills to the thin
  detail-0 ring regardless of cap), so R4d's store-cache cut barely moved RSS. A
  `dataSource:dem` launch would reveal VS's baseline share.
- A persistent monitor logs RSS + free memory to
  `/mnt/jbssd001/dev/mem-monitor.log` every 5 s, disk-synced so it survives a
  freeze (`/mnt/jbssd001/dev/mem-monitor.sh`).

### The seam (real ↔ LOD handoff)
- Real chunks fade as a **Euclidean disc** (radius ≈ view distance) via fog; the
  clipmap hole is a **Chebyshev square**. The square's diagonal corners poked past
  the disc → a corner gap ("cheb-square corner in the river"). Fix: seam
  `/(32·√2)` so the square fits inside the disc, and make the near-cutoff a
  Euclidean disc at the real-opaque edge.
- After `MaxChunkRadius:16`, the seam regressed into a gap ring: `ResolveViewDist`
  returned the client's *desired* 800 while real chunks now ended at 512, so the
  near-cutoff sat past the real edge. Fixed to use the server-**approved** view
  distance.
- **Operational rule:** the client's in-game view distance must **match
  `MaxChunkRadius`** (both define the real-disc size). VD=16 closed the gap.
  Larger value → seam farther out (less prominent) but more memory (area ∝ r²).

### "Detail disappears when facing" → cuboid viewing-angle, NOT a cull bug
- Confirmed with `.clipstat` facing-toward vs facing-away at the same spot:
  `drawn`/`tiles`/`culled` were identical (e.g. drawn 61/61, 68/68) — same geometry
  on screen regardless of view direction, so nothing is culled/un-built.
- It's the cuboid representation: head-on you see the flat, uniformly-bright column
  *tops*; at a grazing angle the darker stepped *sides* convey relief. Same mesh,
  different read → it's the next-stage terrain-look item.

### Remaining visual artifacts (two distinct seam bugs)
Tested via `lodFogOverlapBlocks` 64/128/256 (with VD=16): 64 *reopened the gap*
(the LOD seam pulled back behind where real chunks start fog-fading), and **none
changed the water "x-ray"** — proving the water artifact is NOT the overlap z-fight.
So `fogOverlapBlocks:256` is the right "no-gap" value, and the two symptoms split:
- **Water "x-ray" / grey channel web (LOD content, baked):** the fold
  (`LodColumnDownsampler`) is a **per-Y majority vote** — in a coarse cell that's
  part-water / part-shallow-bed, the grey bed/rock can win and the water surface
  drops out, exposing the channel network. Its own comment admits it "doesn't fully
  kill the chunk-boundary cliff between water-only and shore chunks." Fixed only by
  a **water-biased downsample** + re-running `buildpyramid` (~36 min; detail-0
  already carries the water, so no re-fillbase). Same root as "rivers aren't
  contiguous at distance."
- **Forest grey fog at the seam (overlap depth):** the real chunks fog-fade to
  grey at their edge and the LOD doesn't cleanly win the depth test under the
  fading real. Fix = a shader-bias pass (no rebuild).
- **Rectangular stale-tile artifacts during movement:** a tile keeps drawing its
  *old* node set until it re-stitches (budget-limited at 8/frame), briefly
  overlapping the adjacent ring — most visible over flat water, "blips in and out."
  Fix = re-stitch *shrunk* tiles immediately (their nodes are already cached, no
  async wait) and/or prioritize changed tiles over new ones.

## 4. Config & constants (current)

Client `topohorizon.json` (`ModConfig/IWantRealisticWorlds/`):

| key | value | role |
|---|---|---|
| `dataSource` | `clipmap` | renderer select |
| `lodClipmapNodesPath` | `/mnt/jbssd001/dev/portland2/topo-horizon/7d7cc01f-…` | pyramid dir (`columns/` + `nodes/`) |
| `lodMaxNodeLevel` | 7 | top ring level; reaches ~66 km. World is ~48 km, so **6** would trim phantom far rings |
| `lodClipmapRingWidthNodes` | 8 | ring width (quality / VRAM) |
| `lodClipmapMeshBudgetPerFrame` | 24 | cache-miss meshings enqueued/frame |
| `lodClientStoreRegions` | 24 | client store LRU cap (R4d — **under review**, see open items) |
| `lodFogOverlapBlocks` | 256 (testing 64) | seam underlap depth / overlap-band width |
| in-game view distance | **16 chunks** | must equal `MaxChunkRadius` |

Server `serverconfig.json`: `MaxChunkRadius: 16`.

Renderer constants (`ClipmapLodRenderer.cs`): `BatchBits=3` (8×8-node tiles),
`MaxTileBuildsPerFrame=8`, `NodeCacheCap=12000`, `MaxInFlight=256`,
workers = `min(3, cores−2)`.

## 5. Performance snapshots (`.clipstat`)
- pre-batching: `drawn=2093` (one draw call per node) → laggy.
- tile-batched (R2+): `drawn ~65` tiles → stationary smooth.
- async (R4) + swap + radius-16: movement smooth, "time-stop" hiccups gone.
- typical now: `tiles~145 drawn~65 culled~85 pending~4500 nodeCache~12000(cap)
  inFlight=0`. `pending` is dominated by **phantom out-of-world nodes** from the far
  rings (the plan reaches ~66 km but the world is ~48 km); `nodeCache` is pegged at
  the cap (thrashing).

## 6. Open items (suggested order)

1. **Seam shader-bias pass (forest grey fog)** — make the LOD win the depth test
   cleanly over fog-fading real chunks in the overlap band (read
   `VoxelLodRenderer.FragmentShaderCode`: `biasThreshold` / `topOnlyBias`). No
   rebuild. (`lodFogOverlapBlocks` experiment done: 256 is the no-gap value.)
1b. **Water-biased downsample (water "x-ray" / contiguous rivers)** — change
   `LodColumnDownsampler` so a cell with any water keeps its water surface instead
   of letting the bed win the majority; re-run `buildpyramid` (~36 min, no
   re-fillbase). Bigger but it's the only fix for the baked fold.
2. **Rectangular stale-tile artifacts** — re-stitch shrunk tiles immediately
   (cached, no async wait); optionally prioritize changed tiles over new ones.
3. **Terrain-look (next stage)** — the cuboid head-on flatness. Options: AO / slope
   shading (cheapest, keeps cliffs/overhangs), a hybrid smooth-surface-plus-cliff
   mesh (prettiest, but a plain heightfield loses the cliffs we want), or a finer
   near detail ramp (helps, costs memory). Pick an approach.
4. **Re-tune client store caches** — R4d's `LodClientStoreRegions:24` didn't cut
   memory and may thrash the coarse nodeStore; split it (small cap for the thin
   detail-0 columnStore, larger for the coarse-spread nodeStore) or revert.
5. **nodeCache / phantom pending** — cache pegged at cap (thrash); `lodMaxNodeLevel:6`
   trims phantom far rings; better: clip the plan to the world bounds so it stops
   emitting out-of-world nodes.
6. **Memory** — client ~20 GB (mostly VS base + node cache; safe on swap). Trim
   `NodeCacheCap` if needed; measure VS's baseline with one `dataSource:dem` launch.
7. **P4b** — server-streamed node source for multiplayer (currently local-disk only).
8. **P5** — far-projection depth pass for distant LOD-vs-LOD occlusion / shimmer
   (VS is finite zFar=3000, 32-bit GL_LESS depth).
