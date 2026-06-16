# Aerial perspective — realistic blue-shift distance tint for the LOD

**Status**: implemented 2026-06-15. Replaces the distant LOD's flat single-colour
fog blend with a physically-motivated atmospheric haze. **On by default**; toggle
and tune live with `.topohorizon aerial ...` (clipmap mode).

**TL;DR**: Real hills get bluer, softer, and lower-contrast the farther away they
are — Leonardo's "perspective of disappearance," caused by air scattering blue
light into the sightline (airlight) while extinguishing the hill's own light. The
old LOD fog just mixed everything toward one grey/sky colour with a hard 250 m
distance clamp, so a 14 km peak and a 2 km ridge hazed almost identically and
never went *blue*. This feature models the real effect per colour channel over the
true, unclamped distance, so the horizon now reads with correct depth.


## The physics it encodes

Two coupled effects, both per-RGB-channel:

1. **Extinction.** Light reflected off distant terrain is scattered/absorbed out
   of the beam on its way to the eye. Rayleigh scattering goes as `lambda^-4`, so
   blue is removed ~4-5x faster than red. Transmittance along a path of length `d`:

   ```
   T_channel = exp(-beta_channel * d * density)        beta_blue >> beta_red
   ```

2. **Inscattered airlight.** Skylight scattered *into* the sightline adds a bluish
   veil that grows with path length. Single-scatter compositing:

   ```
   out = litRgb * T + airColor * (1 - T)               per channel
   ```

Because `beta_blue` is largest, a terrain fragment loses its own colour fastest in
blue *and* gains airlight fastest in blue — so a green-brown hill at distance
converts to blue-grey, smoothly graduated with range. That graduation is the depth
cue flat fog can't produce.

### Height falloff (haze pools low)

Atmospheric/aerosol density falls off exponentially with altitude (scale height
~1.2 km). The optical depth is scaled by

```
densH = exp(-(avgY - baseY) * heightFalloff)           avgY = (camY + fragY)/2
```

so a valley floor hazes more than the summit above it. For Council Crest (328 m
above sea) this makes the summit read ~24% clearer than the river plain in front
of it — the exact cue that makes a peak "stand out" from its base.

### True, unclamped path length

The old fog clamped distance at 250 m (VS gameplay fog), so the entire horizon past
the seam sat at one fog level. Aerial perspective uses the **true slant range**

```
dist = sqrt(vXZDist^2 + (vWorldY - camY)^2)            no clamp
```

which is the whole point: haze must keep increasing all the way out to the 14 km+
horizon.


## Implementation

A single fragment-shader change plus per-frame uniforms — no extra passes, no
textures, no mesh rebuild. The flat-fog path is preserved verbatim and selected
when the feature is off (`aerialStrength = 0` -> bit-identical to the old look),
so this is purely additive and fully reversible at runtime.

The shader computes both the legacy `flatRgb` and the `aerialRgb` and blends:

```glsl
outColor = vec4(mix(flatRgb, aerialRgb, aerialStrength), 1.0);
```

The **airlight colour is derived each frame from the engine's `FogColor`** (so it
tracks time of day, weather, and sunset automatically) with a small blue nudge
(`tint`). Keeping it close to `FogColor` means the farthest terrain still melts
into the real sky at the horizon; the per-channel `beta` does the blue-shift work,
not the tint. At night `FogColor` is dark, so the airlight dims automatically — no
separate day/night handling.

Snow whitening is applied *before* the haze, so snowy peaks also blue-shift with
distance (correct — distant snow really does go blue).

### Defaults (physically grounded)

| Param (`config` / command)        | Default            | Why |
|-----------------------------------|--------------------|-----|
| `LodAerialPerspective` / on,off   | `true`             | feature on by default |
| `LodAerialStrength` / `strength`  | `0.2`              | subtle blue veil layered over the flat fog (1 = full, 0 = legacy). In-game-tuned |
| `LodAerialDensity` / `density`    | `0.0006` /block    | blue optical depth ~1 (T~0.37) at ~1.7 km, so the shift ramps in near-field. In-game-tuned |
| `LodAerialBeta`                   | `[0.23,0.45,1.0]`  | Rayleigh `lambda^-4` ratio (650/550/450 nm), blue=1 |
| `LodAerialTint` / `tint`          | `0.25`             | blue nudge of the airlight; far horizon still ~matches sky. In-game-tuned |
| `LodAerialHeightFalloff`/`height` | `0.00083` (1/1200) | aerosol scale height; summits poke through. 0 = uniform |
| `LodAerialBaseY`                  | `null` -> sea level| altitude of full density |


## Command surface (`.topohorizon aerial ...`, clipmap mode)

- bare `aerial` — status (strength, density + blue 1/e distance, beta, tint,
  height falloff, base Y).
- `on` / `off` — enable / disable (off = flat fog).
- `strength <0..1>` — blend over flat fog (0 also turns it off).
- `density <v>` — overall haze strength.
- `tint <0..1>` — airlight blue nudge.
- `height <falloff>` — altitude density falloff (`0` = uniform).

All are live uniforms — no shader reload, no reconnect.


## Relationship to the height illusion

This is the *opposite-direction* lever to the camera zoom in
`distant-peak-height-illusion.md`. Aerial perspective adds a realistic
**farther-away** cue (bluer, softer); the zoom (`L` / `[` / `]`) adds a
**bigger/closer** cue (narrower angle of view). They're complementary: zoom to
inspect a specific peak's true size, aerial perspective for the horizon to read
with natural depth. If a peak looks *too* hazy/distant, lower `density` (or `off`);
if you want to inspect it, zoom.

Note the haze is applied to the **LOD only** — real (near) chunks use VS's own
engine fog. The two meet at the LOD seam (~400 m), where aerial haze is ~0 by
construction, so there's no visible colour discontinuity.


## Tuning notes

- **Too blue / too far-looking** -> lower `strength` (e.g. `0.1`), `density`, or
  `tint`.
- **Not enough depth** -> raise `strength` (toward `1`) or `density` (e.g.
  `0.001`).
- **Want flat valleys to clear but keep peaks crisp** -> raise `height` falloff.
- **Faint terrain/sky edge at the horizon** -> lower `tint` toward `0` (airlight
  then matches `FogColor` exactly).
- **A/B against the old look** -> `.topohorizon aerial off` is the exact legacy
  flat fog (governed by `LodFogScale`).


## Code references (as of this change)

- Shader model — `topo-horizon/src/VoxelLodRenderer.cs` (`FragmentShaderCode`:
  the `aerial*` uniforms + the `flatRgb`/`aerialRgb` block at the end of `main`).
  Shared by both renderers; ASCII-only per the shader-ASCII rule.
- Per-frame uniforms + airlight-from-FogColor + live state —
  `topo-horizon/src/ClipmapLodRenderer.cs` (`OnRenderFrame` aerial block; fields
  near the snow block; `ToggleAerial`/`SetAerial*`/`AerialStatus`).
- Config knobs — `topo-horizon/src/HorizonConfig.cs` (`LodAerial*`).
- Command tree — `topo-horizon/src/HorizonMod.cs` (clipmap `.topohorizon aerial`).
- Defaults documented for users — `assets/topohorizon/config/topohorizon.json`.
- Voxel path: relies on the GL 0-default for `aerialStrength` (like snow), so it
  stays on the legacy flat-fog path with no change.

Related: `doc/rendering/distant-peak-height-illusion.md`,
`doc/rendering/terrain-look-resolution.md`, `doc/commands.md`.
