using System;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace TopoHorizon
{
    /// <summary>
    /// Guards the two vanilla worldgen sites that NRE during a Vegetation-pass
    /// LOD peek, so the LOD ring can be peeked at <c>UntilPass=Vegetation</c>
    /// (trees in distant detail-0) without the ~33k NRE cascade that forced
    /// <c>LodPeekPass=Terrain</c>. See doc/notes.vegetation-peek-nre.md.
    ///
    /// Both NREs are vanilla missing-null-checks, reached only when a peek's
    /// BlockAccessor can't resolve context the generators assume:
    ///   • <c>ForestFloorSystem.CreateForestFloor</c> — <c>GetClimateAt(pos)</c>
    ///     is null at region boundaries during a peek; the next line derefs
    ///     <c>climateAt.Temperature</c> with no guard (the very next method,
    ///     GenPatches, DOES guard it). The forest floor is ground-cover
    ///     decoration AROUND an already-placed tree (shrubs skip it via
    ///     skipForestFloor), so skipping it loses moss/ferns, not the canopy.
    ///   • <c>BlockFruitTreeBranch.TryPlaceBlockForWorldGen</c> —
    ///     <c>GetBlockEntity</c> is null in a peek (peeks don't spawn block
    ///     entities) → <c>TreeType</c> derefs null. Fruit trees are rare.
    ///
    /// A Harmony FINALIZER swallows ONLY <see cref="NullReferenceException"/>
    /// (re-throws anything else) at each site. Catching it at the source stops
    /// it propagating to VS's pass runner, which would otherwise abort the rest
    /// of that column's vegetation — so we keep MORE trees, not fewer.
    ///
    /// Safe to leave always-on: in normal full chunk gen the context is present,
    /// GetClimateAt is non-null, no NRE is thrown, and the finalizer no-ops. It
    /// only acts during vegetation peeks. Patched by reflection, so there's no
    /// compile-time dependency on VSSurvivalMod or its internal types.
    /// </summary>
    public class VegetationPeekGuard : ModSystem
    {
        /// <summary>Count of peek NREs swallowed — the test signal that the
        /// guard is actually firing (vs. the NRE simply not occurring).</summary>
        public static long Swallowed;

        private static readonly string[] Targets =
        {
            "Vintagestory.ServerMods.ForestFloorSystem:CreateForestFloor",
            "Vintagestory.GameContent.BlockFruitTreeBranch:TryPlaceBlockForWorldGen",
        };

        private Harmony harmony;
        private long lastLogged;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

        public override void StartServerSide(ICoreServerAPI api)
        {
            harmony = new Harmony("topohorizon.vegpeekguard");
            var fin = new HarmonyMethod(typeof(VegetationPeekGuard)
                .GetMethod(nameof(SwallowNre), BindingFlags.Static | BindingFlags.NonPublic));

            int patched = 0;
            foreach (var target in Targets)
            {
                var m = AccessTools.Method(target);
                if (m == null)
                {
                    api.Logger.Warning("[TopoHorizon] VegetationPeekGuard: target not found: {0}", target);
                    continue;
                }
                harmony.Patch(m, finalizer: fin);
                patched++;
            }
            api.Logger.Notification(
                "[TopoHorizon] VegetationPeekGuard: patched {0}/{1} vegetation-peek NRE sites",
                patched, Targets.Length);

            // Surface the swallow count periodically so a test run can see it fire.
            api.Event.RegisterGameTickListener(_ =>
            {
                long n = Interlocked.Read(ref Swallowed);
                if (n != lastLogged)
                {
                    api.Logger.Notification("[TopoHorizon] VegetationPeekGuard: swallowed {0} peek NREs", n);
                    lastLogged = n;
                }
            }, 30000);
        }

        // return null → swallow the pending exception; return it → let it propagate.
        // Swallow ONLY NREs (the peek-context nulls); a real bug must still surface.
        private static Exception SwallowNre(Exception __exception)
        {
            if (__exception is NullReferenceException)
            {
                Interlocked.Increment(ref Swallowed);
                return null;
            }
            return __exception;
        }

        public override void Dispose()
        {
            harmony?.UnpatchAll("topohorizon.vegpeekguard");
            harmony = null;
        }
    }
}
