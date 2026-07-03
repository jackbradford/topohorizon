using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using RealisticWorlds.Features;

namespace RealisticWorlds.Topo
{
    /// <summary>
    /// Topo addon entry point.
    /// Loads config, loads the heightmap binary, builds a singleton factory,
    /// registers it with the core's spawn registry. Runs at ExecuteOrder 0.06
    /// — after IWRW core (0.05, spawn registry ready) but before GenDeposits
    /// (0.2), so the AssetsFinalize sea-level set lands before deposits bake it.
    /// </summary>
    public class TopoMod : ModSystem
    {
        public override double ExecuteOrder() => 0.06;
        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

        /// <summary>
        /// Force VS's sea level to our real datum HERE — early. VS's GenMaps
        /// sets seaLevel = 0.431*MapSizeY at ExecuteOrder 0.0; GenDeposits then
        /// BAKES that seaLevel into each deposit generator (deposit Y =
        /// YPosRel * TerraGenConfig.seaLevel, cached in Init()) during its own
        /// AssetsFinalize at ExecuteOrder 0.2. Overriding at worldgen-init was
        /// too late, so sea-level-relative deposits (saltpeter, coal, iron…)
        /// kept the 427 datum and surfaced. Running at 0.06 (between 0.0 and
        /// 0.2) fixes them. Temperature/fertility read seaLevel live, so they
        /// were already correct from the later override.
        /// </summary>
        public override void AssetsFinalize(ICoreAPI coreApi)
        {
            if (coreApi.Side != EnumAppSide.Server) return;
            var api = (ICoreServerAPI)coreApi;
            TopoConfig config = LoadConfig(api);
            ClimateLapsePatch.LapseDivisor = config.AltitudeTempLapseDivisor;   // gentle altitude lapse
            if (!config.SeaLevelBlockOverride.HasValue)
            {
                api.Logger.Warning("[IWRWTopo] topo.json has no seaLevelBlockOverride; "
                    + "skipping early sea-level set — sea-level-baked deposits may surface.");
                return;
            }
            int sl = config.SeaLevelBlockOverride.Value;
            api.Logger.Notification(
                "[IWRWTopo] AssetsFinalize: sea level {0} -> {1} (before deposits bake it)",
                TerraGenConfig.seaLevel, sl);
            TerraGenConfig.seaLevel = sl;
            api.WorldManager.SetSeaLevel(sl);
            SeaLevelPatch.SeaLevelOverride = sl;
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            TopoConfig config = LoadConfig(api);

            string heightmapDir = api.GetOrCreateDataPath("Heightmaps");
            string binPath = Path.Combine(heightmapDir, $"{config.Name}.bin");
            string metaPath = Path.Combine(heightmapDir, $"{config.Name}.meta.json");

            Heightmap map;
            try
            {
                map = Heightmap.Load(binPath, metaPath);
            }
            catch (Exception ex)
            {
                api.Logger.Error("[IWRWTopo] Failed to load heightmap '{0}': {1}", config.Name, ex.Message);
                api.Logger.Error("[IWRWTopo] Run pipeline/build_heightmap.py to generate {0}.bin/.meta.json in {1}",
                    config.Name, heightmapDir);
                return;
            }

            api.Logger.Notification(
                "[IWRWTopo] Loaded {0}.bin: {1}×{2} blocks @ {3} m/block, origin ({4},{5})",
                config.Name, map.Width, map.Height, map.BlockSizeMeters,
                config.WorldOriginXOverride ?? map.WorldOriginX,
                config.WorldOriginZOverride ?? map.WorldOriginZ);

            // Force VS's internal sea level to our real sea level. VS derives
            // seaLevel = 0.431*MapSizeY (~427 at MapSizeY 992), but our terrain
            // sits at sea Y110 — so without this, climate/altitude-temp, block
            // layers, deposits and vegetation all reference the wrong datum and
            // the map reads ~10C too warm with mis-placed flora/deposits. Our
            // SeaLevelPatch Harmony prefix re-applies it in CustomGenTerra.InitWorldGen
            // (before the later passes read seaLevel) — no IWRW-core modification.
            int topoSea = config.SeaLevelBlockOverride ?? map.SeaLevelBlock;
            SeaLevelPatch.SeaLevelOverride = topoSea;
            api.Logger.Notification("[IWRWTopo] requesting sea-level override -> {0}", topoSea);

            var factory = new TopoFactory(api, config, map);

            FeatureSpawnRegistry.Register("topo", factory,
                defaultWeight: 1,
                placement: FeaturePlacement.Anywhere,
                climate: null,
                skipOverlapCheck: true,
                minSameTypeDistance: 100000,
                minAnyTypeDistance: 0);

            int needed = factory.RequiredSearchRadius();
            int actual = RealisticWorldsMod.Config.SearchRadius;
            if (actual < needed)
            {
                api.Logger.Warning(
                    "[IWRWTopo] core searchRadius={0} is too small for the topo region " +
                    "(need >= {1}). Far-corner chunks will miss the feature and read as " +
                    "flat. Edit ModConfig/IWantRealisticWorlds/core.json and set " +
                    "\"searchRadius\": {1}.", actual, needed);
            }

            api.Logger.Notification(
                "[IWRWTopo] Registered topo factory; anchor plate ({0},{1})",
                factory.AnchorPlateX, factory.AnchorPlateZ);
        }

        private TopoConfig LoadConfig(ICoreServerAPI api)
        {
            string configPath = Path.Combine(
                api.GetOrCreateDataPath("ModConfig"),
                "IWantRealisticWorlds",
                "topo.json");

            string json = null;

            if (File.Exists(configPath))
            {
                json = File.ReadAllText(configPath);
            }
            else
            {
                var asset = api.Assets.Get(new AssetLocation("iwrw-topo:config/topo.json"));
                if (asset != null)
                {
                    json = asset.ToText();
                    Directory.CreateDirectory(Path.GetDirectoryName(configPath));
                    File.WriteAllText(configPath, json);
                }
            }

            if (string.IsNullOrEmpty(json)) return new TopoConfig();

            // Strip // line comments before parsing (System.Text.Json doesn't strip them
            // unless we set ReadCommentHandling.Skip, and we keep this consistent with
            // how IWRW Core handles its config).
            json = Regex.Replace(json, @"//.*$", "", RegexOptions.Multiline);

            try
            {
                var opts = new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                };
                return JsonSerializer.Deserialize<TopoConfig>(json, opts) ?? new TopoConfig();
            }
            catch (Exception ex)
            {
                api.Logger.Error("[IWRWTopo] Config parse error: {0}", ex.Message);
                return new TopoConfig();
            }
        }
    }
}
