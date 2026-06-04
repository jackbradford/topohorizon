using System;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace RealisticWorlds.Topo
{
    /// <summary>
    /// VS cools temperature with altitude by (Y - seaLevel)/1.5 in the
    /// Climate.Get*AdjustedTemperature* methods (~157 C/km via the 4.25 byte
    /// scale). That suits VS's compressed worlds, but on real 1 m terrain it
    /// freezes everything above ~150 m → snow/gravel hills. This Harmony patch
    /// replaces the 1.5 divisor with <see cref="LapseDivisor"/> (from topo.json
    /// AltitudeTempLapseDivisor) so the lapse is gentle: forested foothills,
    /// snow only on high peaks. Server-side worldgen — drives snow/gravel/biome.
    /// (The client colormap shader hardcodes 1.5; that only affects map colors.)
    /// </summary>
    public class ClimateLapsePatch : ModSystem
    {
        /// <summary>The /1.5 replacement; set from config before worldgen, read
        /// live by the prefixes. 1.5 reproduces vanilla.</summary>
        public static float LapseDivisor = 15f;

        private const float TSC = 4.25f;   // == Climate.TemperatureScaleConversion
        private Harmony harmony;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;
        public override double ExecuteOrder() => 0.04;   // before worldgen passes

        public override void StartServerSide(ICoreServerAPI api)
        {
            if (harmony == null)
            {
                harmony = new Harmony("iwrwtopo.climatelapse");
                harmony.PatchAll(typeof(ClimateLapsePatch).Assembly);
            }
            api.Logger.Notification(
                "[IWRWTopo] altitude-temp lapse patched: divisor 1.5 -> {0:0.##} (~{1:0.#} C/km)",
                LapseDivisor, 1000f / (LapseDivisor * TSC));
        }

        public override void Dispose()
        {
            harmony?.UnpatchAll("iwrwtopo.climatelapse");
            harmony = null;
        }

        [HarmonyPatch(typeof(Climate), nameof(Climate.GetScaledAdjustedTemperature))]
        private static class PatchInt
        {
            private static bool Prefix(int unscaledTemp, int distToSealevel, ref int __result)
            {
                __result = Math.Clamp(
                    (int)(((float)unscaledTemp - (float)distToSealevel / LapseDivisor) / TSC) - 20, -20, 40);
                return false;
            }
        }

        [HarmonyPatch(typeof(Climate), nameof(Climate.GetScaledAdjustedTemperatureFloat))]
        private static class PatchFloat
        {
            private static bool Prefix(int unscaledTemp, int distToSealevel, ref float __result)
            {
                __result = Math.Clamp(
                    ((float)unscaledTemp - (float)distToSealevel / LapseDivisor) / TSC - 20f, -20f, 40f);
                return false;
            }
        }

        [HarmonyPatch(typeof(Climate), nameof(Climate.GetScaledAdjustedTemperatureFloatClient))]
        private static class PatchFloatClient
        {
            private static bool Prefix(int unscaledTemp, int distToSealevel, ref float __result)
            {
                __result = Math.Clamp(
                    ((float)unscaledTemp - (float)distToSealevel / LapseDivisor) / TSC - 20f, -50f, 40f);
                return false;
            }
        }

        [HarmonyPatch(typeof(Climate), nameof(Climate.GetAdjustedTemperature))]
        private static class PatchAdjusted
        {
            private static bool Prefix(int unscaledTemp, int distToSealevel, ref int __result)
            {
                __result = (int)Math.Clamp((float)unscaledTemp - (float)distToSealevel / LapseDivisor, 0f, 255f);
                return false;
            }
        }
    }
}
