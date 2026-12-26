using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace SteamworksXSkillsCompat;

/// <summary>
/// Harmony patches for AlegacySteamworks.BlockEntities.BESteamForge.
/// Applies xSkills Metalworking bonuses ONLY (no XP awarding, online players only).
/// </summary>
internal static class SteamForgePatches
{
    private const int MaxForgedCount = 200;
    private const double ForgeCooldownDelaySeconds = 15.0;
    private const double VanillaForgeGraceHours = 0.5;
    private const string AttrHitCount = "swxskillsHitCount";
    private const string AttrSplitCount = "swxskillsSplitCount";

    private static ICoreServerAPI? _sapi;
    private static CompatConfig? _config;
    private static XSkillsBridge? _bridge;

    private static MethodInfo? _getGridProp;
    private static MethodInfo? _getVoxelsProp;
    private static MethodInfo? _currentPatternMethod;
    private static MethodInfo? _gridMatchesMethod;
    private static MethodInfo? _gridCopyFromMethod;
    private static MethodInfo? _workChangedMethod;
    private static MethodInfo? _modelPointMethod;
    private static MethodInfo? _inBoundsMethod;

    internal sealed class FinishState
    {
        public bool HadWorkItem;
        public bool MatchedRecipe;
        public ItemStack? WorkItemSnapshot;
        public SmithingRecipe? Recipe;
        public IAnvilWorkable? AnvilWorkable;
        public ItemStack? TemplateOutput;
        public bool WasPlate;
        public bool FromSafeQuenching;
        public float Temperature;
        public int HitCount;
        public int SplitCount;
        public bool SetQualityOnTemplate;
        public float AppliedQuality;
        public float AppliedBaseQuality;
        public IServerPlayer? Player;
        public object? PlayerSkill;
    }

    internal sealed class StrikeState
    {
        public bool ValidServerStrike;
        public IServerPlayer? Player;
    }

    public static void Apply(Harmony harmony, ICoreServerAPI sapi, CompatConfig config, XSkillsBridge bridge)
    {
        _sapi = sapi;
        _config = config;
        _bridge = bridge;

        Type? steamForgeType = AccessTools.TypeByName("AlegacySteamworks.BlockEntities.BESteamForge");
        if (steamForgeType == null)
        {
            sapi.Logger.Warning("[steamworksxskillscompat] BESteamForge type not found; skipping Steam Forge patches.");
            return;
        }

        Type? forgeGridType = AccessTools.TypeByName("AlegacySteamworks.Modules.Forge.ForgeGrid");
        if (forgeGridType == null)
        {
            sapi.Logger.Warning("[steamworksxskillscompat] ForgeGrid type not found; skipping Steam Forge patches.");
            return;
        }

        _getGridProp = AccessTools.PropertyGetter(steamForgeType, "Grid");
        _getVoxelsProp = AccessTools.PropertyGetter(forgeGridType, "Voxels");
        _currentPatternMethod = AccessTools.Method(steamForgeType, "CurrentPattern");
        _gridMatchesMethod = AccessTools.Method(forgeGridType, "Matches", new[] { typeof(bool[,,]) });
        _gridCopyFromMethod = AccessTools.Method(forgeGridType, "CopyFrom", new[] { typeof(bool[,,]) });
        _workChangedMethod = AccessTools.Method(steamForgeType, "WorkChanged", new[] { typeof(ItemStack) });
        _modelPointMethod = AccessTools.Method(steamForgeType, "ModelPoint", new[] { typeof(double), typeof(double), typeof(double) });
        _inBoundsMethod = AccessTools.Method(forgeGridType, "InBounds", new[] { typeof(int), typeof(int), typeof(int) });

        MethodInfo? forgeStrike = AccessTools.DeclaredMethod(steamForgeType, "ForgeStrike", new[] { typeof(IPlayer), typeof(Vec3i) });
        if (forgeStrike != null)
        {
            harmony.Patch(
                forgeStrike,
                prefix: new HarmonyMethod(typeof(SteamForgePatches), nameof(ForgeStrikePrefix)),
                postfix: new HarmonyMethod(typeof(SteamForgePatches), nameof(ForgeStrikePostfix)));
            sapi.Logger.Notification("[steamworksxskillscompat] Patched BESteamForge.ForgeStrike.");
        }
        else
        {
            sapi.Logger.Warning("[steamworksxskillscompat] BESteamForge.ForgeStrike not found.");
        }

        MethodInfo? checkIfFinished = AccessTools.DeclaredMethod(steamForgeType, "CheckIfFinished", new[] { typeof(IPlayer) });
        if (checkIfFinished != null)
        {
            harmony.Patch(
                checkIfFinished,
                prefix: new HarmonyMethod(typeof(SteamForgePatches), nameof(CheckIfFinishedPrefix)),
                postfix: new HarmonyMethod(typeof(SteamForgePatches), nameof(CheckIfFinishedPostfix)));
            sapi.Logger.Notification("[steamworksxskillscompat] Patched BESteamForge.CheckIfFinished.");
        }
        else
        {
            sapi.Logger.Warning("[steamworksxskillscompat] BESteamForge.CheckIfFinished not found.");
        }
    }

