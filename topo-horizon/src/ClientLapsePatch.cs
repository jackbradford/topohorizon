using System;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Client;

namespace TopoHorizon
{
    /// <summary>
    /// CLIENT-side altitude-temperature lapse correction (standalone, opt-in).
    ///
    /// VS cools temperature with altitude by (Y - seaLevel)/1.5 (~157 C/km) in
    /// Climate.GetScaledAdjustedTemperature*. A server that runs a gentler lapse for
    /// real 1 m terrain (e.g. the Topo worldgen mod's AltitudeTempLapseDivisor) patches
    /// the SERVER only -- so the CLIENT still renders temperature, snow and grass colour
    /// with the stock 1.5, and distant hills look frozen even though the server's climate
    /// is warm (13 C at sea level, -20 C at Y300 = vanilla 157 C/km, not the server's).
    /// This installs the SAME lapse on the client so its visuals match the server.
    ///
    /// DECOUPLED: no dependency on any worldgen mod -- it just mirrors whatever divisor
    /// you put in <see cref="HorizonConfig.ClientAltitudeTempLapseDivisor"/>. 0 (default)
    /// = OFF: leave the client at VS vanilla, so topo-horizon stands alone on a normal
    /// world. Set it EQUAL to the server's divisor (e.g. 36) to match. Client-only:
    /// the server keeps applying its own lapse, so the two never double-patch.
    /// </summary>
    public class ClientLapsePatch : ModSystem
    {
        // 1.5 = vanilla; overwritten from config when enabled. Read live by the prefixes.
        public static float LapseDivisor = 1.5f;
        private const float TSC = 4.25f;   // == Climate.TemperatureScaleConversion
        private Harmony harmony;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

        public override void StartClientSide(ICoreClientAPI api)
        {
            double div = HorizonConfig.Load(api).ClientAltitudeTempLapseDivisor;
            if (div <= 0) return;   // OFF -> stand alone, no patch (client stays vanilla 1.5)
            LapseDivisor = (float)div;
            harmony = new Harmony("topohorizon.clientlapse");
            harmony.PatchAll(typeof(ClientLapsePatch).Assembly);   // only the patch classes below carry [HarmonyPatch]
            api.Logger.Notification(
                "[TopoHorizon] CLIENT altitude-temp lapse patched: divisor 1.5 -> {0:0.##} (~{1:0.#} C/km)",
                LapseDivisor, 1000f / (LapseDivisor * TSC));
        }

        public override void Dispose()
        {
            harmony?.UnpatchAll("topohorizon.clientlapse");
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
