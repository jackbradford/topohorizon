# Custom mesh rendering in Vintage Story

Notes from debugging the topo-horizon LOD renderer (2026-05). Captures
what's actually true about the engine's contract for client-side custom
mesh rendering, since the public docs and forum posts are thin and most
of the working examples are inside `VintagestoryLib.dll`.

## Reading the engine source

The official API DLL ships with XML docs, but the doc strings on
`MeshData`, `UploadMesh`, and `RenderMesh` are skeletal — they describe
what each method *does* without describing what state must be present
for the result to render at all. Most of the load-bearing knowledge is
in the *implementation* of `ClientPlatformWindows.UploadMesh` /
`RenderMesh` and in the engine-internal renderers (`WireframeCube`,
`SystemRenderSunMoon`, `SystemRenderNightSky`, `ActivityVisualizer`,
`ModSystemMeasuringRope`).

Decompiling those is the only path to ground truth. Recipe is in the
`reference-vs-decompile` memory; the short version:

```
DOTNET_ROLL_FORWARD=Major ilspycmd \
    /home/dev/.local/share/vintagestory/VintagestoryAPI.dll \
    --outputdir /tmp/vs-decomp/VSAPI
```

Repeat for `VintagestoryLib.dll`, `Mods/VSSurvivalMod.dll`, etc. The
file/line references in this doc are valid as of VS 1.21.7.

## When in doubt, bisect with WireframeCube

`HorizonRenderer` was parked for weeks because we couldn't tell whether
the problem was upstream (mod registration, GL state, MeshData
construction) or downstream (matrices, shader, depth). The bisect that
unstuck it was `DebugCubeRenderer.cs`: a parallel `IRenderer` that
clones the engine's own `WireframeCube` render protocol verbatim and
draws a wireframe cube floating in front of the player.

The cube is a known-good benchmark. If it draws and your renderer
doesn't, the divergence is in your code, not in the engine plumbing. If
neither draws, the failure is upstream of the renderer.

`DebugCubeRenderer` is still in the codebase, gated on
`HorizonConfig.EnableDebugCube` (default false). Flip it on whenever you
want to re-validate the rendering pipeline.

## MeshData contract

From `MeshData.cs:662-689` and the implementation of `UploadMesh` in
`ClientPlatformWindows.cs:2948-3149`.

### Constructor

```csharp
public MeshData(
    int capacityVertices,
    int capacityIndices,
    bool withNormals = false,
    bool withUv      = true,
    bool withRgba    = true,
    bool withFlags   = true);
```

The third arg is `withNormals`, not `withUv`. Calling
`new MeshData(verts, idx, false)` therefore allocates
`xyz / Uv / Rgba / Flags` and leaves `Normals` null. If your custom
shader only reads `xyz`, pass `false` for the trailing three to skip the
allocations:

```csharp
new MeshData(verts, idx, withNormals:false, withUv:false,
             withRgba:false, withFlags:false);
```

### Attribute slot assignment

`UploadMesh` walks `xyz, Normals, Uv, Rgba, Flags` in that order and
binds each non-null buffer to the next free GL attribute slot. Null
buffers are skipped and slot numbering shifts down by one. So:

| Allocated arrays      | Slot 0 | Slot 1 | Slot 2 | Slot 3 |
|-----------------------|--------|--------|--------|--------|
| xyz only              | xyz    | -      | -      | -      |
| xyz + Normals         | xyz    | Normals| -      | -      |
| xyz + Uv + Rgba       | xyz    | Uv     | Rgba   | -      |
| xyz + Normals + Uv    | xyz    | Normals| Uv     | -      |

Your shader's `layout(location=N) in ...` declarations must match this
layout. If you forget and request location 1 for normals while leaving
`Normals` null, you'll be reading whatever the next allocated array
happens to be.

### Direct field assignment is fine

