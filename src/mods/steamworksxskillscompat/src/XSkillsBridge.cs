using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace SteamworksXSkillsCompat;

/// <summary>
/// Cached runtime reflection bridge for XLib.XLeveling and XSkills.Metalworking.
/// Never calls AddExperience and never queues offline player actions.
/// </summary>
internal sealed class XSkillsBridge
{
    private readonly ICoreServerAPI _sapi;
    private readonly CompatConfig _config;

    private readonly MethodInfo? _xLevelingInstanceMethod;
    private readonly MethodInfo? _getSkillMethod;
    private readonly MethodInfo? _getQualityTypeMethod;

    private Type? _playerSkillSetType;
    private MethodInfo? _skillSetGetSkillById;
    private PropertyInfo? _skillIdProp;
    private PropertyInfo? _skillConfigProp;
    private PropertyInfo? _playerSkillLevelProp;
    private PropertyInfo? _playerSkillAbilitiesIndexer;
    private PropertyInfo? _abilityTierProp;
    private MethodInfo? _abilityValueMethod;
    private MethodInfo? _abilitySkillDependentFValueMethod;

    private Type? _metalworkingType;
    private PropertyInfo? _smelterIdProp;
    private PropertyInfo? _metalRecoveryIdProp;
    private PropertyInfo? _heatingHitsIdProp;
    private PropertyInfo? _hammerExpertIdProp;
    private PropertyInfo? _blacksmithIdProp;
    private PropertyInfo? _finishingTouchIdProp;
    private PropertyInfo? _duplicatorIdProp;
    private PropertyInfo? _bloomeryExpertIdProp;
    private MethodInfo? _isDuplicatableMethod;

    private FieldInfo? _cfgUseVanillaBitsField;
    private FieldInfo? _cfgQualityStepsField;

    private object? _cachedXLeveling;
    private object? _cachedMetalworking;
    private int _cachedSkillId = -1;
    private bool _metalworkingInitialized;

    public bool IsReady => _xLevelingInstanceMethod != null && _getSkillMethod != null;

    public XSkillsBridge(ICoreServerAPI sapi, CompatConfig config)
    {
        _sapi = sapi;
        _config = config;

        Type? xLevelingType = AccessTools.TypeByName("XLib.XLeveling.XLeveling");
        _xLevelingInstanceMethod = xLevelingType != null
            ? AccessTools.Method(xLevelingType, "Instance", new[] { typeof(ICoreAPI) })
            : null;
        _getSkillMethod = xLevelingType != null
            ? AccessTools.Method(xLevelingType, "GetSkill", new[] { typeof(string), typeof(bool) })
            : null;

        Type? qualityUtilType = AccessTools.TypeByName("XSkills.QualityUtil");
        _getQualityTypeMethod = qualityUtilType != null
            ? AccessTools.Method(qualityUtilType, "GetQualityType", new[] { typeof(CollectibleObject) })
            : null;

        _playerSkillSetType = AccessTools.TypeByName("XLib.XLeveling.PlayerSkillSet");
        if (_playerSkillSetType != null)
        {
            _skillSetGetSkillById = AccessTools.Property(_playerSkillSetType, "Item")?.GetMethod;
        }

        Type? skillType = AccessTools.TypeByName("XLib.XLeveling.Skill");
        if (skillType != null)
        {
            _skillIdProp = AccessTools.Property(skillType, "Id");
            _skillConfigProp = AccessTools.Property(skillType, "Config");
        }

        Type? playerSkillType = AccessTools.TypeByName("XLib.XLeveling.PlayerSkill");
        if (playerSkillType != null)
        {
            _playerSkillLevelProp = AccessTools.Property(playerSkillType, "Level");
            _playerSkillAbilitiesIndexer = AccessTools.Property(playerSkillType, "Item");
        }

        Type? playerAbilityType = AccessTools.TypeByName("XLib.XLeveling.PlayerAbility");
        if (playerAbilityType != null)
        {
            _abilityTierProp = AccessTools.Property(playerAbilityType, "Tier");
            _abilityValueMethod = AccessTools.Method(playerAbilityType, "Value", new[] { typeof(int), typeof(int) });
            _abilitySkillDependentFValueMethod = AccessTools.Method(playerAbilityType, "SkillDependentFValue", new[] { typeof(int) });
        }

        _metalworkingType = AccessTools.TypeByName("XSkills.Metalworking");
        if (_metalworkingType != null)
        {
            _smelterIdProp = AccessTools.Property(_metalworkingType, "SmelterId");
            _metalRecoveryIdProp = AccessTools.Property(_metalworkingType, "MetalRecoveryId");
            _heatingHitsIdProp = AccessTools.Property(_metalworkingType, "HeatingHitsId");
            _hammerExpertIdProp = AccessTools.Property(_metalworkingType, "HammerExpertId");
            _blacksmithIdProp = AccessTools.Property(_metalworkingType, "BlacksmithId");
            _finishingTouchIdProp = AccessTools.Property(_metalworkingType, "FinishingTouchId");
            _duplicatorIdProp = AccessTools.Property(_metalworkingType, "DuplicatorId");
            _bloomeryExpertIdProp = AccessTools.Property(_metalworkingType, "BloomeryExpertId");
            _isDuplicatableMethod = AccessTools.Method(_metalworkingType, "IsDuplicatable", new[] { typeof(SmithingRecipe) });
        }

        Type? mwConfigType = AccessTools.TypeByName("XSkills.MetalworkingConfig");
        if (mwConfigType != null)
        {
            _cfgUseVanillaBitsField = AccessTools.Field(mwConfigType, "useVanillaBits");
            _cfgQualityStepsField = AccessTools.Field(mwConfigType, "qualitySteps");
        }
    }