    private static void ForgeStrikePrefix(BlockEntityAnvil __instance, IPlayer byPlayer, Vec3i voxel, out StrikeState __state)
    {
        __state = new StrikeState();
        if (_sapi == null || _config == null || _bridge == null) return;
        if (!_config.Enabled || !_config.SteamForge.Enabled) return;
        if (__instance.Api?.Side != EnumAppSide.Server) return;
        if (!_bridge.IsEligibleOnlinePlayer(byPlayer, out IServerPlayer? sp) || sp == null) return;
        if (__instance.WorkItemStack == null || __instance.SelectedRecipe == null || !__instance.CanWorkCurrent) return;
        if (voxel == null || !IsInBounds(voxel.X, voxel.Y, voxel.Z)) return;

        ItemSlot? activeSlot = sp.InventoryManager?.ActiveHotbarSlot;
        if (activeSlot?.Itemstack == null) return;

        object? grid = _getGridProp?.Invoke(__instance, null);
        byte[,,]? voxels = grid != null ? _getVoxelsProp?.Invoke(grid, null) as byte[,,] : null;
        if (voxels == null || voxels[voxel.X, voxel.Y, voxel.Z] == 0) return;

        __state.ValidServerStrike = true;
        __state.Player = sp;

        // Track hits/splits in Prefix so CheckIfFinished (called inside ForgeStrike) sees the latest counts.
        ITreeAttribute attrs = __instance.WorkItemStack.Attributes;
        attrs.SetInt(AttrHitCount, attrs.GetInt(AttrHitCount, 0) + 1);

        int toolMode = activeSlot.Itemstack.Collectible.GetToolMode(activeSlot, sp, new BlockSelection { Position = __instance.Pos });
        if (toolMode == 5)
        {
            attrs.SetInt(AttrSplitCount, attrs.GetInt(AttrSplitCount, 0) + 1);
        }
    }