Despite what the example mods suggest (which all use helpers like
`QuadMeshUtil.GetCustomQuadModelData` or `TesselatorManager`), you
*can* construct a MeshData by assigning `xyz`, `Indices`,
`VerticesCount`, `IndicesCount` directly. The engine itself does this
in `ModSystemMeasuringRope.cs:64-67`. `UploadMesh` reads
`VerticesCount * 3` for the xyz buffer size and `IndicesCount` for the
index buffer size — *not* the array lengths.

## World-space render protocol

From `WireframeCube.cs:54-75`. Every engine-internal world-space
renderer follows this shape:

```csharp
// Per-frame, in OnRenderFrame:
EntityPlayer entity = capi.World.Player.Entity;
mvMat.Identity()
     .Set(capi.Render.CameraMatrixOrigin)
     .Translate(worldX - entity.CameraPos.X,
                worldY - entity.CameraPos.Y,
                worldZ - entity.CameraPos.Z);

shaderProg.Use();
capi.Render.GLEnableDepthTest();
capi.Render.GLDepthMask(true);            // depth-write on if you need
capi.Render.GlToggleBlend(true);          //   self-occlusion
shaderProg.UniformMatrix("projectionMatrix",
                         capi.Render.CurrentProjectionMatrix);
shaderProg.UniformMatrix("modelViewMatrix", mvMat.Values);
capi.Render.RenderMesh(meshRef);
shaderProg.Stop();
```

### Critical do's and don't's

- **Don't combine MVP** into one uniform — pass `projectionMatrix` and
  `modelViewMatrix` separately. Engine shaders all do this; matching the
  convention saves you a lot of "why isn't anything rendering" pain.

- **Don't translate by absolute world coordinates.** `CameraMatrixOrigin`
  is documented as "with player positioned at 0,0,0" and is the
  high-precision view matrix for entities/items. To place your geometry,
  translate by `worldPos - cameraPos`. Translating by absolute
  `worldPos` puts your mesh ~500,000 blocks outside the frustum on a
  Portland-shifted world (we hit this exactly).

- **Don't do a "stop the current shader, use ours, restore" dance.**
  None of the engine renderers do this. Just `Use()` → render →
  `Stop()`. The dance correlated with rendering failures in our debug
  session, although we never isolated exactly why.

- **Pick the right stage.** `Opaque` for world-space geometry,
  `Ortho` for screen-space HUD/overlays. `Ortho` uses a GUI ortho
  projection matrix that's incompatible with a world-space view
  matrix; mixing them silently produces nothing on screen.

## Depth buffer interaction with chunks

This is where most of the iteration on `HorizonRenderer` went, and the
trade-offs aren't documented anywhere we found.

### Problem 1: the far plane is sized for chunks

The engine's `CurrentProjectionMatrix` is built with a far plane sized
for the player's chunk render distance — a few km. Geometry beyond that
gets clipped against `clip_z > clip_w` and isn't drawn.

This manifests as a peculiar visual symptom on a wide LOD mesh:
**distant peaks shrink when you look directly at them, and grow when
you look off-axis.** A peak's view-space depth is maximal along the
line of sight, so the most of it gets clipped when you face it; from an
oblique angle the same peak's view-space depth is smaller and more of
it survives clipping. It looks like the silhouette is "breathing" with
camera rotation.

The fix: in the vertex shader, clamp `clipPos.z` to stay inside the
far plane regardless of true depth:

```glsl
clipPos.z = min(clipPos.z, clipPos.w * 0.99999);
```

`xy` is untouched, so the screen-space silhouette is correct.

### Problem 2: a uniform z-override breaks chunk ordering

A blanket `clipPos.z = clipPos.w * 0.999` (what we tried first) does
fix the far-plane issue, but it gives every LOD pixel a smaller (closer)
depth value than chunks at moderate distances. Result: LOD overdraws
chunks. We hit this concretely with the eastern shore across the
Willamette — chunks at ~500m have natural NDC depth ~0.9998, our forced
0.999 was smaller, so LOD won the depth test and the eastern shore
disappeared.

You can't simply bump the constant to 0.99999 either: that fixes
chunk-LOD ordering but leaves all LOD pixels at the same depth, which
breaks LOD-internal self-occlusion (near-LOD doesn't cover far-LOD,
producing a "see through the near terrain" effect).

