# Elevation climate model — findings, decision & transpiler sketch

**Status:** design settled, not yet implemented. The elevation climate model must
**gentle VS's altitude lapse in the worldgen hot loops**, and the robust way to do
that is a **Harmony transpiler that redirects VS's temperature-helper calls to a
gentle reimplementation** — not the prefix approach (defeated by JIT inlining) and
not a pre-compensated ClimateMap (hits a hard ~Y298 ceiling, below the terrain we
care about). This doc records the decision, the math that rejects the alternatives,
a concrete transpiler + fallback sketch to gauge fragility, and the full resume
context.

Date: 2026-07-05. Branch `publish`. Feature is **uncommitted**, in `topo/src/`.

---

## 1. TL;DR

- **Goal:** replace VS's latitude climate with a two-endpoint *elevation* model
  (lowland + highland winter/summer pairs + rainfall), interpolated by height.
- **The real obstacle:** VS's climate is physically wrong for 1 m terrain. Its
  altitude lapse is a hardcoded `dist/1.5` (~157 °C/km) applied on *read*, and the
  climate byte only spans `[-20, 40] °C` at sea level. That representation cannot
  express "temperate up to 800 m" while VS applies its lapse.
- **Two dead ends:**
  - *Prefix-patch the lapse helpers* → defeated by **JIT inlining** in the hot
    worldgen loops (the helper is inlined into `OnChunkColumnGen`, bypassing the
    detour). This is why snow persisted at ~Y200.
  - *Pre-compensate the ClimateMap byte* (bake the lapse cancellation into the
    byte) → the byte **saturates at ~Y298 (188 m above sea)**, *below* Council
    Crest (Y438). Above it, snow caps and steep cooling return. Rejected — §4.
- **Decision:** keep the ClimateMap override (flatten latitude + set the sea-level
  base), keep the `Climate.*` prefixes for the *non-inlined* read paths, and add a
  **transpiler that redirects the temperature-helper `call`s in the worldgen loops
  to our gentle equivalents.** Redirecting a `call` (matched by `MethodInfo`) is
  robust to inlining and far more stable than matching an IL literal — §5, §6.
- **Result at our elevations:** with base byte 136 (12 °C) and gentle `/28.6`, the
  snow gate (`temp ≤ -10`) isn't crossed until **~Y1325** — above the Y901 summit,
  so no permanent worldgen snow; forest to the top; config honored end to end.
- **Seasons:** no, we do *not* settle for one climate per season — §7.

---

## 2. Goal and locked design decisions

Elevation climate for the Topo/Topographer mod. Locked:

1. Each endpoint is a **winter/summer temperature pair** (°C). Worldgen uses the
   **annual mean** = `(winter+summer)/2`; VS seasons ride on top for gameplay.
2. Elevation anchors **auto-derive** from the heightmap min/max, override in config.
3. **Drop latitude** — one real-world region is one climate that varies with height.
4. **Rainfall** = VS raw 0..1, interpolated lowland→highland.

Config (`topo/src/TopoConfig.cs`):
```jsonc
"climate": {
  "lowElevation": null, "highElevation": null,   // null = auto from heightmap
  "lowland":  { "tempWinterC": 4,  "tempSummerC": 20, "rainfall": 0.55 },
  "highland": { "tempWinterC": -3, "tempSummerC": 14, "rainfall": 0.80 }
}
```
Absent `climate` → legacy latitude + single lapse-divisor behaviour.

---

## 3. The core obstacle (two parts)

### 3a. VS's vertical climate is unphysical for real terrain
`Climate.GetScaledAdjustedTemperatureFloat` (VintagestoryAPI.dll):
```csharp
=> Math.Clamp((unscaledTemp - distToSealevel / 1.5f) / 4.25f - 20f, -20f, 40f);
```
`dist/1.5` ≈ **157 °C/km**. Tuned for compressed vanilla worlds; on 1 m terrain it
freezes everything above ~150 m. `Climate.DescaleTemperature(12) = 136`; the byte
spans `[-20, 40] °C` at sea level (0..255). The doc-comment notes `/1.5f` is *also*
hardcoded in `shaderinclude/colormap.vsh` — so the client tints foliage with the
same steep lapse (a separate, cosmetic front; §8).

