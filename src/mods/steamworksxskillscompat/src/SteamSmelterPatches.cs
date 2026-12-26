using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace SteamworksXSkillsCompat;

/// <summary>
/// Harmony patches for AlegacySteamworks.Modules.SteamSmelter.BESteamSmelter.
/// Tracks online owner in memory ONLY (packets 1002/1003 on real change); no offline bonuses or XP.
/// </summary>
internal static class SteamSmelterPatches
{
    private const int PacketSetTier = 1002;
    private const int PacketSetMold = 1003;
    private const int InputSlotCount = 8;
    private const int StateWorkingValue = 4; // SmelterState.Working fallback verified dynamically below.

    private static readonly Dictionary<BlockPos, string> Owners = new();

    private static ICoreServerAPI? _sapi;
    private static CompatConfig? _config;
    private static XSkillsBridge? _bridge;

    private static FieldInfo? _invField;
    private static FieldInfo? _tierField;
    private static FieldInfo? _stateField;
    private static FieldInfo? _progressField;
    private static FieldInfo? _workingField;
    private static FieldInfo? _selectedMoldField;
    private static FieldInfo? _cachedPlanField;
    private static FieldInfo? _cachedMoldField;

    private static PropertyInfo? _planInputsProp;
    private static PropertyInfo? _planOutputProp;
    private static PropertyInfo? _planExtraOutputsProp;
    private static MethodInfo? _isCokeMethod;

    private static int _workingEnumValue = StateWorkingValue;

    internal sealed class InputSnapshot
    {
        public int SlotId;
        public int PlannedQty;
        public int PrevStackSize;
        public ItemStack? OneUnitClone;
    }

    internal sealed class PacketState
    {
        public int PrevTier;
        public int PrevMold;
    }

    internal sealed class TickState
    {
        public float PrevProgress;
        public bool PrevWorking;
        public int PrevState;
        public object? Plan;
        public Block? ActiveMold;
        public List<InputSnapshot>? Inputs;
    }

