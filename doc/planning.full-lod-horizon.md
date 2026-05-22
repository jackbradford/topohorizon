# Full LOD Horizon — Planning

**Status:** PLANNING. Nothing built yet. This document captures the research
starting point, design hypothesis, and open questions for a future mod.

## Motivation

VS's chunk-based rendering limits draw distance to whatever fits in RAM at
the chunk granularity (~32k blocks per chunk + ~50–150 KB per loaded
sub-chunk). At the 1 m/block scale our `topo` mod uses, that caps comfortable
view distance around 1–2 km, well short of what's possible in reality —
you can see Mt. Hood from 80 km away, Council Crest from the Vancouver
waterfront 5 km away, the Tualatin Mountains across half the metro. Inside
VS, the "void" past view distance breaks immersion and erases the sense of
scale that the 1 m/block project was about in the first place.

The 90s/2000s solution is **level of detail**: render distant terrain at
coarse resolution as a single mesh, behind the actual loaded chunks. The
viewer's eye fills in detail it can't actually see anyway.

## Real-world precedent

### Distant Horizons (Minecraft Java)

- <https://gitlab.com/distant-horizons-team/distant-horizons>
- Pre-generates simplified "LOD chunks" (32×32 columns aggregated into 1
  vertex, plus a few hierarchical levels of detail) and renders them as a
  separate mesh past vanilla view distance.
- Effective rendering range: 1024+ chunks (~16 km) at modest GPU cost.
- Architecture:
  1. Periodic background generation of LOD chunks from real world data
  2. Hierarchical LOD selection per camera distance
  3. Single-pass mesh upload to GPU
  4. Custom shader that does the lighting/coloring
  5. Depth-test against the real world so far chunks appear behind real
     ones automatically
- Stores LODs in a separate database file alongside the world.

### Other long-distance terrain tricks

- **Skyrim / Cyberpunk:** chunk LOD + impostor billboards for distant
  objects. Pre-baked at world creation.
- **Microsoft Flight Simulator (early to current):** tile pyramids with
  bilinear-sampled heightmap textures rendered as 2D quads with
  vertex-shader displacement.
- **European Air War, descent-tree etc. (the chat reference):** scripted
  approximation of object counts. The Skyrim/MSFS approach is closer to
  what we want here.

The terrain-mesh approach is the dominant pattern. We already have our
input data — the 774 MB `portland.bin` *is* a low-resolution height grid
at 1 m, easily downsampled to 10 m or 50 m per vertex.

## Architectural sketch

### Data flow

```
~/.config/VintagestoryData/Heightmaps/portland.bin
        ↓ (load once at startup)
  ushort[] heights  ──→  downsample to coarse grid (e.g. 32× or 64×)
                              ↓
                         coarse short[] heights, plus per-vertex color
                              ↓
                         build MeshData (triangles)
                              ↓
                         api.Render.UploadMesh(meshData) → MeshRef
                              ↓ (every frame)
                         OnRenderFrame: bind shader, set matrices,
                                        api.Render.RenderMesh(meshRef)
```

### Mesh resolution

A 20 km × 20 km area at 32 m/vertex = 625 × 625 = ~390k vertices, ~780k
triangles. Comfortable for a modern GPU; well within budget for a single
draw call. At 64 m/vertex = ~98k triangles. At 16 m/vertex = ~3.1M tris
(possible but starts to matter on weaker GPUs).

Distant Horizons uses hierarchical LOD — close LOD chunks at fine vertex
spacing, far ones at coarse spacing. For a first pass we can ship a single
uniform mesh; introduce hierarchy if performance demands it.

### Coloring strategy

- **Phase 1: elevation gradient.** Per-vertex color = `lerp(blue at sea
  level, green at low land, brown at high, white at peaks)`. No texture,
  no extra data. Looks identifiably-mountainy at distance.
- **Phase 2: biome-aware.** Read VS's climate map or our own per-pixel
  classification (water vs forest vs urban vs alpine). More accurate.
  Costs a separate input data layer.

### Depth handling

If we render the LOD mesh in the same render stage as the real chunks
(Opaque), the depth buffer naturally hides the LOD mesh behind real chunks
that the player is close to. We don't need to mask geometry ourselves —
just write to depth.

### Mod structure

Separate from `topo`:
- `topo`: world-gen mod, server-side only, places real terrain via IWRW
- `lod-horizon` (working name): client-side only, renders the LOD mesh

The two share the same `Heightmaps/*.bin` files (read-only). The client
mod loads its own copy of the heightmap into memory; the server mod is
unaffected. Both can be installed independently; missing one is fine
(server-only worlds with no client mod just have a smaller view; client-only
worlds with no terrain just have a horizon mesh and flat default terrain).

### Lifecycle