### 3b. The Harmony-vs-inlining trap (why prefixes failed)
The snow gate reads temperature in a hot loop:
```csharp
// GenSnowLayer.OnChunkColumnGen  (delegate target — NOT inlined)
float temp = Climate.GetScaledAdjustedTemperatureFloat(byteFromClimateMap, surfaceY - seaLevel);
if (PlaceSnowLayer(i, surfaceY, j, chunks, temp)) ...
```
Snow threshold — `assets/survival/worldgen/blocklayers.json`:
```jsonc
"snowlayer": { "maxTemp": -10, "transitionSize": 3 }   // snow only where temp <= -10 (certain <= -13)
```
A Harmony **prefix** on `GetScaledAdjustedTemperatureFloat` (or on `PlaceSnowLayer`)
patches the *native code* of the callee. But the JIT **inlines** these tiny methods
into `OnChunkColumnGen`, so the inlined copy runs original IL and never hits the
detour. Inlining is call-site specific: the same helper *is* reached in
`MapLayerLandforms.GenLayer` (confirmed `_Patch1` frame) but *not* in the snow loop.
That is the whole reason snow persisted at ~Y200 despite the prefixes.

**Proof it was the snow loop, not the base:** with warm base 136 and VS's steep
lapse, `temp = -10` at `dist = 140` → **Y ≈ 250** (matches the eyeballed ~Y200). And
if the `PlaceSnowLayer` prefix had *run*, it would have floored temp at −6.6 °C at
Y200 (input clamped ≥ −20, +13.4 gentle correction) → no snow. Snow was there → the
prefix never executed → inlined.

---

## 4. Rejected: pre-compensated ClimateMap (the ~Y298 ceiling)

Idea: since Topo's terrain *is* the heightmap, we know each column's height at
region-gen; write a byte that cancels VS's lapse so the post-lapse temperature lands
on target:
```
byte(Y) = (T_target(Y) + 20)·4.25  +  (Y − seaLevel)/1.5
```
**Why it fails here:** the byte is capped at 255. Pre-compensation spends the byte's
headroom cancelling the lapse and runs out. With `T_target` sliding 12 °C @Y110 →
5.5 °C @Y901 (`T_target(Y) = 12 − 6.5·(Y−110)/791`):
```
byte = 255  →  136 + 0.632·(Y − 110) = 255  →  Y ≈ 298   (188 m above sea)
```
So full control ends at **Y ≈ 298**. **Council Crest is Y438 (328 m)** — 140 m above
the ceiling, and it is *not* the highest peak (summit ~Y901). Above Y298 the byte
pins at 255 and VS's `/1.5` takes back over:
```
saturated snow onset:  (255 − (Y−110)/1.5)/4.25 − 20 = −10  →  Y ≈ 429
```
i.e. permanent snow caps from ~Y429 up, and progressively colder above — exactly the
forested hills we must keep green. Pre-compensation cannot honor a warm highland at
900 blocks; it is a fundamental limit of VS's one-byte, fixed-lapse representation,
not an implementation detail. **Rejected for tall real-world maps.** (It would be
fine for a map whose relevant terrain is all below ~180 m above sea.)

*Escapes that don't work:* raising `TerraGenConfig.seaLevel` cooks the lowlands and
breaks water; `Climate.TemperatureScaleConversion` (4.25) rescales everything; the
`1.5` is an IL literal in the helper, not a swappable field.

---

## 5. Decision: transpiler call-redirection (+ map override + prefixes)

Three pieces, each on the lever it actually fits:

