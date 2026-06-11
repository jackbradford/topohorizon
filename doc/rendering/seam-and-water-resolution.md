# Clipmap LOD — real↔LOD seam & water resolution (R4f–R17)

*Last updated: 2026-06-10. Companion to `clipmap-renderer-p4c.md` (renderer work log
R1–R4e) and `../planning.clipmap-horizon.md` (M3 design). Milestone tag:
`m3-clipmap-r15` (+ colour pass R16–R17).*

## 1. Scope

How the visible boundary between the **real chunks** and the **clipmap LOD horizon**
— and every water artifact at/near it — was diagnosed and fixed. The starting point
(R4e) had: a grey "fog" band in distant forests, a hard circular real→LOD edge, and
several water problems (pale band, x-ray "tunnel networks", lighter screen-locked
patches, blocky see-through coasts). The end state (R17) reads as continuous terrain
and water out to the ~48 km horizon.

All fixes are **client-side** except the one pyramid rebuild (R6 void-fill). The LOD
itself renders opaque, blend-off, in the `Opaque` stage.

## 2. The core finding — VS fades its loaded-chunk EDGE

The seam looked bad not because of the LOD but because **VS deliberately fades the
outer edge of the loaded real-chunk region**, and that fade fought the LOD behind it.
The fade lives in the engine's chunk shaders (`assets/game/shaders/`):

- **`chunkopaque.vsh`** — `rgba.a = clamp(17.0 - 20.0*length(worldPos.xz)/viewDistance + …)`.
  Real terrain alpha starts dropping at ~80 % of view distance and is `discard`ed by
  ~85 %.
- **`chunkopaque.fsh`** — the `HaxyFade` sky-colour tint, which the engine enables
  **only on the foliage / OpaqueNoCull pass** (`HaxyFade=1`) and not on the solid
  pass (`HaxyFade=0`). That asymmetry is why the grey band was **forest-specific**.
- **`chunkliquid.vsh`** — `fresnel = min(fresnel, clamp(20*(1.05 - d/viewDistance) - 5 …))`.
  The water analog: caps water's fresnel→alpha by distance, fading it out by ~0.8·vd.

Key consequence we kept relearning: **where real chunks render fully opaque the LOD
transition looks clean; only the faded edge ring looks wrong.** jack's "watch the
world populate on join" was the decisive diagnostic — you can literally see the real
terrain expand outward and overrun the LOD.

## 3. How we patch the engine shaders

We re-patch VS's own compiled chunk shaders at load (gated by
`LodPatchTerrainEdgeFade`, default true, clipmap-only):

- Fetch via **`capi.Render.GetEngineShader(EnumShaderProgram.Chunkopaque / Chunkliquid)`**.
  `GetProgramByName("chunkopaque")` is **always null** — the enum overload of
  `RegisterShaderProgram` never populates the by-name table.
- **Apply lazily in `OnRenderFrame`** (one-shot flag), not in the renderer ctor: the
  ctor runs before the engine compiles its shaders, and the `ReloadShader` event does
  **not** fire on initial world load. Re-apply on `ReloadShader` (it disposes +
  rebuilds the program). `ShaderProgram.Compile()` does not re-read from file, so a
  `.Code` string-replace sticks.
- **Shaders must be ASCII.** A single non-ASCII byte (an em dash `—` in a GLSL
  comment) makes the shader fail to compile → client crash on join. Bit us twice;
  see `feedback_shader_ascii_only` memory.

## 4. Changelog (R4f–R17)

Grep the startup stamp `[TopoHorizon] client build R<x> …` to confirm the loaded dll.