    private static void ForgeStrikePostfix(BlockEntityAnvil __instance, StrikeState __state)
    {
        if (!__state.ValidServerStrike || __state.Player == null) return;
        if (_sapi == null || _config == null || _bridge == null) return;
        if (!_config.Enabled || !_config.SteamForge.Enabled || !_config.SteamForge.EnableHeatingHits) return;

        ItemStack? workItem = __instance.WorkItemStack;
        if (workItem == null) return;

        object? playerSkill = _bridge.GetMetalworkingPlayerSkill(__state.Player);
        if (playerSkill == null) return;

        var heatingHits = _bridge.GetAbility(playerSkill, _bridge.HeatingHitsId);
        if (!heatingHits.IsActive) return;

        float heatGain = heatingHits.Value(0, 0);
        if (heatGain <= 0f) return;

        IWorldAccessor world = __instance.Api.World;
        CollectibleObject collectible = workItem.Collectible;
        float currentTemp = collectible.GetTemperature(world, workItem);

        float meltingPoint = 0f;
        if (collectible is IAnvilWorkable workable)
        {
            ItemStack? baseMat = workable.GetBaseMaterial(workItem);
            if (baseMat != null)
            {
                meltingPoint = collectible.GetMeltingPoint(world, null, new DummySlot(baseMat));
            }
        }

        float newTemp = meltingPoint > 0f
            ? (currentTemp < meltingPoint ? Math.Min(currentTemp + heatGain, meltingPoint) : currentTemp)
            : currentTemp + heatGain;

        double prevLastUpdate = workItem.Attributes
            ?.GetTreeAttribute("temperature")
            ?.GetDouble("temperatureLastUpdate", 0.0) ?? double.MinValue;

        collectible.SetTemperature(world, workItem, newTemp, false);
        ApplyForgeCooldownDelay(world, workItem, prevLastUpdate);
    }