1. **ClimateMap override** (`OnMapRegionGen`, kept, simplified) — flatten VS's
   latitude and set the temperature byte to the **annual mean at sea level**
   (≈136). No pre-compensation → **no saturation**. Rainfall bits set to the
   elevation-interpolated value. Reaches the client via normal map sync.

2. **`Climate.*` prefixes** (kept) — gentle the lapse for every call site where the
   helper is **not inlined**: `MapLayerLandforms`, `GenDeposits`, and server-side
   gameplay reads (`GetClimateAt` etc.). These are correct and were never the
   problem. They do **not** double-apply with the transpiler: the transpiled loops
   call *our* method, not VS's, so the prefix on VS's method is simply not on that
   path.

3. **Transpiler** (new; replaces the defeated `PlaceSnowLayer` prefix) — in the
   worldgen hot loops, **redirect the `call Climate.Get*Temperature*` to our gentle
   reimplementation.** Because a transpiler edits the method's **IL before JIT**, and
   we retarget the delegate-target outer methods (never inlined), the redirect is
   guaranteed to take. The JIT may inline *our* replacement — fine, its body has the
   gentle formula.

**Why redirect the call, not the `1.5` literal:** the outer method's IL holds a
`call` to the helper, *not* an inlined `1.5` (inlining is post-IL). Matching a
`MethodInfo` is both possible *and* far more version-stable than a float constant.

Snow onset with this design (base 136, gentle `/28.6`): `temp = -10` at
`dist = 1215` → **Y ≈ 1325**, above the Y901 summit → no permanent snow. VS weather
still dusts the cold high ground seasonally (§7).

### Call-site census (transpile targets)
| Method | Inline-immune? | Redirects (expected count) |
|---|---|---|
| `GenSnowLayer.OnChunkColumnGen` | Yes (delegate) | `...Float` ×1 |
| `GenBlockLayers.OnChunkColumnGeneration` | Yes (delegate) | `...Float` ×1, `GetAdjustedTemperature` ×1 |
| `GenBlockLayers.LoadBlockLayers` | No (nested) | `...Float` ×1 — verify it fires (§6) |

`LoadBlockLayers` re-derives temperature for *sub-surface* strata as the column
descends; lower priority than the surface/snow calls. If it turns out inlined (so
the redirect is bypassed), the visible surface is still correct — accept, or find
its non-inlined ancestor later.

---

## 6. Transpiler + fallback sketch (to gauge fragility)

New file, roughly `topo/src/ClimateLapseTranspiler.cs` (or fold into `ClimatePatch`).
This is a **sketch**, not final code — signatures verified against the dev.7 DLLs.

