using System;
using HarmonyLib;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace RealisticWorlds.Topo
{
    /// <summary>
    /// Real-world-region climate that works WITH VS's pipeline instead of fully
    /// overriding it (option B). Two coordinated interventions:
    ///
    ///  1. <b>Climate-map override</b> (MapRegionGeneration): rewrite the region
    ///     ClimateMap's temperature byte to a single, latitude-free base value.
    ///     The ClimateMap is the one input every consumer reads (block layers,
    ///     snow, deposits, gameplay, the client HUD via sync), so setting it once
    ///     gives a uniform warm base everywhere — including the client, for free.
    ///
    ///  2. <b>Gentle altitude lapse</b> replacing VS's steep /1.5: applied on the
    ///     Climate.Get* read path (covers block layers, deposits, gameplay) and,
    ///     because the snow pass inlines that helper, also directly on
    ///     GenSnowLayer.PlaceSnowLayer.
    ///
    /// Config (lowland/highland winter+summer + rainfall + elevation anchors) is
    /// reduced by <see cref="TopoMod"/> to a sea-level base temperature and a
    /// lapse divisor, so the surface temperature runs lowland->highland by height.
    /// (Seasonal temperature still rides VS's own season handling on the warm
    /// base; worldgen snow/veg use the annual value, which is what we set.)
    ///
    /// Rainfall is interpolated lowland->highland by elevation on GetRainFall.
    /// Server-side; the map override reaches the client through normal map sync.
    /// </summary>
    public class ClimatePatch : ModSystem
    {
        public static bool Enabled = false;        // set by TopoMod when a climate block is configured
        public static float SeaLevel = 110f;       // our datum; distToSealevel is relative to this
        public static float BaseTempC = 12f;       // sea-level base temperature (latitude-free)
        public static float LapseDivisor = 28f;    // gentle /divisor replacing VS's /1.5; bigger = gentler
        public static float LowElevation = 110f, HighElevation = 1000f;
        public static float LowRain01 = 0.5f, HighRain01 = 0.7f;
        public static float SeasonLatitude = 0.25f; // pins VS's seasonal swing (|lat|*32.5 C around the mean); set by TopoMod

        private const float TSC = 4.25f;           // == Climate.TemperatureScaleConversion
        private const string ChannelName = "iwrwtopoclimate";
        private static ICoreServerAPI sapi;
        private static ICoreClientAPI capi;
        private static Harmony harmony;            // static: guard double-apply in singleplayer (shared process)
        private IServerNetworkChannel serverChannel;

        // Universal: the server owns the model; the client mirrors it (synced params
        // below) so the character-screen temperature and foliage tint match the world.
        public override bool ShouldLoad(EnumAppSide side) => true;
        public override double ExecuteOrder() => 0.04;   // before worldgen passes

        // Create Harmony + apply the Climate.* prefixes, the GenMaps postfixes, and the
        // lapse transpiler. Guarded so it runs at most once per process (StartServerSide
        // and the client sync-handler may both call it in singleplayer). Reads the
        // BaseTempC/LapseDivisor/SeasonLatitude statics live, so it's safe to apply
        // before they are finalised/synced.
        private static void ApplyPatches(ICoreAPI api)
        {
            if (harmony != null) return;
            harmony = new Harmony("iwrwtopo.climate");
            try { harmony.PatchAll(typeof(ClimatePatch).Assembly); }
            catch (Exception ex)
            {
                api.Logger.Error("[IWRWTopo] FAILED to apply the climate patch ({0}); "
                    + "climate falls back to vanilla.", ex.Message);
                harmony = null;
                return;
            }
            // Gentle the altitude lapse INSIDE the (server + client) hot loops that
            // inline VS's temperature helpers, which the Climate.* prefixes can't reach.
            if (!ClimateLapseTranspiler.TryArm(harmony, api))
                api.Logger.Warning("[IWRWTopo] lapse transpiler not fully armed; some "
                    + "paths keep VS's steep /1.5 lapse (expect frost/snow on hills).");
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;
            if (!Enabled)
            {
                api.Logger.Notification("[IWRWTopo] climate: default (VS latitude + /1.5 lapse)");
                return;
            }
            ApplyPatches(api);
            // Sync the derived params to each joining client so its (stock VS) climate
            // computation matches ours. Without this the client applies VS's steep /1.5
            // to the synced byte and shows cold temps / frosty foliage at elevation.
            serverChannel = api.Network.RegisterChannel(ChannelName)
                .RegisterMessageType<ClimateParamsPacket>();
            api.Event.PlayerJoin += OnPlayerJoin;
            // (The region climate-map temperature-byte override now runs as a Harmony
            // postfix on GenMaps.OnMapRegionGen -- see PatchClimateMapByte below -- so
            // it lands deterministically AFTER GenMaps writes ClimateMap.Data instead
            // of racing it as a MapRegionGeneration handler.)
            // Diagnostic: report the SERVER's climate at the caller's feet - the
            // annual-mean base and the seasonal now-temperature - so the real
            // server-side temperature can be inspected (the client HUD uses vanilla
            // lapse and lies at elevation). "/topoclimate".
            api.ChatCommands.GetOrCreate("topoclimate")
                .WithDescription("Report Topo's server-side climate at your position")
                .RequiresPrivilege(Privilege.controlserver)
                .RequiresPlayer()
                .HandleWith(OnTopoClimateCmd);
            // Wire the seasonal swing: VS's ModTemperature swings temperature by
            // |latitude|*32.5 C around the annual mean (our WorldGenTemperature).
            // Pin the region's latitude so that swing matches the configured
            // winter/summer spread. The GenMaps.getLatitude prefix re-pins it when
            // worldgen (re)assigns the Calendar delegate; the direct set below is a
            // backstop for fully-pregenerated worlds where worldgen init may not run.
            // Deferred to SaveGameLoaded because World.Calendar is null this early.
            api.Event.SaveGameLoaded += PinSeasonLatitude;
            api.Logger.Notification("[IWRWTopo] climate patch armed (elevation model)");
        }

        public override void Dispose()
        {
            harmony?.UnpatchAll("iwrwtopo.climate");
            harmony = null;
        }

        // CLIENT: register the sync channel and wait for the server's params. Patches
        // are applied only when the packet arrives (i.e. the server actually runs the
        // Topo climate model) so a vanilla/other server is left untouched.
        public override void StartClientSide(ICoreClientAPI api)
        {
            capi = api;
            api.Network.RegisterChannel(ChannelName)
                .RegisterMessageType<ClimateParamsPacket>()
                .SetMessageHandler<ClimateParamsPacket>(OnClimateParamsClient);
        }

        private void OnClimateParamsClient(ClimateParamsPacket p)
        {
            Enabled = true;
            BaseTempC = p.BaseTempC;
            LapseDivisor = p.LapseDivisor;
            SeaLevel = p.SeaLevel;
            LowElevation = p.LowElevation;
            HighElevation = p.HighElevation;
            LowRain01 = p.LowRain01;
            HighRain01 = p.HighRain01;
            SeasonLatitude = p.SeasonLatitude;
            ApplyPatches(capi);        // guarded: once per process
            PinClientLatitude();       // client season swing must match ours too
            capi.Logger.Notification(
                "[IWRWTopo] client climate synced: base {0:0.#}C, lapse /{1:0.#}, latitude {2:0.###} (swing ~+-{3:0.#}C)",
                BaseTempC, LapseDivisor, SeasonLatitude, SeasonLatitude * 32.5f);
        }

        // Pin the client calendar's latitude so ModTemperature's seasonal swing on the
        // client matches the server's. The GenMaps.getLatitude prefix (applied client-
        // side via PatchAll) also covers this, but the client calendar exists by the
        // time the sync packet arrives, so set it directly too.
        private void PinClientLatitude()
        {
            var cal = capi?.World?.Calendar;
            if (cal == null) return;
            cal.OnGetLatitude = (double posZ) => SeasonLatitude;
        }

        // Send the derived climate params to a joining client. The mod is
        // requiredOnClient=false, so a client without Topographer will still join;
        // guard the send so a missing client-side channel can't fault player join.
        private void OnPlayerJoin(IServerPlayer player)
        {
            try { serverChannel?.SendPacket(BuildParams(), player); }
            catch (Exception ex)
            {
                sapi?.Logger.Warning("[IWRWTopo] climate sync send to {0} failed: {1}",
                    player?.PlayerName, ex.Message);
            }
        }

        private ClimateParamsPacket BuildParams() => new ClimateParamsPacket
        {
            BaseTempC = BaseTempC,
            LapseDivisor = LapseDivisor,
            SeaLevel = SeaLevel,
            LowElevation = LowElevation,
            HighElevation = HighElevation,
            LowRain01 = LowRain01,
            HighRain01 = HighRain01,
            SeasonLatitude = SeasonLatitude,
        };

        // Pin the seasonal-swing latitude once the calendar exists (World.Calendar
        // is null at StartServerSide). Backstop to the GenMaps.getLatitude prefix;
        // reads SeasonLatitude live. Fired via api.Event.SaveGameLoaded.
        private void PinSeasonLatitude()
        {
            var cal = sapi?.World?.Calendar;
            if (cal == null) return;
            cal.OnGetLatitude = (double posZ) => SeasonLatitude;
            sapi.Logger.Notification(
                "[IWRWTopo] season latitude pinned {0:0.###} (swing ~+-{1:0.#}C around the annual mean)",
                SeasonLatitude, SeasonLatitude * 32.5f);
        }

        // "/topoclimate": print the server-authoritative climate at the caller's
        // position - annual-mean base (no season) and the current seasonal
        // temperature - to verify the gentle lapse + swing actually reach gameplay.
        private TextCommandResult OnTopoClimateCmd(TextCommandCallingArgs args)
        {
            var pos = args.Caller.Entity.Pos.AsBlockPos;
            var ba = sapi.World.BlockAccessor;
            var wg  = ba.GetClimateAt(pos, EnumGetClimateMode.WorldGenValues);
            var now = ba.GetClimateAt(pos, EnumGetClimateMode.NowValues);
            string msg = string.Format(
                "Topo climate @Y{0}: annual-mean base {1:0.#}C, now {2:0.#}C, rain {3:0.##}; "
                + "latitude {4:0.###} (swing ~+-{5:0.#}C), lapse /{6:0.#}",
                pos.Y, wg?.WorldGenTemperature ?? -999f, now?.Temperature ?? -999f,
                now?.Rainfall ?? -1f, SeasonLatitude, SeasonLatitude * 32.5f, LapseDivisor);
            sapi.Logger.Notification("[IWRWTopo] {0}", msg);
            return TextCommandResult.Success(msg);
        }

        // Rewrite each region's ClimateMap temperature byte (bits 16-23) to our
        // uniform, latitude-free base. This is what the CLIENT reads (via map sync) to
        // tint and frost foliage, and what any raw-byte consumer sees. Runs as a
        // POSTFIX on GenMaps.OnMapRegionGen so it lands AFTER GenMaps writes
        // ClimateMap.Data (line 300, `= climateGen.GenLayer(...)`): a MapRegion-
        // Generation event handler raced GenMaps and was overwritten, leaving VS's
        // cold latitude byte (~99) -> frosty foliage on the client. Rainfall (bits
        // 8-15) and geologic activity (bits 0-7) are left intact. Server-side only
        // (the client receives regions, it does not generate them).
        [HarmonyPatch(typeof(GenMaps), "OnMapRegionGen")]
        private static class PatchClimateMapByte
        {
            private static bool logged;
            private static void Postfix(IMapRegion mapRegion)
            {
                int[] data = mapRegion?.ClimateMap?.Data;
                if (data == null || data.Length == 0) return;
                int newByte = Climate.DescaleTemperature(BaseTempC);
                int tempBits = newByte << 16;
                if (!logged)
                {
                    logged = true;
                    sapi?.Logger.Notification(
                        "[IWRWTopo] climate map override: temp byte {0} -> {1} (base {2:0.#}C at sea)",
                        (data[0] >> 16) & 0xFF, newByte, BaseTempC);
                }
                for (int i = 0; i < data.Length; i++)
                    data[i] = (data[i] & ~0x00FF0000) | tempBits;
            }
        }

        // Gentle altitude adjustment in the same byte units VS uses: replace
        // dist/1.5 with dist/LapseDivisor.
        private static float GentleDrop(int distToSealevel) => distToSealevel / LapseDivisor;

        // Our flat, latitude-free base as a climate temperature byte (0..255). Used in
        // place of the ClimateMap's per-cell temperature byte so every server-side
        // temperature read is one climate that varies only with elevation -- and so the
        // base is authoritative independent of the (order-fragile) ClimateMap override.
        private static float BaseByte() => Climate.DescaleTemperature(BaseTempC);

        private static float ElevFrac(float y)
            => HighElevation > LowElevation
                ? GameMath.Clamp((y - LowElevation) / (HighElevation - LowElevation), 0f, 1f) : 0f;

        [HarmonyPatch(typeof(Climate), nameof(Climate.GetScaledAdjustedTemperature))]
        private static class PatchTempInt
        {
            private static bool Prefix(int unscaledTemp, int distToSealevel, ref int __result)
            {
                __result = Math.Clamp((int)((BaseByte() - GentleDrop(distToSealevel)) / TSC) - 20, -20, 40);
                return false;
            }
        }

        [HarmonyPatch(typeof(Climate), nameof(Climate.GetScaledAdjustedTemperatureFloat))]
        private static class PatchTempFloat
        {
            private static bool Prefix(int unscaledTemp, int distToSealevel, ref float __result)
            {
                __result = Math.Clamp((BaseByte() - GentleDrop(distToSealevel)) / TSC - 20f, -20f, 40f);
                return false;
            }
        }

        [HarmonyPatch(typeof(Climate), nameof(Climate.GetScaledAdjustedTemperatureFloatClient))]
        private static class PatchTempFloatClient
        {
            private static bool Prefix(int unscaledTemp, int distToSealevel, ref float __result)
            {
                __result = Math.Clamp((BaseByte() - GentleDrop(distToSealevel)) / TSC - 20f, -50f, 40f);
                return false;
            }
        }

        [HarmonyPatch(typeof(Climate), nameof(Climate.GetAdjustedTemperature))]
        private static class PatchTempAdjusted
        {
            private static bool Prefix(int unscaledTemp, int distToSealevel, ref int __result)
            {
                __result = (int)Math.Clamp(BaseByte() - GentleDrop(distToSealevel), 0f, 255f);
                return false;
            }
        }

        // Rainfall lowland->highland by elevation (GetRainFall is y-aware).
        [HarmonyPatch(typeof(Climate), nameof(Climate.GetRainFall))]
        private static class PatchRainFall
        {
            private static bool Prefix(int rainfall, int y, ref int __result)
            {
                float r01 = LowRain01 + (HighRain01 - LowRain01) * ElevFrac(y);
                __result = (int)GameMath.Clamp(r01 * 255f, 0f, 255f);
                return false;
            }
        }

        // VS re-assigns Calendar.OnGetLatitude = GenMaps.getLatitude during worldgen
        // init, clobbering the direct set in StartServerSide. Pin getLatitude to our
        // constant so the seasonal swing stays calibrated. getLatitude drives ONLY
        // the Calendar-delegate path (ModTemperature swing + day length); the worldgen
        // climate map uses NoiseClimateRealistic's own latitude, so generation is
        // untouched. getLatitude is a delegate target (not inlined), so a prefix reaches it.
        [HarmonyPatch(typeof(GenMaps), "getLatitude")]
        private static class PatchLatitude
        {
            private static bool Prefix(ref double __result)
            {
                __result = SeasonLatitude;
                return false;
            }
        }

        // NOTE: the snow pass (GenSnowLayer.OnChunkColumnGen) and the block-layer
        // pass (GenBlockLayers) inline GetScaledAdjustedTemperatureFloat, so the
        // Climate.* prefixes above cannot reach them. Their altitude lapse is
        // gentled instead by ClimateLapseTranspiler, which redirects those inlined
        // calls to TopoClimate's gentle helpers.
        // See doc/topo-worldgen/climate-model-findings.md.
    }

    /// <summary>Server->client sync of the derived climate params so the client's
    /// (stock VS) climate computation matches the server's.</summary>
    [ProtoContract]
    public class ClimateParamsPacket
    {
        [ProtoMember(1)] public float BaseTempC;
        [ProtoMember(2)] public float LapseDivisor;
        [ProtoMember(3)] public float SeaLevel;
        [ProtoMember(4)] public float LowElevation;
        [ProtoMember(5)] public float HighElevation;
        [ProtoMember(6)] public float LowRain01;
        [ProtoMember(7)] public float HighRain01;
        [ProtoMember(8)] public float SeasonLatitude;
    }
}