    public bool IsEligibleOnlinePlayer(IPlayer? player, out IServerPlayer? serverPlayer)
    {
        serverPlayer = null;
        if (player is not IServerPlayer sp) return false;
        if (sp.ConnectionState != EnumClientState.Playing) return false;
        if (sp.Entity == null) return false;
        if (_config.IgnoreCreativeMode && sp.WorldData?.CurrentGameMode == EnumGameMode.Creative) return false;
        serverPlayer = sp;
        return true;
    }

    public IServerPlayer? GetEligibleOnlinePlayerByUid(string? uid)
    {
        if (string.IsNullOrEmpty(uid)) return null;
        IPlayer? player = _sapi.World?.PlayerByUid(uid);
        return IsEligibleOnlinePlayer(player, out IServerPlayer? sp) ? sp : null;
    }

    private bool EnsureMetalworking()
    {
        if (_metalworkingInitialized && _cachedMetalworking != null && _cachedSkillId >= 0) return true;
        if (!IsReady) return false;

        try
        {
            _cachedXLeveling ??= _xLevelingInstanceMethod!.Invoke(null, new object[] { _sapi });
            if (_cachedXLeveling == null) return false;

            _cachedMetalworking = _getSkillMethod!.Invoke(_cachedXLeveling, new object[] { "metalworking", false });
            if (_cachedMetalworking == null) return false;

            if (_skillIdProp?.GetValue(_cachedMetalworking) is int id && id >= 0)
            {
                _cachedSkillId = id;
                _metalworkingInitialized = true;
                return true;
            }
        }
        catch (Exception ex)
        {
            if (_config.DebugLogging)
            {
                _sapi.Logger.Warning("[steamworksxskillscompat] Failed to resolve Metalworking skill: {0}", ex.Message);
            }
        }

        return false;
    }

    public object? GetMetalworkingPlayerSkill(IServerPlayer player)
    {
        if (!EnsureMetalworking() || player.Entity == null || _playerSkillSetType == null || _skillSetGetSkillById == null)
        {
            return null;
        }

        try
        {
            object? skillSet = null;
            var behaviors = player.Entity.SidedProperties?.Behaviors;
            if (behaviors != null)
            {
                for (int i = 0; i < behaviors.Count; i++)
                {
                    if (_playerSkillSetType.IsInstanceOfType(behaviors[i]))
                    {
                        skillSet = behaviors[i];
                        break;
                    }
                }
            }
            if (skillSet == null) return null;
            return _skillSetGetSkillById.Invoke(skillSet, new object[] { _cachedSkillId });
        }
        catch
        {
            return null;
        }
    }

    public int GetPlayerSkillLevel(object playerSkill)
    {
        return _playerSkillLevelProp?.GetValue(playerSkill) is int lvl ? lvl : 0;
    }