    public static void Apply(Harmony harmony, ICoreServerAPI sapi, CompatConfig config, XSkillsBridge bridge)
    {
        _sapi = sapi;
        _config = config;
        _bridge = bridge;
        Owners.Clear();

        Type? smelterType = AccessTools.TypeByName("AlegacySteamworks.Modules.SteamSmelter.BESteamSmelter");
        if (smelterType == null)
        {
            sapi.Logger.Warning("[steamworksxskillscompat] BESteamSmelter type not found; skipping Steam Smelter patches.");
            return;
        }

        _invField = AccessTools.Field(smelterType, "_inv");
        _tierField = AccessTools.Field(smelterType, "_tier");
        _stateField = AccessTools.Field(smelterType, "_state");
        _progressField = AccessTools.Field(smelterType, "_progress");
        _workingField = AccessTools.Field(smelterType, "_working");
        _selectedMoldField = AccessTools.Field(smelterType, "_selectedMold");
        _cachedPlanField = AccessTools.Field(smelterType, "_cachedPlan");
        _cachedMoldField = AccessTools.Field(smelterType, "_cachedMold");

        Type? stateEnumType = AccessTools.TypeByName("AlegacySteamworks.Modules.SteamSmelter.SmelterState");
        if (stateEnumType != null && stateEnumType.IsEnum)
        {
            try
            {
                _workingEnumValue = Convert.ToInt32(Enum.Parse(stateEnumType, "Working"));
            }
            catch
            {
                sapi.Logger.Warning("[steamworksxskillscompat] Could not resolve SmelterState.Working enum value.");
            }
        }

        Type? smeltPlanType = AccessTools.TypeByName("AlegacySteamworks.Modules.SteamSmelter.SmelterRecipes+SmeltPlan");
        if (smeltPlanType != null)
        {
            _planInputsProp = AccessTools.Property(smeltPlanType, "Inputs");
            _planOutputProp = AccessTools.Property(smeltPlanType, "Output");
            _planExtraOutputsProp = AccessTools.Property(smeltPlanType, "ExtraOutputs");
        }

        Type? smelterRecipesType = AccessTools.TypeByName("AlegacySteamworks.Modules.SteamSmelter.SmelterRecipes");
        if (smelterRecipesType != null)
        {
            _isCokeMethod = AccessTools.Method(smelterRecipesType, "IsCoke", new[] { typeof(ItemStack) });
        }

        MethodInfo? onPacket = AccessTools.DeclaredMethod(smelterType, "OnReceivedClientPacket", new[] { typeof(IPlayer), typeof(int), typeof(byte[]) });
        if (onPacket != null)
        {
            harmony.Patch(
                onPacket,
                prefix: new HarmonyMethod(typeof(SteamSmelterPatches), nameof(OnReceivedClientPacketPrefix)),
                postfix: new HarmonyMethod(typeof(SteamSmelterPatches), nameof(OnReceivedClientPacketPostfix)));
            sapi.Logger.Notification("[steamworksxskillscompat] Patched BESteamSmelter.OnReceivedClientPacket.");
        }

        MethodInfo? serverTick = AccessTools.DeclaredMethod(smelterType, "ServerTick", new[] { typeof(float) });
        if (serverTick != null)
        {
            harmony.Patch(
                serverTick,
                prefix: new HarmonyMethod(typeof(SteamSmelterPatches), nameof(ServerTickPrefix)),
                postfix: new HarmonyMethod(typeof(SteamSmelterPatches), nameof(ServerTickPostfix)));
            sapi.Logger.Notification("[steamworksxskillscompat] Patched BESteamSmelter.ServerTick.");
        }

        MethodInfo? onRemoved = AccessTools.DeclaredMethod(smelterType, "OnBlockRemoved");
        if (onRemoved != null)
        {
            harmony.Patch(onRemoved, postfix: new HarmonyMethod(typeof(SteamSmelterPatches), nameof(CleanupOwnerPostfix)));
        }

        MethodInfo? onBroken = AccessTools.DeclaredMethod(smelterType, "OnBlockBroken", new[] { typeof(IPlayer) });
        if (onBroken != null)
        {
            harmony.Patch(onBroken, postfix: new HarmonyMethod(typeof(SteamSmelterPatches), nameof(CleanupOwnerPostfix)));
        }
    }

    public static void ClearOwners() => Owners.Clear();

    private static void OnReceivedClientPacketPrefix(BlockEntity __instance, int packetid, out PacketState __state)
    {
        __state = new PacketState();
        if (packetid != PacketSetTier && packetid != PacketSetMold) return;
        __state.PrevTier = ReadEnumInt(_tierField, __instance);
        __state.PrevMold = ReadInt(_selectedMoldField, __instance);
    }

    private static void OnReceivedClientPacketPostfix(BlockEntity __instance, IPlayer fromPlayer, int packetid, PacketState __state)
    {
        if (packetid != PacketSetTier && packetid != PacketSetMold) return;
        if (_bridge == null || !_bridge.IsEligibleOnlinePlayer(fromPlayer, out IServerPlayer? sp) || sp == null) return;

        bool changed = (packetid == PacketSetTier && ReadEnumInt(_tierField, __instance) != __state.PrevTier) ||
                       (packetid == PacketSetMold && ReadInt(_selectedMoldField, __instance) != __state.PrevMold);

        if (changed)
        {
            Owners[__instance.Pos.Copy()] = sp.PlayerUID;
            if (_config?.DebugLogging == true)
            {
                _sapi?.Logger.Debug("[steamworksxskillscompat] SteamSmelter owner at {0} set to {1}.", __instance.Pos, sp.PlayerName);
            }
        }
    }