```
client connect:
  load heightmap from disk
  downsample, build mesh, upload to GPU
  register IRenderer @ stage X
each frame:
  if outside-view-distance terrain visible:
    render LOD mesh
client disconnect:
  delete mesh, unload heightmap
```

## VS API — known good (from examples)

Examples studied:
- `reference/vsmodexamples/Code Mods/old_code_mods/ScreenOverlayShaderExample/`
- `reference/vsmodexamples/Code Mods/old_code_mods/BackpackRenderer/`

### `IRenderer` interface

```csharp
public class MyRenderer : IRenderer
{
    public double RenderOrder { get; }   // sort within stage. Conventions vary; later = on top.
    public int RenderRange { get; }      // culling distance in chunks. 99 = "always render".

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage) { ... }
    public void Dispose() { ... }
}
```

Register from the client side ModSystem:

```csharp
api.Event.RegisterRenderer(myRenderer, EnumRenderStage.Opaque);
// or:
api.Event.RegisterRenderer(myRenderer, EnumRenderStage.AfterFinalComposition);
```

A renderer can be registered to multiple stages (BackpackRenderer registers
for `Opaque`, `ShadowFar`, and `ShadowNear` to cast shadows).

### `EnumRenderStage` values seen in examples

- `Opaque` — solid terrain/blocks pass. **Most likely target for our LOD mesh.**
- `ShadowNear` — near shadow-map pass
- `ShadowFar` — far shadow-map pass
- `Ortho` — 2D / HUD pass (no perspective)

Other values likely exist (`Transparent`, `OIT` for order-independent
transparency, `AfterFinalComposition`, `Skybox`?). Need to enumerate
from the VintagestoryAPI.dll when we start coding.

### Mesh API

```csharp
MeshData mesh = new MeshData(vertexCount, indexCount);
// populate mesh.xyz, mesh.Rgba, mesh.Indices, etc.

MeshRef gpuMesh = api.Render.UploadMesh(mesh);

// each frame:
api.Render.RenderMesh(gpuMesh);

// cleanup:
api.Render.DeleteMesh(gpuMesh);
// or: gpuMesh.Dispose();
```

`MeshData` is in-memory CPU vertex data. `MeshRef` is a GPU buffer handle.
Upload once, render many times.

### Shader API

```csharp
IShaderProgram prog = api.Shader.NewShaderProgram();
prog.VertexShader   = api.Shader.NewShader(EnumShaderType.VertexShader);
prog.FragmentShader = api.Shader.NewShader(EnumShaderType.FragmentShader);
prog.VertexShader.Code   = "#version 330 core …";
prog.FragmentShader.Code = "#version 330 core …";
api.Shader.RegisterMemoryShaderProgram("mymod", prog);
prog.Compile();

// each frame:
prog.Use();
prog.Uniform("time", elapsed);
prog.UniformMatrix("modelViewProj", mvp);
api.Render.RenderMesh(gpuMesh);
prog.Stop();
```

VS uses OpenGL 3.3 core (examples use `#version 330 core`). The standard
shader is exposed as `IStandardShaderProgram` via
`rpi.PreparedStandardShader(x, y, z)` and provides
`ModelMatrix`, `ViewMatrix`, `Tex2D`, etc. setters — we can probably ride on
that for a first prototype, then write a custom shader if we want fancier
lighting.

### Coordinate system / matrices

From `BackpackRenderer`:

```csharp
float[] viewMatrix = new float[16];
for (int i = 0; i < 16; i++) viewMatrix[i] = (float)api.Render.CameraMatrixOrigin[i];

prog.ModelMatrix = modelMat;
prog.ViewMatrix  = viewMatrix;
```

`CameraMatrixOrigin` is the camera (view) matrix. For our LOD mesh we want
to render at world position — we'll build a model matrix that places the
mesh at the heightmap's world origin (`worldOriginX`, `worldOriginZ`).
Math via `Mat4f.Translate`, `Mat4f.Scale`, etc.

### Reload-on-resource hooks

`api.Event.ReloadShader` fires when the user does in-game shader reload
(useful while iterating). Re-build the program inside.

## VS API — unknowns to research before coding

- **Full `EnumRenderStage` enum.** Enumerate by reflecting against
  `VintagestoryAPI.dll`, or by registering against unknown values and
  observing errors. The "Opaque" stage is well-known; we need to know
  whether there's a dedicated "world far" stage we should target instead.
- **`MeshData` layout details.** What fields are required? Are normals
  supported? UV coords? Vertex flags?
- **`RenderRange` semantics.** Is it in chunks? Blocks? Does it cull our
  renderer when the player is "far" from something? For an LOD mesh
  anchored at the heightmap center, we want "always render" — `99` per
  the BackpackRenderer is probably the magic value.