```csharp
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;      // Climate
using Vintagestory.API.MathTools;   // GameMath
using Vintagestory.ServerMods;      // GenSnowLayer, GenBlockLayers

namespace RealisticWorlds.Topo
{
    /// Gentle reimplementations of VS's altitude-lapse temperature helpers.
    /// Identical signatures to Vintagestory.API.Common.Climate so a transpiler
    /// can swap the call operand 1:1. LapseDivisor is set live by ClimatePatch.
    public static class TopoClimate
    {
        public static float LapseDivisor = 28.6f;   // set from config-derived value
        private const float TSC = 4.25f;

        // one-shot "this redirect actually executed" tracking (inlining check)
        private static readonly HashSet<string> fired = new();
        private static void Mark(string tag)
        {
            lock (fired) { if (!fired.Add(tag)) return; }
            ClimatePatch.Log($"lapse redirect live: {tag} (/{LapseDivisor:0.#})");
        }

        // mirrors Climate.GetScaledAdjustedTemperatureFloat, /1.5 -> /LapseDivisor
        public static float ScaledAdjustedTemperatureFloatGentle(int unscaledTemp, int dist)
        {
            Mark(nameof(ScaledAdjustedTemperatureFloatGentle));
            return GameMath.Clamp((unscaledTemp - dist / LapseDivisor) / TSC - 20f, -20f, 40f);
        }

        // mirrors Climate.GetAdjustedTemperature
        public static int AdjustedTemperatureGentle(int unscaledTemp, int dist)
        {
            Mark(nameof(AdjustedTemperatureGentle));
            return (int)GameMath.Clamp(unscaledTemp - dist / LapseDivisor, 0f, 255f);
        }
    }

    public static class ClimateLapseTranspiler
    {
        // Source (VS) and destination (ours). Null if a signature drifted.
        static readonly MethodInfo SrcFloat = AccessTools.Method(typeof(Climate),
            nameof(Climate.GetScaledAdjustedTemperatureFloat));
        static readonly MethodInfo SrcInt   = AccessTools.Method(typeof(Climate),
            nameof(Climate.GetAdjustedTemperature));
        static readonly MethodInfo DstFloat = AccessTools.Method(typeof(TopoClimate),
            nameof(TopoClimate.ScaledAdjustedTemperatureFloatGentle));
        static readonly MethodInfo DstInt   = AccessTools.Method(typeof(TopoClimate),
            nameof(TopoClimate.AdjustedTemperatureGentle));

        /// Arm the three transpilers, but only if every method handle resolved.
        /// Returns false (caller logs + leaves vanilla lapse) if anything is null.
        public static bool TryArm(Harmony h)
        {
            if (SrcFloat == null || SrcInt == null || DstFloat == null || DstInt == null)
                return false;   // VS renamed/re-signatured a helper -> bail loudly, no half-patch

            Patch(h, typeof(GenSnowLayer),   "OnChunkColumnGen",        expected: 1);
            Patch(h, typeof(GenBlockLayers), "OnChunkColumnGeneration", expected: 2);
            Patch(h, typeof(GenBlockLayers), "LoadBlockLayers",         expected: 1);
            return true;
        }

        static void Patch(Harmony h, System.Type type, string method, int expected)
        {
            var target = AccessTools.Method(type, method);
            if (target == null) { ClimatePatch.LogLapseMiss($"{type.Name}.{method}", -1, -1); return; }
            var tr = new HarmonyMethod(typeof(ClimateLapseTranspiler),
                nameof(Transpiler));
            // stash expected/where for the transpiler via a thread-static or a
            // per-target wrapper; sketch uses a wrapper map for clarity.
            Pending = (expected, $"{type.Name}.{method}");
            h.Patch(target, transpiler: tr);
        }

        // (sketch) simple hand-off; real code would use one wrapper class per target
        static (int expected, string where) Pending;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> src)
        {
            var (expected, where) = Pending;
            var code = new List<CodeInstruction>(src);

            // Count first — mutate only on an EXACT match (all-or-nothing).
            int matches = 0;
            foreach (var ins in code)
                if (ins.opcode == OpCodes.Call && ins.operand is MethodInfo m
                    && (m == SrcFloat || m == SrcInt)) matches++;

            if (matches != expected)
            {
                ClimatePatch.LogLapseMiss(where, expected, matches);   // LOUD; leave IL untouched
                return code;                                           // -> vanilla steep lapse (visible snow)
            }

            foreach (var ins in code)
                if (ins.opcode == OpCodes.Call && ins.operand is MethodInfo m)
                {
                    if (m == SrcFloat) ins.operand = DstFloat;
                    else if (m == SrcInt) ins.operand = DstInt;
                }
            ClimatePatch.LogLapseArmed(where, matches);
            return code;
        }
    }
}
```
> Note: the `Pending` static is a sketch shortcut. Real code should give each of the
> three targets its own tiny `[HarmonyPatch(...)]` wrapper class with a hardcoded
> `expected`, so there is no shared mutable state between patches. Kept flat here to
> show the mechanism.