    private static void ServerTickPrefix(BlockEntity __instance, out TickState __state)
    {
        __state = new TickState();
        if (_config == null || !_config.Enabled || !_config.SteamSmelter.Enabled) return;

        __state.PrevProgress = ReadFloat(_progressField, __instance);
        __state.PrevWorking = ReadBool(_workingField, __instance);
        __state.PrevState = ReadEnumInt(_stateField, __instance);
        __state.Plan = _cachedPlanField?.GetValue(__instance);
        __state.ActiveMold = _cachedMoldField?.GetValue(__instance) as Block;

        if (__state.Plan != null && __state.ActiveMold != null && _config.SteamSmelter.EnableSmelterInputRefund)
        {
            InventoryBase? inv = _invField?.GetValue(__instance) as InventoryBase;
            if (inv != null)
            {
                __state.Inputs = SnapshotInputs(inv, __state.Plan);
            }
        }
    }

    private static void ServerTickPostfix(BlockEntity __instance, TickState __state)
    {
        if (_sapi == null || _config == null || _bridge == null) return;
        if (!_config.Enabled || !_config.SteamSmelter.Enabled) return;

        if (!Owners.TryGetValue(__instance.Pos, out string? ownerUid)) return;
        if (_sapi.World.BlockAccessor.GetBlockEntity(__instance.Pos) != __instance)
        {
            Owners.Remove(__instance.Pos);
            return;
        }

        // Strict online-only policy: if owner is offline, run pure vanilla with no bonuses or queue.
        IServerPlayer? owner = _bridge.GetEligibleOnlinePlayerByUid(ownerUid);
        if (owner == null) return;

        object? playerSkill = _bridge.GetMetalworkingPlayerSkill(owner);
        if (playerSkill == null) return;

        float progress = ReadFloat(_progressField, __instance);
        bool working = ReadBool(_workingField, __instance);
        int state = ReadEnumInt(_stateField, __instance);

        // 1. BloomeryExpert: scale progress delta only on active non-resetting ticks.
        if (_config.SteamSmelter.EnableBloomeryExpertSpeed &&
            working &&
            state == _workingEnumValue &&
            progress > __state.PrevProgress)
        {
            var bloomery = _bridge.GetAbility(playerSkill, _bridge.BloomeryExpertId);
            if (bloomery.IsActive)
            {
                float speedBonus = bloomery.Tier * _config.SteamSmelter.BloomeryExpertSpeedPerTier;
                if (speedBonus > 0f && _progressField != null)
                {
                    float delta = progress - __state.PrevProgress;
                    _progressField.SetValue(__instance, progress + delta * speedBonus);
                }
            }
        }

        // 2. Smelter: on confirmed casting completion (non-combustible outputs), chance to refund 1 metallic input unit.
        if (_config.SteamSmelter.EnableSmelterInputRefund &&
            __state.PrevWorking &&
            __state.PrevState == _workingEnumValue &&
            __state.PrevProgress > 0f &&
            progress == 0f &&
            __state.ActiveMold != null &&
            __state.Plan != null &&
            __state.Inputs is { Count: > 0 })
        {
            InventoryBase? inv = _invField?.GetValue(__instance) as InventoryBase;
            if (inv != null &&
                AllInputsConsumed(inv, __state.Inputs) &&
                AreAllOutputsNonCombustible(__state.Plan))
            {
                var smelter = _bridge.GetAbility(playerSkill, _bridge.SmelterId);
                if (smelter.IsActive)
                {
                    float chance = Math.Clamp(smelter.Value(0, 0) * 0.01f * _config.SteamSmelter.SmelterRefundMultiplier, 0f, 1f);
                    if (chance > 0f && _sapi.World.Rand.NextDouble() < chance)
                    {
                        TryRefundOneUnit(inv, __state.Inputs, owner.PlayerName, __instance.Pos);
                    }
                }
            }
        }
    }

    private static void CleanupOwnerPostfix(BlockEntity __instance)
    {
        Owners.Remove(__instance.Pos);
    }

