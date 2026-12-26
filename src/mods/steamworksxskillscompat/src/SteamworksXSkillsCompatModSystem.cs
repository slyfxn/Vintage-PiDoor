using System;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace SteamworksXSkillsCompat;

public sealed class SteamworksXSkillsCompatModSystem : ModSystem
{
    private const string HarmonyId = "com.slyfxn.steamworksxskillscompat";
    private const string ConfigFileName = "steamworksxskillscompat.json";

    private Harmony? _harmony;

    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Server;

    public override void StartServerSide(ICoreServerAPI api)
    {
        base.StartServerSide(api);

        CompatConfig config = LoadConfig(api);
        if (!config.Enabled)
        {
            api.Logger.Notification("[steamworksxskillscompat] Disabled via ModConfig/{0}.", ConfigFileName);
            return;
        }

        if (!api.ModLoader.IsModEnabled("alegacysteamworks") ||
            !api.ModLoader.IsModEnabled("xlibfork") ||
            !api.ModLoader.IsModEnabled("xskillsfork"))
        {
            api.Logger.Warning("[steamworksxskillscompat] Required mods missing (alegacysteamworks, xlibfork, xskillsfork); mod will stay idle.");
            return;
        }

        XSkillsBridge bridge = new(api, config);
        if (!bridge.IsReady)
        {
            api.Logger.Warning("[steamworksxskillscompat] Could not resolve XLib.XLeveling API; mod will stay idle.");
            return;
        }

        _harmony = new Harmony(HarmonyId);

        if (config.SteamForge.Enabled)
        {
            SteamForgePatches.Apply(_harmony, api, config, bridge);
        }

        if (config.SteamSmelter.Enabled)
        {
            SteamSmelterPatches.Apply(_harmony, api, config, bridge);
        }

        api.Logger.Notification("[steamworksxskillscompat] v1.0.0 initialized (bonuses only, online players only, no XP awarding).");
    }

    public override void Dispose()
    {
        SteamSmelterPatches.ClearOwners();
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        base.Dispose();
    }

    private static CompatConfig LoadConfig(ICoreServerAPI api)
    {
        try
        {
            CompatConfig? loaded = api.LoadModConfig<CompatConfig>(ConfigFileName);
            if (loaded != null) return loaded;

            CompatConfig defaults = new();
            api.StoreModConfig(defaults, ConfigFileName);
            return defaults;
        }
        catch (Exception ex)
        {
            api.Logger.Warning("[steamworksxskillscompat] Failed to load {0}, using defaults: {1}", ConfigFileName, ex.Message);
            return new CompatConfig();
        }
    }
}