`ClimatePatch` gains thin log helpers (`Log`, `LogLapseArmed`, `LogLapseMiss`) over
its `sapi.Logger`, and sets `TopoClimate.LapseDivisor` from the derived value.
`StartServerSide` calls `ClimateLapseTranspiler.TryArm(harmony)` after `PatchAll`;
if it returns false, log an error and continue (vanilla lapse — snow returns, but
loud, not silent).

---

## 7. Fragility assessment (the honest gauge)

**What matches, and how stable it is**
- Match key is the **`MethodInfo` of two public VS API methods**
  (`Climate.GetScaledAdjustedTemperatureFloat`, `GetAdjustedTemperature`). These are
  public API, stable across patch releases. Renames/signature changes are caught at
  arm time (`AccessTools.Method` → null → `TryArm` bails; no half-patch).
- Per-method **expected-count assert** (1 / 2 / 1). If VS adds or removes a call in
  a target method, `matches != expected` → we **leave that method's IL untouched**
  and log loudly. All-or-nothing per method — never a half-redirect.

**Failure mode is a *visible, logged* degrade, not a silent wrong answer**
- Any miss → that path keeps VS's steep lapse → snow reappears on the hills → we see
  it immediately, and the log says exactly which method drifted.

**The one genuine runtime unknown: `LoadBlockLayers` inlining**
- The two delegate-target methods are inline-immune (guaranteed). `LoadBlockLayers`
  is nested; if the JIT inlines it into `PutLayers`, our redirect there is bypassed
  (transpilers can't see calls inside a callee). The `TopoClimate.Mark(...)` one-shot
  log tells us at runtime whether that redirect actually executes. If it never fires,
  only sub-surface strata keep the steep lapse (surface + snow already correct) —
  accept, or retarget a non-inlined ancestor later.

**Version policy**
- Pin-tested per VS build. `modinfo.json` already pins `game: 1.21.0`. On a VS
  update, the arm-time nulls + count asserts + `Mark` logs form a self-check: if any
  fire, update the transpiler before shipping.

**Net:** the fragile surface is small (two stable API `MethodInfo`s + three integer
counts), every drift is self-announcing, and the worst case degrades to today's
behaviour rather than to a silently broken world. Acceptable, given VS's climate
model gives us no non-fragile alternative for tall maps.

---

## 8. Seasons — not one climate per season

Two independent layers; only one is seasonal:
- **Worldgen** (permanent snow / block layers / vegetation) *must* use the single
  annual mean — a baked world can't be both snowy-winter and green-summer. The mean
  of the winter/summer pair goes in the byte and drives worldgen. Correct by design.
- **Gameplay/weather temperature** *is* seasonal and rides a **different, reliably
  patchable path** (the season-temperature function is not in the chunk-gen loop, so
  no inlining fight). Map the pair: **mean → worldgen + byte; spread → seasonal swing
  amplitude.**
- Bonus: once the base is right, **VS weather gives dynamic winter snow / summer melt
  for free** — the realistic Portland look (no permanent snow, occasional winter
  white on the hills) falls out of a correct base, not a snow patch.

The winter/summer pair survives intact; we just stop asking the static world to be
seasonal, which it never could be.

### 8a. Seasonal swing — IMPLEMENTED (2026-07-06)

The season path is `Vintagestory.GameContent.ModTemperature`, which subscribes to
`api.Event.OnGetClimate` and, in `updateTemperature`, does:
```
mean = climate.WorldGenTemperature                 // our gentled annual mean (elevation-correct)
amp  = |Calendar.OnGetLatitude(pos.Z)| * 65        // full peak-to-peak seasonal swing
temp = mean - amp/2 + amp*seasonFactor(yearRel, hemisphere)   // winter -> summer
temp += (dayFactor-0.5)*(18 - rainfall*13)         // day/night, coldest ~04:00
temp += yearly/daily SimplexNoise                  // natural variation
```
So the **swing is `|latitude|·32.5 °C` around the mean**, and the *only* knob is
`Calendar.OnGetLatitude` (engine default `z => 0.5` = ±16.25 °C, which freezes sea
level in winter; `GenMaps` overrides it from world config — `realistic` +
`polarEquatorDistance` gives a seed-dependent value, i.e. an uncontrolled swing).
**Key safety fact:** `OnGetLatitude` drives *only* the seasonal/day-length path — the
worldgen climate map uses `NoiseClimateRealistic`'s own latitude — so overriding it
does not disturb generation.

Wiring (in `ClimatePatch` + `TopoMod.DeriveClimateTemps`):
- `SeasonLatitude = clamp( avg(endpoint half-spreads) / 32.5 )`. For the config
  (lowland 4/20, highland −3/14) that's `avg(8, 8.5)/32.5 = 0.254` → ±8.3 °C. The
  mean already falls with elevation via the gentle lapse, and VS's swing is one value
  per column, so a single averaged amplitude reproduces both endpoints within ~0.25 °C.
- Pinned two ways for robustness: **(a)** a Harmony **prefix on `GenMaps.getLatitude`**
  returning `SeasonLatitude` (covers worldgen re-assigning the delegate; `getLatitude`
  is a delegate target, not inlined); **(b)** a direct `Calendar.OnGetLatitude` set as
  a backstop for fully-pregenerated worlds. **(b) must be deferred to
  `api.Event.SaveGameLoaded`** — `World.Calendar` is *null* at `StartServerSide`, and a
  direct set there NREs (`Failed to start system ClimatePatch`). Both read
  `SeasonLatitude` live.

Validated on a fresh world (VS 1.21/dev.7): `season swing: ±8.3C (latitude 0.254);
lowland winter 3.8/summer 20.3, highland winter −2.8/summer 13.8`, `season latitude
pinned 0.254`, no errors. Consequence: **winter freeze line ≈ Y559**; Y200 bottoms out
at ~3 °C in deep winter, so **no seasonal snow at Y200 in any season** (incl. May 1,
which is spring and warmer still). Seasonal winter snow appears above ~Y559 and melts
in summer, from VS weather.

Limitations: swing is elevation-independent (VS's model), so it fits the two endpoints
by average; latitude also drives day-length, so day-length is coupled to the chosen
0.254 (milder than real Portland); hemisphere is hardcoded northern (positive latitude)
— could be a config flag later.

### 8b. Client alignment — Universal piece, DONE (2026-07-06)
Originally the mod was Server-only, so the client (stock VS) read the synced climate
byte but applied VS's steep `/1.5` and its own default latitude → character-screen
temperature ~0 °C at Y198 and frosty foliage. Two fixes:

- **Warm synced byte (server, Stage 1).** The ClimateMap temperature-byte override was
  racing `GenMaps` (which rewrites `ClimateMap.Data` at line 300) and losing, so the
  byte the client received was VS's cold latitude value (~99–123). Moved the override
  to a **Harmony postfix on `GenMaps.OnMapRegionGen`** → deterministically 136 (12 °C),
  which syncs to the client. This alone fixed the *frost* (`colormap.vsh` line 24 frosts
  when `tempRel + seasonTemperature < 0.333`; `tempRel` = byte/255, so 0.48 → 0.53).
- **Universal client (Stage 2).** `modinfo` `side: Universal`; `ClimatePatch` loads both
  sides. A network channel (`iwrwtopoclimate`, a `[ProtoContract] ClimateParamsPacket`)
  syncs the derived params on `PlayerJoin`; the client applies the same Harmony patches
  (guarded so it's once per process — safe in singleplayer's shared process), adds the
  `ClientWorldMap.GetClimateAt` transpile targets (they redirect the `...FloatClient`
  variant to a gentle flat-base helper), and pins the client `Calendar.OnGetLatitude`.
  **Deploy the zip to BOTH server and client Mods folders.**

Validated in-game: character screen 11 °C at Y198 (matches server), foliage bright
green, May 1 reads as spring; client log shows `client climate synced` + all 7
transpilers armed client-side + `lapse redirect live: ScaledAdjustedTemperatureFloatClientGentle`.
The `colormap.vsh` elevation term (`seaLevelDist * 1.5`, line 80) is left as-is — it only
shifts season *browning* weight, and with the warm byte + our latitude it no longer reads
as frost. Diagnostic: `/topoclimate` prints the server-authoritative base + now temp.

---

## 9. Implementation plan

1. **Simplify `OnMapRegionGen`:** write byte = annual-mean-at-sea-level (drop the
   pre-compensation idea entirely); set rain bits to the elevation-interpolated rain.
2. **Add `TopoClimate` + `ClimateLapseTranspiler`** (§6). Set
   `TopoClimate.LapseDivisor` from `DeriveClimateTemps`.
3. **Keep** the four `Climate.*` prefixes (non-inlined paths). **Remove** the
   `PlaceSnowLayer` prefix (replaced by the snow transpiler). Optionally remove
   `PatchRainFall` if rain is fully baked into the byte.
4. **Instrument + fresh-world test** (§ below). Confirm via logs: arm-time
   `lapse armed` for all three targets; runtime `lapse redirect live` for
   `...Float` (snow + blockgen) — and check whether the `LoadBlockLayers` one fires.
5. Fly to **fresh** terrain (not stale spawn — §confounds), verify: no snow to the
   summit, forest up the hills, sensible F3 temp at sea level (~12 °C).

### Confounds to control before trusting a test
- **Stale savegame regions.** `gentest.vcdbs` is reused across builds;
  `MapRegionGeneration` fires once per region at first gen and the ClimateMap is
  persisted — stale cold spawn regions never update. **Always test on a fresh world**
  (`rm /tmp/iwrw-gentest/data/Saves/gentest.vcdbs*`). Chunk regen (`/wgen`) does not
  rebuild region climate.
- **"Snow" identity.** Confirm white = snow *layer* (`GenSnowLayer`) vs cold *surface
  block* (`GenBlockLayers`); both are covered by the transpiler set.

---

## 10. Resume context

### Build
```
cd /home/dev/var/repos/vs
# env: VINTAGE_STORY=~/.local/share/vintagestory ; IWRW_CORE defaults to reference/iwrw-dev7/
dotnet build topo/Topo.csproj -c Release        # -> topo/bin/Release/Topo_v0.1.0.zip
```
Refs (`Private=false`, never vendored): `IWantRealisticWorlds.dll` (dev.7, in
`reference/iwrw-dev7/`), `VintagestoryAPI`, `VSSurvivalMod`, `VintagestoryLib`,
`0Harmony`. net8.0, LangVersion 11, `AssemblyName=RealisticWorlds.Topo`,
`DebugType=none`. `modid=topographer`, `side=Server`, game 1.21.0, iwrw 1.0.0-dev.7.

### Deploy + run (isolated test rig at `/tmp/iwrw-gentest`)
```
cp topo/bin/Release/Topo_v0.1.0.zip /tmp/iwrw-gentest/data/Mods/
~/.local/share/vintagestory/VintagestoryServer --dataPath /tmp/iwrw-gentest/data
~/.local/share/vintagestory/Vintagestory        --dataPath ~/.config/vs-clients/gentest
```
- Config: `/tmp/iwrw-gentest/data/ModConfig/IWantRealisticWorlds/topo.json` (has the
  `climate` block; lowland {4,20,0.55} / highland {-3,14,0.80}).
- Heightmap: `/tmp/iwrw-gentest/data/Heightmaps/portland2.{bin,meta.json}`
  (47233×48660 @ 1 m, origin 488384,487670, sea Y110, summit ~Y901).
- Logs: `/tmp/iwrw-gentest/data/Logs/server-main.log` (grep `IWRWTopo`).

### SAFETY — do not disturb portland2 production
- **PID 444694** (`VintagestorySer…`, multi-day uptime) = **portland2 production** at
  `/mnt/jbssd001/dev/portland2`. Never kill/restart it or touch its world/pyramid/LODs.
- Killing test servers: `comm` truncates to 15 chars → process shows as
  `VintagestorySer`; `pgrep -x VintagestoryServer` (18 chars) **misses it**. Use
  `pgrep -x VintagestorySer` + filter `/proc/<pid>/cmdline` for `iwrw-gentest`. Avoid
  foreground `pkill`/`pgrep -f … | sleep` — it self-matches and kills your own shell.
- A leftover test server on the port makes a new server look like it "hangs at World
  size" — that's a port conflict, not a code hang.

### Decompiling VS (verify inlining / call sites on a VS update)
```
export DOTNET_ROLL_FORWARD=Major
ilspycmd -t Vintagestory.ServerMods.GenSnowLayer \
  ~/.local/share/vintagestory/Mods/VSSurvivalMod.dll > /tmp/vs-decompile/worldgen/GenSnowLayer.cs
# Climate lives in VintagestoryAPI.dll as Vintagestory.API.Common.Climate
```
ilspycmd 8.2 has **no IL flag**; the decompiled C# is enough to census call sites
(static calls compile to a `call` matched by `MethodInfo`). Already decompiled to
`/tmp/vs-decompile/worldgen/`: `GenSnowLayer.cs`, `GenBlockLayers.cs`, `GenMaps.cs`,
`Climate.cs`.

### Key numbers
- `TSC = 4.25`; VS lapse divisor `1.5` (~157 °C/km); portland2 `LapseDivisor ≈ 28.6`
  (~8.2 °C/km); sea datum **110** (forced via `SeaLevelPatch`; VS's own would be
  `0.431·MapSizeY ≈ 427`).
- Base byte `DescaleTemperature(12) = 136`. Snow gate `maxTemp = -10`, `transition 3`.
- Snow onset: warm base + **vanilla** lapse ≈ **Y250**; pre-comp saturates **Y298**
  then snow ≈ **Y429**; transpiler **gentle** lapse ≈ **Y1325** (above summit → none).
- `climate int = (temp<<16)|(rain<<8)|geo`.

### File map
| File | Role |
|---|---|
| `topo/src/ClimatePatch.cs` | Map override + `Climate.*` prefixes + (new) arm the transpiler; log helpers; sets `TopoClimate.LapseDivisor`. |
| `topo/src/ClimateLapseTranspiler.cs` (new) | `TopoClimate` gentle helpers + the three redirect transpilers. |
| `topo/src/TopoMod.cs` | Config/heightmap load; `DeriveClimateTemps`; sea level; ExecuteOrder 0.06. |
| `topo/src/SeaLevelPatch.cs` | Manual prefix forcing `TerraGenConfig.seaLevel` = 110. |
| `topo/src/TopoConfig.cs`, `Heightmap.cs` | Config types; `GetSurfaceElevationRange()` anchors. |

### Related
- Memory: `project-topo-climate-model`, `project-vs-topo-map`,
  `project-topo-in-game-testing`, `reference-vs-dev-env`, `reference-vs-decompile`,
  `feedback-shader-ascii-only`, `feedback-no-coauthor`, `project-portland2`.
- Docs: `doc/topo-worldgen/`, `doc/portland2/`.

### Follow-ups (after the lapse fix lands)
- ~~Gameplay seasonal swing = winter/summer spread~~ DONE (§8a): pinned via
  `Calendar.OnGetLatitude` (`GenMaps.getLatitude` prefix + `SaveGameLoaded` backstop).
- Client tint/HUD parity (Universal + sync 2 scalars, or shader edit — ASCII only).
- Strip debug scaffolding; commit (no Co-Authored-By trailer); verify vs a fresh
  portland2-style world.
