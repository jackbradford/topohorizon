using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace RealisticWorlds.Topo
{
    /// <summary>
    /// Gentle reimplementations of VS's altitude-lapse temperature helpers, with
    /// signatures identical to <see cref="Climate"/> so a transpiler can swap a
    /// call operand 1:1. The lapse divisor is <see cref="ClimatePatch.LapseDivisor"/>
    /// (single source of truth, finalised by TopoMod at ExecuteOrder 0.06 and read
    /// live), so these track the same value the Climate.* prefixes use.
    ///
    /// <see cref="Mark"/> emits a one-shot log the first time each method actually
    /// executes, so we can tell at runtime whether a nested (potentially inlined)
    /// redirect target really ran — see ClimateLapseTranspiler's LoadBlockLayers note.
    /// </summary>
    public static class TopoClimate
    {
        private const float TSC = 4.25f;   // == Climate.TemperatureScaleConversion

        private static readonly HashSet<string> fired = new HashSet<string>();
        private static Action<string> firedLog;

        internal static void SetFiredLog(Action<string> log) { firedLog = log; }

        private static void Mark(string tag)
        {
            lock (fired) { if (!fired.Add(tag)) return; }
            firedLog?.Invoke(tag);
        }

        /// <summary>Replacement for <see cref="Climate.GetScaledAdjustedTemperatureFloat"/>
        /// on the redirected paths. Uses our flat, latitude-free base
        /// (<see cref="ClimatePatch.BaseTempC"/>) instead of the ClimateMap's per-cell
        /// temperature byte, plus the gentle divisor instead of VS's /1.5. This makes
        /// the region one climate that varies only with elevation, AND makes the base
        /// authoritative here regardless of the (order-fragile) ClimateMap byte
        /// override -- the stored byte is ignored for temperature. distToSealevel is
        /// already relative to our datum (TerraGenConfig.seaLevel is forced to it).</summary>
        public static float ScaledAdjustedTemperatureFloatGentle(int unscaledTemp, int distToSealevel)
        {
            Mark(nameof(ScaledAdjustedTemperatureFloatGentle));
            int baseByte = Climate.DescaleTemperature(ClimatePatch.BaseTempC);
            return GameMath.Clamp(
                (baseByte - distToSealevel / ClimatePatch.LapseDivisor) / TSC - 20f, -20f, 40f);
        }

        /// <summary>Replacement for <see cref="Climate.GetAdjustedTemperature"/>: same
        /// flat base + gentle divisor, in raw 0..255 units.</summary>
        public static int AdjustedTemperatureGentle(int unscaledTemp, int distToSealevel)
        {
            Mark(nameof(AdjustedTemperatureGentle));
            int baseByte = Climate.DescaleTemperature(ClimatePatch.BaseTempC);
            return (int)GameMath.Clamp(
                baseByte - distToSealevel / ClimatePatch.LapseDivisor, 0f, 255f);
        }

        /// <summary>Replacement for <see cref="Climate.GetScaledAdjustedTemperatureFloatClient"/>
        /// (client variant, min clamp -50). Same flat base + gentle divisor. Used on
        /// the CLIENT (via the ClientWorldMap redirect) so the character-screen
        /// temperature matches the server instead of using VS's steep /1.5.</summary>
        public static float ScaledAdjustedTemperatureFloatClientGentle(int unscaledTemp, int distToSealevel)
        {
            Mark(nameof(ScaledAdjustedTemperatureFloatClientGentle));
            int baseByte = Climate.DescaleTemperature(ClimatePatch.BaseTempC);
            return GameMath.Clamp(
                (baseByte - distToSealevel / ClimatePatch.LapseDivisor) / TSC - 20f, -50f, 40f);
        }
    }

    /// <summary>
    /// Gentles VS's altitude lapse where it is applied inside worldgen hot loops.
    ///
    /// A Harmony <b>prefix</b> on the tiny <see cref="Climate"/> temperature helpers
    /// cannot reach those call sites: the JIT inlines the helpers into
    /// <c>GenSnowLayer.OnChunkColumnGen</c> / <c>GenBlockLayers.OnChunkColumnGeneration</c>,
    /// so the inlined copy runs original IL and bypasses the detour. (That is why
    /// snow persisted at ~Y200 despite the Climate.* prefixes.)
    ///
    /// A <b>transpiler</b> edits a method's IL <i>before</i> JIT, so instead we
    /// REDIRECT the <c>call</c>s to those helpers over to <see cref="TopoClimate"/>'s
    /// gentle equivalents. Redirecting a <c>call</c> (matched by <see cref="MethodInfo"/>)
    /// is immune to inlining — we change what the caller calls, not the callee — and
    /// far more version-stable than matching a float literal. The two outer targets
    /// are event-delegate methods (never inlined), so their redirect is guaranteed;
    /// <c>LoadBlockLayers</c> is nested (its <see cref="TopoClimate.Mark"/> log
    /// confirms whether it actually runs).
    ///
    /// Fail-loud, never fail-silent: an unresolved handle or a target with no temp
    /// calls leaves VS's steep <c>/1.5</c> lapse in place (snow returns, visibly)
    /// and logs it. See doc/topo-worldgen/climate-model-findings.md.
    /// </summary>
    public static class ClimateLapseTranspiler
    {
        // Redirect FROM (VS helpers). null if a signature drifted in a VS update.
        private static readonly MethodInfo SrcFloat = AccessTools.Method(
            typeof(Climate), nameof(Climate.GetScaledAdjustedTemperatureFloat));
        private static readonly MethodInfo SrcInt = AccessTools.Method(
            typeof(Climate), nameof(Climate.GetAdjustedTemperature));
        private static readonly MethodInfo SrcFloatClient = AccessTools.Method(
            typeof(Climate), nameof(Climate.GetScaledAdjustedTemperatureFloatClient));
        // Redirect TO (our gentle equivalents).
        private static readonly MethodInfo DstFloat = AccessTools.Method(
            typeof(TopoClimate), nameof(TopoClimate.ScaledAdjustedTemperatureFloatGentle));
        private static readonly MethodInfo DstInt = AccessTools.Method(
            typeof(TopoClimate), nameof(TopoClimate.AdjustedTemperatureGentle));
        private static readonly MethodInfo DstFloatClient = AccessTools.Method(
            typeof(TopoClimate), nameof(TopoClimate.ScaledAdjustedTemperatureFloatClientGentle));

        // Methods whose inlined altitude lapse we redirect, with the number of
        // Climate temp-helper calls each is expected to contain (drift detection).
        // The first three are the worldgen passes (snow layer + block/veg selection).
        // The ServerWorldMap pair is the GAMEPLAY/weather climate path:
        // getWorldGenClimateAt feeds every GetClimateAt (hence ModTemperature's
        // seasonal base, snow accumulation, and falling-snow-vs-rain), and it inlines
        // the helper too, so the Climate.* prefixes miss it -> gameplay temperature
        // would otherwise stay on VS's steep /1.5 lapse (cold hills, snow at Y200).
        // Named by string (ServerWorldMap is a non-public engine type).
        private static readonly (string typeName, string method, Type[] args, int expected)[] Targets =
        {
            ("Vintagestory.ServerMods.GenSnowLayer",   "OnChunkColumnGen",        null, 1),
            ("Vintagestory.ServerMods.GenBlockLayers", "OnChunkColumnGeneration", null, 2),
            ("Vintagestory.ServerMods.GenBlockLayers", "LoadBlockLayers",         null, 1),
            ("Vintagestory.Server.ServerWorldMap", "getWorldGenClimateAt", new[] { typeof(BlockPos), typeof(bool) }, 1),
            ("Vintagestory.Server.ServerWorldMap", "GetClimateAt",         new[] { typeof(BlockPos), typeof(int) },  1),
            // Client gameplay/HUD climate path (uses the ...FloatClient variant). These
            // run only client-side; patching them server-side is a harmless no-op (and
            // vice-versa), so the same target list arms correctly on both sides.
            ("Vintagestory.Client.NoObf.ClientWorldMap", "GetClimateAt", new[] { typeof(BlockPos), typeof(EnumGetClimateMode), typeof(double) }, 1),
            ("Vintagestory.Client.NoObf.ClientWorldMap", "GetClimateAt", new[] { typeof(BlockPos), typeof(int) }, 1),
        };

        private static readonly Dictionary<MethodBase, int> expectedByTarget =
            new Dictionary<MethodBase, int>();
        private static ICoreAPI sapi;

        /// <summary>
        /// Arm the redirect transpilers. Returns true only if every target was
        /// patched; a false return means at least one worldgen path keeps VS's steep
        /// lapse (the caller logs a warning). Never throws — each failure degrades
        /// that one path and is logged. Runs on both sides (server arms the
        /// ServerWorldMap targets, client the ClientWorldMap ones; the other side's
        /// targets patch harmlessly and never run).
        /// </summary>
        public static bool TryArm(Harmony harmony, ICoreAPI api)
        {
            sapi = api;
            if (SrcFloat == null || SrcInt == null || SrcFloatClient == null
                || DstFloat == null || DstInt == null || DstFloatClient == null)
            {
                api.Logger.Error("[IWRWTopo] lapse transpiler: a Climate/TopoClimate method handle "
                    + "did not resolve (VS API drift?); worldgen keeps VS's steep /1.5 lapse.");
                return false;
            }
            TopoClimate.SetFiredLog(tag =>
                api.Logger.Notification("[IWRWTopo] lapse redirect live: {0} (/{1:0.#})",
                    tag, ClimatePatch.LapseDivisor));

            var transpiler = new HarmonyMethod(typeof(ClimateLapseTranspiler)
                .GetMethod(nameof(Transpiler), BindingFlags.Static | BindingFlags.NonPublic));

            bool allArmed = true;
            foreach (var (typeName, method, argTypes, expected) in Targets)
            {
                var type = AccessTools.TypeByName(typeName);
                if (type == null)
                {
                    api.Logger.Error("[IWRWTopo] lapse transpiler: type {0} not found; that path "
                        + "keeps the steep lapse.", typeName);
                    allArmed = false;
                    continue;
                }
                var target = argTypes == null
                    ? AccessTools.Method(type, method)
                    : AccessTools.Method(type, method, argTypes);
                if (target == null)
                {
                    api.Logger.Error("[IWRWTopo] lapse transpiler: {0}.{1} not found; that path "
                        + "keeps the steep lapse.", type.Name, method);
                    allArmed = false;
                    continue;
                }
                expectedByTarget[target] = expected;
                try { harmony.Patch(target, transpiler: transpiler); }
                catch (Exception ex)
                {
                    api.Logger.Error("[IWRWTopo] lapse transpiler: failed to patch {0}.{1} ({2}); "
                        + "that path keeps the steep lapse.", type.Name, method, ex.Message);
                    allArmed = false;
                }
            }
            return allArmed;
        }

        // Redirect every Climate temp-helper call in the target method to the gentle
        // equivalent. Loud on drift: 0 redirects = VS changed this method (steep
        // lapse remains, snow returns); a count that differs from expected still
        // redirects what it found but warns to re-verify.
        private static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var code = new List<CodeInstruction>(instructions);
            int redirected = 0;
            foreach (var ins in code)
            {
                if (ins.Calls(SrcFloat)) { ins.opcode = OpCodes.Call; ins.operand = DstFloat; redirected++; }
                else if (ins.Calls(SrcInt)) { ins.opcode = OpCodes.Call; ins.operand = DstInt; redirected++; }
                else if (ins.Calls(SrcFloatClient)) { ins.opcode = OpCodes.Call; ins.operand = DstFloatClient; redirected++; }
            }

            expectedByTarget.TryGetValue(__originalMethod, out int expected);
            string where = (__originalMethod?.DeclaringType?.Name ?? "?") + "." + (__originalMethod?.Name ?? "?");
            if (redirected == 0)
                sapi?.Logger.Error("[IWRWTopo] lapse transpiler: {0} — no Climate temp calls found "
                    + "(VS changed this method); it keeps the steep /1.5 lapse.", where);
            else if (expected > 0 && redirected != expected)
                sapi?.Logger.Warning("[IWRWTopo] lapse transpiler: {0} — redirected {1} temp call(s), "
                    + "expected {2}; VS may have changed this method, re-verify the snow line.",
                    where, redirected, expected);
            else
                sapi?.Logger.Notification("[IWRWTopo] lapse transpiler armed: {0} ({1} temp call(s) -> gentle).",
                    where, redirected);
            return code;
        }
    }
}