| round | commit | change |
|---|---|---|
| R4f | `50f1070` | patch `chunkopaque.vsh` fade → `rgba.a = 1.0` (kills the discard **and** the grey `HaxyFade` tint, since its fsh block gates on `rgba.a < 0.999`) |
| R4g | `aa4575d` | apply the patch lazily per-frame (ReloadShader doesn't fire on initial load) |
| R4h | `2cc47ec` | fetch via `GetEngineShader`, not `GetProgramByName` (engine programs aren't in the by-name table) |
| R5  | `f4f5b5d` | Bayer-4×4 **dither cross-fade** of the real land edge into the LOD (opaque land needs a dither) |
| R6  | `77834ba` | water edge cross-fade + **downsample void-fill** (fold levels ≥1); needs a pyramid rebuild |
| R7  | `0c667b8` | match real-water fog to LOD clarity (kill the pale band) |
| R8  | `3b31428` | stop over-patching water — revert to stock `chunkliquid` + colour-fog only (the dither caused screen-locked patches; the vsh fog-scale thinned shallow-coast alpha → blocky bottoms) |
| R9  | `f5465a3` | cull underwater LOD beneath real water (first cut, by a sea-level Y test) |
| R10 | `4689691` | render real water **opaque to its loaded edge** (drop `chunkliquid` fresnel cap) — like the patched land |
| R11 | `8ac89a6` | **void-fill the level-0 LOD ring** at mesh time (the fold only fills levels ≥1; level 0 = raw chunk columns with real caves = the x-ray) |
| R12 / R12b | `055d029` / `d9a281a` | fix the underwater-cull seaLevel off-by-one (surface face is at exclusive `TopY` = seaLevel+1); ASCII-fix a crash |
| R13 | `c41b78a` | `/clipstat` exposes viewDist / nearCut / overlap / cull on / frac / waterCutoff / seaLevel (diagnostic) |
| R14 | `f1af0ba` | **cull LOD water by column TAG** (mesher flags bit 12 = top block liquid), not by elevation — works for upland water |
| R15 | `870481e` | default `lodWaterCutoffFrac` → 0.8 (lands the cull on the real-water edge) |
| R16 | `36a88d2` | tunable `lodWaterColorHex` (the colour pass) |
| R17 | `c52d90f` | default `lodWaterColorHex` → `215044` (dark teal, matches real water at distance) |

## 5. Artifacts → root cause → fix

| symptom | root cause | fix |
|---|---|---|
| Grey "fog" band in distant **forests** | `HaxyFade` sky-tint on the foliage pass, in the real-chunk edge fade | R4f: `rgba.a = 1.0` skips the tint |
| Hard circular real→LOD **land** edge | the loaded disc is radial (`frustumCuller.ViewDistanceSq`) and VS never loads corner chunks; with the fade gone it's a hard ring | R5: Bayer dither cross-fade into the LOD over the outer `LodEdgeFadeBlocks` |
| Pale/blue water **band** at the seam | water's own grazing-angle distance fog, hazing the fading real water | R7→R8: scale only the *colour* fog (`chunkliquid.fsh applyFog`) by `lodFogScale`; leave alpha stock |
| Blocky **see-through coasts** | R7 scaled the whole `fogAmount` incl. the alpha term → thinned shallow-water alpha | R8: colour-fog only, alpha untouched |
| **X-ray "tunnel networks"** over water/terrain | the clipmap's innermost ring is **level 0 = raw chunk columns**, which carry real underground caves; the fold's void-fill only covers levels ≥1 | R6 (fold) + **R11** (level-0 `FillVoids` at mesh time) |
| Screen-locked lighter **patches** (early theory) | the Bayer dither over transparent water | R8: drop the water dither (transparent water cross-fades via its own alpha) |
| Triangular **overlap patches** (real water tinted by LOD) | as real chunks load outward they overrun the LOD; the transparent real water reveals the opaque LOD water under it. R9's cull missed it (seaLevel off-by-one + this water sits at Y112–113, above sea level) | **R14**: cull LOD **water columns** (tag, any elevation); **R15**: `frac 0.8` to land on the real edge |
| "Missing terrain" **gap** at the water seam | cull radius (`frac 1.0`) overshot the real-water edge (frontier ends ~0.8·viewDist) | R15: default `frac 0.8` |
| LOD water slightly wrong **colour** (the ring) | LOD water is a flat mesh colour, no fresnel/animation | R16–R17: `lodWaterColorHex` (default `215044`) |
| Square shadow on flat water | **vanilla** VS shadow-map cascade boundary — NOT ours (our LOD samples no shadow map) | n/a (out of scope) |

## 6. Config knobs (client `topohorizon.json`)

| key | default | what |
|---|---|---|
| `lodPatchTerrainEdgeFade` | true | master switch for the engine edge-fade shader patch |
| `lodEdgeFadeBlocks` | 80 | width of the land dither cross-fade band |
| `lodFogScale` | 0.6 | LOD (and matched real-water) distance-fog clarity (1.0 = VS-matched grey, 0 = none) |
| `lodCullUnderwaterInDisc` | true | cull LOD water columns where real water covers them |
| `lodWaterCutoffFrac` | 0.8 | cull radius as a fraction of view distance; tune to the real-water edge (too high = gap ring, too low = patches) |
| `lodWaterColorHex` | `215044` | flat LOD water colour (hex RGB; "" = auto). Baked into the mesh → re-applies on **reconnect**, not reload-shaders |

`/clipstat` prints the live values (viewDist, nearCut, overlap, underwaterCull, frac,
waterCutoff, seaLevel) — start there when something looks off.

## 7. Mesh-side mechanics

- **Void-fill** (`LodColumnDownsampler`): a distant LOD is only seen from outside, so
  interior air gaps serve no purpose — and the cuboid mesher's wall-culling turns them
  into see-through tunnels. `DownsampleTo` fills the fold (levels ≥1); `FillVoids` fills
  a level-0 grid per-column at mesh time. Only adds solid *below* the surface, so the
  silhouette / "LOD not taller than real" property is unchanged.
- **Water-column tag** (`LodColumnMesher`): a column whose **topmost** segment is liquid
  gets flags **bit 12** on all its vertices (whole column = water surface + lakebed).
  Liquid ids are resolved once on the main thread (`WarmColors`), read-only after. The
  shader culls `vWaterCol > 0.5 && vXZDist < waterCutoff` — elevation-independent, so it
  works for sea-level *and* upland water.

## 8. Status & what's left

**Done:** the real↔LOD seam and all water artifacts. Land/forest seam clean, no grey
fog, no x-ray, water edge clean, no overlap patches/gap, LOD water colour matched.

**Not in this arc (next LOD polish):** the **terrain look** — flat vertical faces on
coarse hills and grainy distant terrain. That arc has its own plan in
`terrain-look-plan.md` (height-mesh + decoupling the categorical fold's appearance
channels). P4b server streaming (multiplayer) and P5 far-depth pass remain deferred.
See `clipmap-renderer-p4c.md §open-items`.