    public bool UseVanillaBits
    {
        get
        {
            if (!EnsureMetalworking() || _cachedMetalworking == null || _skillConfigProp == null || _cfgUseVanillaBitsField == null)
                return true;
            object? cfg = _skillConfigProp.GetValue(_cachedMetalworking);
            return cfg != null && _cfgUseVanillaBitsField.GetValue(cfg) is bool b ? b : true;
        }
    }

    public float QualitySteps
    {
        get
        {
            if (!EnsureMetalworking() || _cachedMetalworking == null || _skillConfigProp == null || _cfgQualityStepsField == null)
                return 0f;
            object? cfg = _skillConfigProp.GetValue(_cachedMetalworking);
            return cfg != null && _cfgQualityStepsField.GetValue(cfg) is float f ? f : 0f;
        }
    }

    public int SmelterId => ReadAbilityId(_smelterIdProp);
    public int MetalRecoveryId => ReadAbilityId(_metalRecoveryIdProp);
    public int HeatingHitsId => ReadAbilityId(_heatingHitsIdProp);
    public int HammerExpertId => ReadAbilityId(_hammerExpertIdProp);
    public int BlacksmithId => ReadAbilityId(_blacksmithIdProp);
    public int FinishingTouchId => ReadAbilityId(_finishingTouchIdProp);
    public int DuplicatorId => ReadAbilityId(_duplicatorIdProp);
    public int BloomeryExpertId => ReadAbilityId(_bloomeryExpertIdProp);

    private int ReadAbilityId(PropertyInfo? prop)
    {
        if (!EnsureMetalworking() || _cachedMetalworking == null || prop == null) return -1;
        return prop.GetValue(_cachedMetalworking) is int id ? id : -1;
    }

    public AbilitySnapshot GetAbility(object playerSkill, int abilityId)
    {
        if (abilityId < 0 || _playerSkillAbilitiesIndexer == null) return default;
        try
        {
            object? ability = _playerSkillAbilitiesIndexer.GetValue(playerSkill, new object[] { abilityId });
            if (ability == null) return default;
            int tier = _abilityTierProp?.GetValue(ability) is int t ? t : 0;
            return new AbilitySnapshot(ability, tier, _abilityValueMethod, _abilitySkillDependentFValueMethod);
        }
        catch
        {
            return default;
        }
    }

    public string? GetQualityType(CollectibleObject? collectible)
    {
        if (collectible == null || _getQualityTypeMethod == null) return null;
        try
        {
            return _getQualityTypeMethod.Invoke(null, new object[] { collectible }) as string;
        }
        catch
        {
            return null;
        }
    }

    public bool IsDuplicatable(SmithingRecipe? recipe)
    {
        if (recipe == null || !EnsureMetalworking() || _cachedMetalworking == null || _isDuplicatableMethod == null)
            return false;
        try
        {
            return _isDuplicatableMethod.Invoke(_cachedMetalworking, new object[] { recipe }) is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    internal readonly struct AbilitySnapshot
    {
        private readonly object? _ability;
        private readonly MethodInfo? _valueMethod;
        private readonly MethodInfo? _skillDepFValueMethod;

        public int Tier { get; }
        public bool IsActive => _ability != null && Tier > 0;

        public AbilitySnapshot(object? ability, int tier, MethodInfo? valueMethod, MethodInfo? skillDepFValueMethod)
        {
            _ability = ability;
            Tier = tier;
            _valueMethod = valueMethod;
            _skillDepFValueMethod = skillDepFValueMethod;
        }

        public int Value(int id, int defaultValue = 0)
        {
            if (!IsActive || _valueMethod == null) return defaultValue;
            try
            {
                return _valueMethod.Invoke(_ability, new object[] { id, defaultValue }) is int v ? v : defaultValue;
            }
            catch
            {
                return defaultValue;
            }
        }

        public float SkillDependentFValue(int skillLevel = 0)
        {
            if (!IsActive || _skillDepFValueMethod == null) return 0f;
            try
            {
                return _skillDepFValueMethod.Invoke(_ability, new object[] { skillLevel }) is float f ? f : 0f;
            }
            catch
            {
                return 0f;
            }
        }
    }
}