    private static void CheckIfFinishedPrefix(BlockEntityAnvil __instance, IPlayer byPlayer, out FinishState __state)
    {
        __state = new FinishState();
        if (_sapi == null || _config == null || _bridge == null) return;
        if (!_config.Enabled || !_config.SteamForge.Enabled) return;
        if (__instance.Api?.World is not IServerWorldAccessor world) return;
        if (__instance.WorkItemStack == null || __instance.SelectedRecipe == null) return;
        if (!_bridge.IsEligibleOnlinePlayer(byPlayer, out IServerPlayer? sp) || sp == null) return;

        object? playerSkill = _bridge.GetMetalworkingPlayerSkill(sp);
        if (playerSkill == null) return;

        ItemStack workItem = __instance.WorkItemStack;
        SmithingRecipe recipe = __instance.SelectedRecipe;
        ItemStack? templateOutput = recipe.Output?.ResolvedItemstack;
        if (templateOutput == null) return;

        object? grid = _getGridProp?.Invoke(__instance, null);
        byte[,,]? voxels = grid != null ? _getVoxelsProp?.Invoke(grid, null) as byte[,,] : null;
        bool[,,]? pattern = _currentPatternMethod?.Invoke(__instance, null) as bool[,,];
        if (grid == null || voxels == null || pattern == null) return;

        __state.HadWorkItem = true;
        __state.WorkItemSnapshot = workItem.Clone();
        __state.Recipe = recipe;
        __state.AnvilWorkable = workItem.Collectible as IAnvilWorkable;
        __state.TemplateOutput = templateOutput;
        __state.WasPlate = workItem.Attributes.GetBool("wasPlate", false);
        __state.FromSafeQuenching = workItem.Attributes.GetBool("fromSafeQuenching", false);
        __state.Temperature = workItem.Collectible.GetTemperature(world, workItem);
        __state.HitCount = workItem.Attributes.GetInt(AttrHitCount, 0);
        __state.SplitCount = workItem.Attributes.GetInt(AttrSplitCount, 0);
        __state.Player = sp;
        __state.PlayerSkill = playerSkill;

        // 1. FinishingTouch (strictly trim-only: never allows current < required).
        if (_config.SteamForge.EnableFinishingTouch)
        {
            var ft = _bridge.GetAbility(playerSkill, _bridge.FinishingTouchId);
            if (ft.IsActive)
            {
                float proportion = ComputeTrimOnlyProportion(voxels, pattern, out int required, out int current);
                if (proportion > 0f && current > required)
                {
                    float chance = Math.Min(ft.Value(0, 0) + ft.Value(1, 0) * 0.1f, ft.Value(2, 0)) * 0.01f;
                    if (chance * proportion * proportion >= world.Rand.NextDouble())
                    {
                        _gridCopyFromMethod?.Invoke(grid, new object[] { pattern });
                        _workChangedMethod?.Invoke(__instance, new object?[] { workItem });
                        __state.SplitCount += current - required;
                        workItem.Attributes.SetInt(AttrSplitCount, __state.SplitCount);
                        if (_config.DebugLogging)
                        {
                            _sapi.Logger.Debug("[steamworksxskillscompat] FinishingTouch trimmed {0} voxels for {1}.", current - required, sp.PlayerName);
                        }
                    }
                }
            }
        }

        // 2. MetalRecovery (scaled by MetalRecoveryVoxelsPerSplit for 32x6x32 ForgeGrid).
        if (_config.SteamForge.EnableMetalRecovery &&
            _bridge.MetalRecoveryId != -1 &&
            !__instance.Api.ModLoader.IsModEnabled("metalrecovery") &&
            __state.AnvilWorkable != null)
        {
            var mr = _bridge.GetAbility(playerSkill, _bridge.MetalRecoveryId);
            int splitsPerBit = mr.Value(0, 0);
            int voxelScale = Math.Max(1, _config.SteamForge.MetalRecoveryVoxelsPerSplit);
            if (mr.IsActive && splitsPerBit > 0)
            {
                int threshold = splitsPerBit * voxelScale;
                int bits = __state.SplitCount / threshold;
                if (bits > 0)
                {
                    TryAwardMetalBits(__instance, sp, __state.AnvilWorkable, workItem, bits, __state.Temperature);
                    __state.SplitCount -= bits * threshold;
                    workItem.Attributes.SetInt(AttrSplitCount, __state.SplitCount);
                }
            }
        }

        bool matched = _gridMatchesMethod?.Invoke(grid, new object[] { pattern }) is bool m && m;
        __state.MatchedRecipe = matched;

        // 3. Blacksmith quality (written to template before Clone, ALWAYS removed in Postfix).
        if (matched && _config.SteamForge.EnableBlacksmith)
        {
            var blacksmith = _bridge.GetAbility(playerSkill, _bridge.BlacksmithId);
            CollectibleObject outputCol = templateOutput.Collectible;
            string? qualityType = _bridge.GetQualityType(outputCol);
            bool eligibleItem = qualityType != null ||
                                outputCol.Tool.HasValue ||
                                outputCol.Code.Path.Contains("head") ||
                                outputCol.GetMaxDurability(templateOutput) > 1;

            if (blacksmith.IsActive && eligibleItem && !(__state.WasPlate && outputCol is ItemMetalPlate))
            {
                int forgedCount = 0;
                if (qualityType != null)
                {
                    forgedCount = sp.Entity.WatchedAttributes.GetTreeAttribute("forged")?.GetInt(qualityType, 0) ?? 0;
                }

                int level = _bridge.GetPlayerSkillLevel(playerSkill);
                float baseTerm = Math.Min(forgedCount, MaxForgedCount) * 0.01f + Math.Min(level, 25) * 0.1f;
                float quality = Math.Min(baseTerm * blacksmith.Value(0, 0), blacksmith.Value(1, 0) * 0.5f - 1f);
                quality = Math.Min(quality + (float)world.Rand.NextDouble() * quality, blacksmith.Value(1, 0) - 2f);

                float step = _bridge.QualitySteps;
                if (step > 0.001f)
                {
                    quality = (int)(quality / step + 0.5f) * step;
                }

                if (quality > 0f)
                {
                    float baseQuality = quality;
                    bool quenchable = HasQuenchableBehavior(outputCol);
                    if (quenchable) quality *= 0.7f;

                    templateOutput.Attributes.SetFloat("xskillsBaseQuality", baseQuality);
                    templateOutput.Attributes.SetFloat("quality", quality);
                    __state.SetQualityOnTemplate = true;
                    __state.AppliedQuality = quality;
                    __state.AppliedBaseQuality = baseQuality;
                }
            }
        }
    }