- **Frustum culling.** Does VS do its own culling on our mesh, or do we
  need to skip when off-screen? At 600 km² of mesh, culling matters.
  Probably needs a custom check using `api.World.Player.Entity.Pos` +
  bounding box.
- **Depth buffer access.** Standard depth-test should handle "behind real
  chunks" naturally if our stage runs alongside theirs. But if VS clears
  the depth buffer between stages, we need to render *before* the clear.
- **Lighting integration.** VS has time-of-day lighting, fog, weather. For
  it to look right, our LOD mesh needs the same lighting model. Easiest:
  use `IStandardShaderProgram` which already has VS's lighting baked in.
- **Distance culling at the mesh edges.** Our mesh extends to the
  heightmap edge — past that, nothing. We need a graceful fade-out at the
  edge or accept a hard cliff at the bbox boundary. Fog probably handles
  this if we tune the fog far-plane.
- **Memory cost.** 390k vertices × ~32 bytes/vertex = ~12 MB GPU buffer.
  Tiny. Main risk is repeated re-uploads on reload — we should only
  upload once.

## VS API — sparse documentation

The official VS wiki has almost nothing on the rendering API (searches for
`IRenderer`, "render order", "MeshData" return 0 or 1 results, and the
linked pages are stubs or 404). All practical knowledge comes from the
in-tree code examples and reading the API DLL.

What exists, what we've already incorporated:
- <https://wiki.vintagestory.at/Modding:Setting_up_your_Development_Environment>

References we should probably build from the DLL itself when we start
coding (use `ildasm` / `dotnet-ildasm` / Rider's decompiler):
- `Vintagestory.API.Client.IRenderer`
- `Vintagestory.API.Client.EnumRenderStage`
- `Vintagestory.API.Client.MeshData`
- `Vintagestory.API.Client.IRenderAPI`
- `Vintagestory.API.Client.IShaderProgram`

## Decisions / defaults

- **Mod name:** `topo-horizon` (working). Sibling to `topo`. Client-side.
- **Mesh resolution:** start at 32 m/vertex. Tune based on perf.
- **Color:** elevation gradient v1; biome v2.
- **Render stage:** `Opaque` (depth-tested against real chunks).
- **Mesh size:** uniform single mesh, no hierarchical LOD initially.
  Add hierarchy if frame time becomes a problem.
- **Mod dependency on `topo`:** none at runtime. Both read the same
  `Heightmaps/*.bin` files. Coupling stays at the data format level.

## Phased build plan

1. **Hello world.** Empty client mod, registers an `IRenderer` for
   `Opaque`, draws a hardcoded triangle at world (5000, 250, 5000).
   Confirm the API works, confirm coordinate system, get a depth-tested
   primitive rendering against real terrain.
2. **Load heightmap + build mesh.** Reuse `Heightmap.cs` from `topo` (or
   make it a shared library / NuGet-style local reference). Generate a
   flat heightmap-derived mesh at 32 m/vertex. Upload, render.
3. **Elevation-gradient color.** Per-vertex RGB based on elevation.
   Add water surface as a separate single-quad mesh at flood level.
4. **Edge fade / fog tuning.** Make sure the mesh boundary doesn't show
   as a sharp cliff. Probably uses VS's fog system.
5. **Performance pass.** Measure frame time. If problematic: hierarchical
   LOD (close = 16 m, mid = 32 m, far = 128 m).
6. **Biome-aware color.** Sample VS's climate map (or a per-vertex baked
   color) instead of pure elevation. Phase 2 stretch.

## Open design questions

- **Heightmap-mod coupling.** Pulling `Heightmap.cs` out of `topo/src/`
  into a shared assembly means a refactor before this mod can build.
  Alternative: copy-paste the loader. For prototyping, copy is fine.
- **Per-world configuration.** `lod-horizon` needs to know which
  heightmap to load. Should it (a) read from `topo`'s config, (b) have
  its own config, or (c) auto-discover any `*.bin` in `Heightmaps/`?
  Probably (b) — it's a separate mod, its config should stand alone.
- **What about worlds without a heightmap?** Mod should no-op silently
  (log a warning, skip rendering). Don't crash the client.
- **Lighting / time of day.** Distant terrain should darken with night,
  catch sunset color, etc. Probably handled automatically by riding the
  IStandardShaderProgram. Confirm in step 1's hello world.
- **Mod compatibility.** What happens if other mods (e.g. Far Lands
  Awaits, Distant Lands) are also installed and try to render distant
  terrain? Probably nothing breaks — we just over-render. Worth flagging
  in mod description.

## Status / what we tried (May 22, 2026 session)

Got as far as: mod loads cleanly, configurable, accepted by VS's network
sync (after adding `requiredOnServer: false`), reads the heightmap, builds
a 633×629-vertex mesh from it, registers `IRenderer` with VS, `OnRenderFrame`
fires successfully every frame, custom GLSL shader compiles.

