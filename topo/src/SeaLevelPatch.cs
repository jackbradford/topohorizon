using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace RealisticWorlds.Topo
{
    /// <summary>
    /// Forces VS's sea level to Topo's real datum at worldgen-init, WITHOUT
    /// modifying the IWRW core mod (so Topo runs against stock, published IWRW).
    ///
    /// IWRW's <c>CustomGenTerra</c> caches <c>seaLevel = TerraGenConfig.seaLevel</c>
    /// in its private <c>InitWorldGen()</c>. VS re-derives that datum to
    /// <c>0.431 * MapSizeY</c> when worldgen starts — after Topo's early
    /// AssetsFinalize set — so a heightmap world whose real sea sits far below it
    /// (portland2: Y110 vs ~Y427) would otherwise generate ~317 blocks off:
    /// oceans fill to the wrong height, temperature reads ~10&#176;C too warm, and
    /// ocean-fill uses the wrong datum. This Harmony prefix re-applies
    /// <see cref="SeaLevelOverride"/> to <c>TerraGenConfig.seaLevel</c> (and the
    /// world sea level) immediately before <c>CustomGenTerra</c> reads it.
    ///
    /// This replaces the old in-source <c>CustomGenTerra.SeaLevelOverride</c>
    /// patch that lived in the vendored IWRW fork. Sea-level-relative DEPOSITS,
    /// which bake the datum at their own AssetsFinalize (ExecuteOrder 0.2), are
    /// handled separately + earlier by <see cref="TopoMod"/> at 0.06.
    ///
    /// Patched MANUALLY (not via <c>PatchAll</c>, and with no class-level
    /// <c>[HarmonyPatch]</c> attribute) so it doesn't collide with
    /// <see cref="ClimateLapsePatch"/>'s assembly-wide <c>PatchAll</c>.
    ///
    /// This patch is LOAD-BEARING: a silent miss produces a wrong-datum world, so
    /// a failure to apply is logged as an error (not a graceful degrade), and the
    /// prefix logs the enforced datum on every worldgen init.
    /// </summary>
    public class SeaLevelPatch : ModSystem
    {
        /// <summary>Real sea-level datum in blocks, set by <see cref="TopoMod"/>
        /// before worldgen and read live by the prefix. null = no override
        /// (stock VS behaviour, i.e. 0.431 * MapSizeY).</summary>
        public static int? SeaLevelOverride = null;

        private static ICoreServerAPI sapi;
        private Harmony harmony;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;
        public override double ExecuteOrder() => 0.04;   // apply the patch before worldgen init

        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;
            if (harmony != null) return;
            harmony = new Harmony("iwrwtopo.sealevel");

            var target = AccessTools.Method(typeof(CustomGenTerra), "InitWorldGen");
            if (target == null)
            {
                api.Logger.Error(
                    "[IWRWTopo] sea-level patch: CustomGenTerra.InitWorldGen not found -- "
                    + "worldgen will use the WRONG sea level. Check the IWRW core version.");
                return;
            }
            try
            {
                var prefix = typeof(SeaLevelPatch).GetMethod(
                    nameof(ForceSeaLevelPrefix), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(target, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception ex)
            {
                api.Logger.Error(
                    "[IWRWTopo] FAILED to apply the sea-level patch on "
                    + "CustomGenTerra.InitWorldGen ({0}). Worldgen would fall back to VS's "
                    + "0.431*MapSizeY datum -> a wrong-sea-level world.", ex.Message);
                return;
            }
            api.Logger.Notification(
                "[IWRWTopo] sea-level patch armed on CustomGenTerra.InitWorldGen (override={0}).",
                SeaLevelOverride?.ToString() ?? "none");
        }

        public override void Dispose()
        {
            harmony?.UnpatchAll("iwrwtopo.sealevel");
            harmony = null;
        }

        // Prefix (void -> original still runs): force the datum BEFORE CustomGenTerra
        // caches seaLevel = TerraGenConfig.seaLevel, so it (and the temperature /
        // ocean-fill paths that read it) use Topo's sea level instead of 0.431*MapSizeY.
        private static void ForceSeaLevelPrefix()
        {
            if (!SeaLevelOverride.HasValue) return;
            int sl = SeaLevelOverride.Value;
            int wasTgc = TerraGenConfig.seaLevel;
            TerraGenConfig.seaLevel = sl;
            sapi?.WorldManager?.SetSeaLevel(sl);   // deposits/ocean paths that read the world datum
            sapi?.Logger?.Notification(
                "[IWRWTopo] sea-level prefix -> {0} (TerraGenConfig was {1}, world sea level now {2})",
                sl, wasTgc, sapi.World?.SeaLevel);
        }
    }
}