    private static void CheckIfFinishedPostfix(BlockEntityAnvil __instance, FinishState __state)
    {
        // Always clean up temporary quality attributes from the shared recipe template.
        if (__state.SetQualityOnTemplate && __state.TemplateOutput != null)
        {
            __state.TemplateOutput.Attributes.RemoveAttribute("quality");
            __state.TemplateOutput.Attributes.RemoveAttribute("xskillsBaseQuality");
        }

        // Double-award guard: confirm work item existed, recipe matched, and WorkItemStack transitioned to null.
        if (!__state.HadWorkItem || !__state.MatchedRecipe || __instance.WorkItemStack != null) return;
        if (_sapi == null || _config == null || _bridge == null) return;
        if (__state.Player == null || __state.PlayerSkill == null || __state.TemplateOutput == null) return;
        if (__instance.Api?.World is not IServerWorldAccessor world) return;

        IServerPlayer sp = __state.Player;
        object playerSkill = __state.PlayerSkill;

        // 4. HammerExpert durability refund.
        if (_config.SteamForge.EnableHammerExpert && __state.HitCount > 0)
        {
            var hammerExpert = _bridge.GetAbility(playerSkill, _bridge.HammerExpertId);
            ItemStack? held = sp.InventoryManager?.ActiveHotbarSlot?.Itemstack;
            if (hammerExpert.IsActive && held?.Collectible?.Tool == EnumTool.Hammer)
            {
                int currentDur = held.Attributes.GetInt("durability", held.Collectible.Durability);
                int refund = (int)(__state.HitCount * hammerExpert.SkillDependentFValue(0));
                int newDur = Math.Min(currentDur + refund, held.Collectible.Durability);
                if (newDur > currentDur)
                {
                    held.Attributes.SetInt("durability", newDur);
                    sp.InventoryManager?.ActiveHotbarSlot?.MarkDirty();
                }
            }
        }

        // 5. Duplicator bonus clone.
        if (_config.SteamForge.EnableDuplicator &&
            !__state.WasPlate &&
            !__state.FromSafeQuenching &&
            (__state.TemplateOutput.Collectible.CombustibleProps == null || _bridge.IsDuplicatable(__state.Recipe)))
        {
            var duplicator = _bridge.GetAbility(playerSkill, _bridge.DuplicatorId);
            if (duplicator.IsActive && duplicator.SkillDependentFValue(0) >= world.Rand.NextDouble())
            {
                ItemStack clone = __state.TemplateOutput.Clone();
                clone.Collectible.SetTemperature(world, clone, __state.Temperature, true);
                if (__state.AppliedQuality > 0f) clone.Attributes.SetFloat("quality", __state.AppliedQuality);
                if (__state.AppliedBaseQuality > 0f) clone.Attributes.SetFloat("xskillsBaseQuality", __state.AppliedBaseQuality);

                if (sp.InventoryManager?.TryGiveItemstack(clone, false) != true)
                {
                    Vec3d dropPos = _modelPointMethod?.Invoke(__instance, new object[] { 0.0, 20.1, 16.0 }) as Vec3d
                        ?? __instance.Pos.ToVec3d().Add(0.5, 1.5, 0.5);
                    world.SpawnItemEntity(clone, dropPos, null);
                }
                if (_config.DebugLogging)
                {
                    _sapi.Logger.Debug("[steamworksxskillscompat] Duplicator cloned {0} for {1}.", clone.Collectible.Code, sp.PlayerName);
                }
            }
        }

        // 6. Increment player's forged count for Blacksmith progression.
        if (_config.SteamForge.EnableBlacksmith)
        {
            string? qualityType = _bridge.GetQualityType(__state.TemplateOutput.Collectible);
            if (qualityType != null)
            {
                ITreeAttribute forgedTree = sp.Entity.WatchedAttributes.GetOrAddTreeAttribute("forged");
                forgedTree.SetInt(qualityType, Math.Min(forgedTree.GetInt(qualityType, 0) + 1, MaxForgedCount));
            }
        }
    }

