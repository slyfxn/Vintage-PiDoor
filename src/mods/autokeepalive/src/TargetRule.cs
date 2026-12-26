using System;
using System.Collections.Generic;
using System.Reflection;
using Vintagestory.API.Common;

namespace AutoKeepAlive;

internal sealed class CompiledCondition
{
    private readonly PropertyInfo? _property;
    private readonly FieldInfo? _field;
    private readonly HashSet<string> _acceptedValues;

    public string MemberName { get; }

    public CompiledCondition(string memberName, PropertyInfo? property, FieldInfo? field, HashSet<string> acceptedValues)
    {
        MemberName = memberName;
        _property = property;
        _field = field;
        _acceptedValues = acceptedValues;
    }

    public bool Evaluate(BlockEntity entity)
    {
        object? value = _property != null ? _property.GetValue(entity) : _field?.GetValue(entity);
        string text = value?.ToString() ?? string.Empty;
        return _acceptedValues.Contains(text);
    }
}

internal sealed class CompiledTargetRule
{
    public TargetRuleConfig Config { get; }
    public Type TargetType { get; }
    public int BorderMarginBlocks { get; }
    public IReadOnlyList<CompiledCondition> Conditions { get; }

    public CompiledTargetRule(
        TargetRuleConfig config,
        Type targetType,
        int borderMarginBlocks,
        IReadOnlyList<CompiledCondition> conditions)
    {
        Config = config;
        TargetType = targetType;
        BorderMarginBlocks = borderMarginBlocks;
        Conditions = conditions;
    }

    public bool IsActive(BlockEntity entity, ILogger logger, ref bool loggedEvalError)
    {
        try
        {
            for (int i = 0; i < Conditions.Count; i++)
            {
                if (!Conditions[i].Evaluate(entity))
                {
                    return false;
                }
            }

            return Conditions.Count > 0;
        }
        catch (Exception ex)
        {
            if (!loggedEvalError)
            {
                loggedEvalError = true;
                logger.Warning(
                    "[autokeepalive] Failed to evaluate active condition for {0} at {1}: {2}",
                    TargetType.FullName,
                    entity.Pos,
                    ex.Message);
            }

            return false;
        }
    }

    public static CompiledTargetRule? TryCompile(TargetRuleConfig cfg, int defaultBorderMargin, ILogger logger)
    {
        if (!cfg.Enabled)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(cfg.TypeName))
        {
            logger.Warning("[autokeepalive] Skipping target rule with empty TypeName.");
            return null;
        }

        Type? targetType = ResolveType(cfg.TypeName);
        if (targetType == null)
        {
            logger.Notification("[autokeepalive] Target type '{0}' not loaded; skipping.", cfg.TypeName);
            return null;
        }

        if (!typeof(BlockEntity).IsAssignableFrom(targetType))
        {
            logger.Warning("[autokeepalive] Target type '{0}' does not inherit from BlockEntity; skipping.", cfg.TypeName);
            return null;
        }

        if (cfg.ActiveProperties == null || cfg.ActiveProperties.Count == 0)
        {
            logger.Warning("[autokeepalive] Target type '{0}' has no ActiveProperties configured; skipping.", cfg.TypeName);
            return null;
        }

        var conditions = new List<CompiledCondition>(cfg.ActiveProperties.Count);
        foreach (PropertyConditionConfig cond in cfg.ActiveProperties)
        {
            if (cond == null || string.IsNullOrWhiteSpace(cond.Property))
            {
                logger.Warning("[autokeepalive] Target '{0}' contains an empty property condition; skipping rule.", cfg.TypeName);
                return null;
            }

            if (cond.EqualsAny == null || cond.EqualsAny.Count == 0)
            {
                logger.Warning("[autokeepalive] Target '{0}' condition '{1}' has empty EqualsAny; skipping rule.", cfg.TypeName, cond.Property);
                return null;
            }

            string memberName = cond.Property.Trim();
            PropertyInfo? prop = FindProperty(targetType, memberName);
            FieldInfo? field = prop == null ? FindField(targetType, memberName) : null;
            if (prop == null && field == null)
            {
                logger.Warning(
                    "[autokeepalive] Target '{0}' has no readable property or field named '{1}'; skipping rule.",
                    cfg.TypeName,
                    memberName);
                return null;
            }

            var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in cond.EqualsAny)
            {
                if (raw != null)
                {
                    accepted.Add(raw.Trim());
                }
            }

            if (accepted.Count == 0)
            {
                logger.Warning("[autokeepalive] Target '{0}' condition '{1}' has no valid values; skipping rule.", cfg.TypeName, memberName);
                return null;
            }

            conditions.Add(new CompiledCondition(memberName, prop, field, accepted));
        }

        int margin = cfg.BorderMarginBlocks ?? defaultBorderMargin;
        return new CompiledTargetRule(cfg, targetType, margin, conditions);
    }

    private static Type? ResolveType(string fullTypeName)
    {
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            Type? found = assemblies[i].GetType(fullTypeName, throwOnError: false, ignoreCase: false);
            if (found != null)
            {
                return found;
            }
        }

        for (int i = 0; i < assemblies.Length; i++)
        {
            Type? found = assemblies[i].GetType(fullTypeName, throwOnError: false, ignoreCase: true);
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }

    private static PropertyInfo? FindProperty(Type type, string name)
    {
        const BindingFlags exact = BindingFlags.Instance | BindingFlags.Public;
        const BindingFlags fallback = BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase;
        PropertyInfo? prop = type.GetProperty(name, exact) ?? type.GetProperty(name, fallback);
        return prop != null && prop.CanRead && prop.GetIndexParameters().Length == 0 ? prop : null;
    }

    private static FieldInfo? FindField(Type type, string name)
    {
        const BindingFlags exact = BindingFlags.Instance | BindingFlags.Public;
        const BindingFlags fallback = BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase;
        return type.GetField(name, exact) ?? type.GetField(name, fallback);
    }
}