**Did not get as far as:** any visible pixel on screen from our render.
Tested with both a real elevation-gradient shader and a debug shader that
emits a fixed magenta screen-covering triangle. Tested on `Opaque` stage
and `Ortho` stage. Tested with `currentShader.Stop()` / `Use()` /
restore pattern (per ScreenOverlayShaderExample). Result: nothing visible.

The most likely root cause is **`MeshData` construction**. Both working
example mods (`ScreenOverlayShaderExample`, `BackpackRenderer`) build their
mesh data through helper utilities (`QuadMeshUtil.GetCustomQuadModelData`,
`TesselatorManager.GetDefaultBlockMesh`) rather than raw field assignment
like we attempted:

```csharp
var mesh = new MeshData(totalVerts, totalIndices, false)
{
    xyz = new float[totalVerts * 3],
    Indices = new int[totalIndices],
    VerticesCount = totalVerts,
    IndicesCount = totalIndices,
};
```

The API DLL's strings include `CustomMeshDataPartByte/Float/Int/Short`,
`MeshDataPool`, etc., suggesting `MeshData` has internal data-part state
that raw `.xyz = new float[...]` does not properly initialize. The mesh
*uploads* (`UploadMesh` returns a `MeshRef`), and `RenderMesh` runs without
exception, but no pixels reach the screen — consistent with the GPU
receiving a vertex buffer that doesn't bind correctly to the shader's
`layout(location = 0)` input.

### Things to try next session

In rough order of likelihood:

1. **Decompile `VintagestoryAPI.dll`** with ILSpy / dnSpy / Rider and read
   `MeshData`'s constructors, the `xyz`/`Rgba`/`Indices` field semantics,
   and `UploadMesh`/`RenderMesh` to learn the actual contract. The API
   has zero documentation for this surface; the DLL is the canonical
   source.
2. **Start from a known-working mesh.** Take a `QuadMeshUtil` quad, expand
   it programmatically into our terrain mesh by adding vertices/indices
   through whatever method that quad mesh exposes internally. Avoid raw
   field assignment until we know what the internal `CustomMeshDataPart`
   bookkeeping needs.
3. **Look for `AddVertex` / `AddIndices` builder methods on `MeshData`.**
   Both should exist based on common .NET API patterns; if so, build the
   mesh through those instead of raw arrays.
4. **Check whether mesh attributes must be tightly packed in a specific
   way.** GL VAO setup might require all expected attributes (xyz, uv,
   rgba, flags) present even if our shader doesn't use them.
5. **Post to the VS modding Discord/forum** with the diagnostic data:
   shader compiles, OnRenderFrame fires, RenderMesh returns without
   exception, no visible pixels. Someone who's built distant-LOD or
   custom-mesh mods has hit this and knows the answer.

### What's verified working (recoverable when we resume)

- Mod packaging via dotnet build + ZipDirectory MSBuild target
- ModInfo schema for client-only mod that joins multiplayer servers:
  ```json
  "side": "Universal",
  "requiredOnClient": true,
  "requiredOnServer": false
  ```
  Without `requiredOnServer: false`, VS auto-disables the mod on connect.
- Client `ModPaths` is set in `clientsettings.json`, NOT controlled by
  `--dataPath`. Need to sed the absolute paths after relocating a data dir.
- Shader compilation via `capi.Shader.NewShaderProgram` + `RegisterMemoryShaderProgram`
- **Strict ASCII required in GLSL source** — multi-byte UTF-8 in comments
  crashes the compiler ("unexpected end of file" at parse)
- `IRenderer.OnRenderFrame` fires on registered stages
- `capi.GetOrCreateDataPath("Heightmaps")` returns a path under `--dataPath`,
  unlike `ModPaths`

## References

In-tree:
- `reference/vsmodexamples/Code Mods/old_code_mods/ScreenOverlayShaderExample/`
  full custom-shader IRenderer example
- `reference/vsmodexamples/Code Mods/old_code_mods/BackpackRenderer/`
  IRenderer rendering a mesh into the world at runtime with model matrix
- `reference/iwrw/IWantRealisticWorlds - Core/src/CustomGenTerra.cs`
  for reference on how IWRW hooks into VS — not relevant here but shows
  the level of API access we have
- `topo/src/Heightmap.cs` for the loader we'll reuse

External:
- Distant Horizons (Minecraft) — <https://gitlab.com/distant-horizons-team/distant-horizons>
- VS modding wiki — <https://wiki.vintagestory.at/Modding:Portal> (sparse
  on rendering)
- VintagestoryAPI.dll itself — disassemble for the canonical
  `EnumRenderStage`, `MeshData`, `IRenderer` declarations