    private static List<InputSnapshot>? SnapshotInputs(InventoryBase inv, object plan)
    {
        if (_planInputsProp?.GetValue(plan) is not IEnumerable inputsEnum) return null;

        List<InputSnapshot> list = new();
        foreach (object entry in inputsEnum)
        {
            if (entry is not ValueTuple<int, int> pair)
            {
                // Fallback via reflection in case tuple field layout differs.
                Type et = entry.GetType();
                object? f1 = AccessTools.Field(et, "Item1")?.GetValue(entry);
                object? f2 = AccessTools.Field(et, "Item2")?.GetValue(entry);
                if (f1 is not int s || f2 is not int q) continue;
                pair = (s, q);
            }

            int slotId = pair.Item1;
            int qty = pair.Item2;
            if (slotId < 0 || slotId >= InputSlotCount || qty <= 0) continue;

            ItemSlot slot = inv[slotId];
            if (slot.Empty || slot.Itemstack == null) continue;

            ItemStack? oneUnit = null;
            if (!IsCoke(slot.Itemstack))
            {
                oneUnit = slot.Itemstack.Clone();
                oneUnit.StackSize = 1;
            }

            list.Add(new InputSnapshot
            {
                SlotId = slotId,
                PlannedQty = qty,
                PrevStackSize = slot.StackSize,
                OneUnitClone = oneUnit
            });
        }

        return list.Count > 0 ? list : null;
    }

    private static bool AllInputsConsumed(InventoryBase inv, List<InputSnapshot> snapshots)
    {
        foreach (InputSnapshot snap in snapshots)
        {
            int after = inv[snap.SlotId].Empty ? 0 : inv[snap.SlotId].StackSize;
            if (snap.PrevStackSize - after < snap.PlannedQty)
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreAllOutputsNonCombustible(object plan)
    {
        ItemStack? mainOutput = _planOutputProp?.GetValue(plan) as ItemStack;
        if (mainOutput?.Collectible == null || mainOutput.Collectible.CombustibleProps != null)
        {
            return false;
        }

        if (_planExtraOutputsProp?.GetValue(plan) is ItemStack[] extras)
        {
            foreach (ItemStack extra in extras)
            {
                if (extra?.Collectible == null || extra.Collectible.CombustibleProps != null)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void TryRefundOneUnit(InventoryBase inv, List<InputSnapshot> snapshots, string playerName, BlockPos pos)
    {
        foreach (InputSnapshot snap in snapshots)
        {
            if (snap.OneUnitClone == null) continue;
            ItemSlot slot = inv[snap.SlotId];
            if (slot.Empty)
            {
                slot.Itemstack = snap.OneUnitClone;
                slot.MarkDirty();
                LogRefund(snap.OneUnitClone, playerName, pos);
                return;
            }

            if (slot.Itemstack != null &&
                slot.Itemstack.Collectible.Id == snap.OneUnitClone.Collectible.Id &&
                slot.StackSize < slot.Itemstack.Collectible.MaxStackSize)
            {
                slot.Itemstack.StackSize += 1;
                slot.MarkDirty();
                LogRefund(snap.OneUnitClone, playerName, pos);
                return;
            }
        }
    }

    private static void LogRefund(ItemStack refunded, string playerName, BlockPos pos)
    {
        if (_config?.DebugLogging == true)
        {
            _sapi?.Logger.Debug("[steamworksxskillscompat] Smelter refunded 1x {0} at {1} for {2}.", refunded.Collectible.Code, pos, playerName);
        }
    }

    private static bool IsCoke(ItemStack stack)
    {
        return _isCokeMethod != null && _isCokeMethod.Invoke(null, new object[] { stack }) is bool b && b;
    }

    private static int ReadEnumInt(FieldInfo? field, object instance)
    {
        object? val = field?.GetValue(instance);
        return val != null ? Convert.ToInt32(val) : 0;
    }

    private static int ReadInt(FieldInfo? field, object instance) => field?.GetValue(instance) is int v ? v : 0;
    private static float ReadFloat(FieldInfo? field, object instance) => field?.GetValue(instance) is float v ? v : 0f;
    private static bool ReadBool(FieldInfo? field, object instance) => field?.GetValue(instance) is bool v && v;
}