    private static float ComputeTrimOnlyProportion(byte[,,] voxels, bool[,,] pattern, out int required, out int current)
    {
        required = 0;
        current = 0;
        int matching = 0;

        for (int x = 0; x < 32; x++)
        {
            for (int y = 0; y < 6; y++)
            {
                for (int z = 0; z < 32; z++)
                {
                    bool p = pattern[x, y, z];
                    bool v = voxels[x, y, z] == 1;
                    if (p) required++;
                    if (v) current++;
                    if (p && v) matching++;
                }
            }
        }

        if (required == 0 || current <= required || matching < required)
        {
            return 0f;
        }

        return (float)matching / current;
    }

    private static void TryAwardMetalBits(
        BlockEntityAnvil anvil,
        IServerPlayer sp,
        IAnvilWorkable workable,
        ItemStack workItem,
        int bitCount,
        float temperature)
    {
        if (_bridge == null) return;
        ItemStack? baseMat = workable.GetBaseMaterial(workItem);
        if (baseMat?.Collectible == null) return;

        string domain = _bridge.UseVanillaBits ? "game" : "xskills";
        string metal = baseMat.Collectible.LastCodePart(0);
        if (metal == "steel" && !anvil.Api.ModLoader.IsModEnabled("smithingplus"))
        {
            metal = "blistersteel";
        }
        else if (metal == "ironbloom")
        {
            metal = "iron";
        }

        Item? bitItem = anvil.Api.World.GetItem(new AssetLocation(domain, "metalbit-" + metal));
        if (bitItem == null) return;

        ItemStack bits = new ItemStack(bitItem, bitCount);
        bitItem.SetTemperature(anvil.Api.World, bits, temperature, true);
        if (!sp.InventoryManager.TryGiveItemstack(bits, false))
        {
            Vec3d dropPos = _modelPointMethod?.Invoke(anvil, new object[] { 0.0, 20.1, 16.0 }) as Vec3d
                ?? anvil.Pos.ToVec3d().Add(0.5, 1.5, 0.5);
            anvil.Api.World.SpawnItemEntity(bits, dropPos, null);
        }
    }

    private static void ApplyForgeCooldownDelay(IWorldAccessor world, ItemStack stack, double prevLastUpdate)
    {
        ITreeAttribute? tempTree = stack.Attributes?.GetTreeAttribute("temperature");
        if (tempTree == null) return;

        double speed = world.Calendar.SpeedOfTime * world.Calendar.CalendarSpeedMul;
        if (speed <= 0.0) return;

        double totalHours = world.Calendar.TotalHours;
        double delayHours = ForgeCooldownDelaySeconds * speed / 3600.0;
        double threshold = (delayHours + VanillaForgeGraceHours) * 0.5;

        if (prevLastUpdate - totalHours >= threshold)
        {
            tempTree.SetDouble("temperatureLastUpdate", totalHours + delayHours);
        }
        else if (prevLastUpdate > totalHours)
        {
            tempTree.SetDouble("temperatureLastUpdate", prevLastUpdate);
        }
    }

    private static bool IsInBounds(int x, int y, int z)
    {
        if (_inBoundsMethod != null && _inBoundsMethod.Invoke(null, new object[] { x, y, z }) is bool b)
        {
            return b;
        }
        return x >= 0 && x < 32 && y >= 0 && y < 6 && z >= 0 && z < 32;
    }

    private static bool HasQuenchableBehavior(CollectibleObject collectible)
    {
        CollectibleBehavior[]? behaviors = collectible.CollectibleBehaviors;
        if (behaviors == null) return false;
        for (int i = 0; i < behaviors.Length; i++)
        {
            if (behaviors[i]?.GetType().Name == "CollectibleBehaviorQuenchable")
            {
                return true;
            }
        }
        return false;
    }
}