### Problem 2 fix: bias + clamp

Use natural perspective depth for proper LOD self-occlusion, add a
small uniform bias so LOD always loses to chunks at the same world
position, and clamp at the far end to avoid far-plane clipping:

```glsl
vec4 viewPos = modelViewMatrix * vec4(vertex, 1.0);
vec4 clipPos = projectionMatrix * viewPos;
clipPos.z += clipPos.w * 0.0001;                  // bias: lose to chunks
clipPos.z = min(clipPos.z, clipPos.w * 0.99999);  // clamp: never far-clip
gl_Position = clipPos;
```

What this achieves:

- LOD within the original frustum has natural depth → correct
  self-occlusion (near covers far).
- LOD vs chunks at the same world position: the +0.0001*w bias makes
  LOD lose the depth test, so chunks always win when they're present.
- LOD beyond the original far plane: clamped to 0.99999*w. All such
  pixels share that depth and z-fight among themselves, but no chunks
  render out there so the conflict is bounded to LOD-vs-LOD flicker
  in the very far distance.

### What we did NOT solve

- **LOD-vs-LOD z-fight beyond the chunks' far plane.** All clamped to
  0.99999*w. Visible as flicker in the most distant hills if you look
  for it. Fixing it cleanly would need a monotonic-but-tiny depth
  remap (e.g. `[0.99999, 0.999999]`), but the depth-buffer precision
  in that range can't distinguish enough vertices.

- **Silhouette discreteness from coarse vertex spacing.** Sub-vertex
  jitter as the camera rotates is intrinsic to a single-resolution
  mesh. Empirically, halving spacing (32m → 16m → 4m) did *not*
  visibly improve perceived jitter on Portland-scale terrain. The
  real fix is multi-resolution chunked LOD (denser near the camera,
  coarser far away), which is the natural next architectural step.

- **Alpha-blend interaction with depth.** The near-cutoff fade-in
  (`smoothstep(256, 768, vCameraDist)`) uses real alpha blending. With
  depth-write on, semi-transparent pixels still write depth, which can
  cause subtle artifacts at the fade boundary. Acceptable for now.

## Diagnostic commands

- `.debug renderers` confirms your IRenderer is registered.
- `.debug wireframe` forces wireframe of all meshes; isolates "mesh is
  uploaded but the shader is broken" from "the mesh isn't drawing at
  all."
- `.debug normalview` visualizes vertex normals (if you have any).

## Source pointers

| File                                                          | Why it matters                                               |
|---------------------------------------------------------------|--------------------------------------------------------------|
| `/tmp/vs-decomp/VSAPI/Vintagestory.Client.NoObf/WireframeCube.cs:54-75` | canonical world-space custom mesh render pattern  |
| `/tmp/vs-decomp/VSLib/Vintagestory.Client.NoObf/ClientPlatformWindows.cs:2948-3149` | UploadMesh implementation; attribute slot logic |
| `/tmp/vs-decomp/VSLib/Vintagestory.Client.NoObf/ClientPlatformWindows.cs:971-1001` | RenderMesh implementation                       |
| `/tmp/vs-decomp/VSAPI/Vintagestory.API.Client/MeshData.cs:662-689` | constructor signatures and what each flag allocates       |
| `/tmp/vs-decomp/VSSurvival/Vintagestory.GameContent/ModSystemMeasuringRope.cs:64-67` | proof that direct xyz/VerticesCount field assignment is supported |
| `topo-horizon/src/DebugCubeRenderer.cs`                       | the bisect probe; enable with `EnableDebugCube: true`        |
| `topo-horizon/src/HorizonRenderer.cs`                         | DEM-input renderer (`DataSource=dem`); the Phase 0 prototype |
| `topo-horizon/src/ChunkLodRenderer.cs`                        | M1 heightmap renderer (`DataSource=summaries`); still in use until M1 retires (M2.7) |
| `topo-horizon/src/VoxelLodRenderer.cs`                        | M2.5a-ii voxel renderer (`DataSource=voxel`); the current end-state |
