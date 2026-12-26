using System;
using System.Collections.Generic;

namespace AutoKeepAlive;

public class AutoKeepAliveConfig
{
    public bool Enabled { get; set; } = true;

    public int SweepIntervalMs { get; set; } = 10000;

    public int UnloadClearanceBlocks { get; set; } = 320;

    public int BorderMarginBlocks { get; set; } = 4;

    public int IdleGraceSeconds { get; set; } = 30;

    public int MaxKeptTargets { get; set; } = 16;

    public List<TargetRuleConfig> Targets { get; set; } = CreateDefaultTargets();

    public static List<TargetRuleConfig> CreateDefaultTargets()
    {
        return new List<TargetRuleConfig>
        {
            new TargetRuleConfig
            {
                TypeName = "AlegacySteamworks.Modules.Blueprints.BEDrillRig",
                Enabled = true,
                BorderMarginBlocks = 4,
                ActiveProperties = new List<PropertyConditionConfig>
                {
                    new PropertyConditionConfig
                    {
                        Property = "State",
                        EqualsAny = new List<string> { "Working" }
                    }
                }
            }
        };
    }

    public void Normalize()
    {
        if (SweepIntervalMs < 2000)
        {
            SweepIntervalMs = 2000;
        }

        if (UnloadClearanceBlocks < 64)
        {
            UnloadClearanceBlocks = 64;
        }

        if (BorderMarginBlocks < 0)
        {
            BorderMarginBlocks = 0;
        }
        else if (BorderMarginBlocks > 15)
        {
            BorderMarginBlocks = 15;
        }

        if (IdleGraceSeconds < 0)
        {
            IdleGraceSeconds = 0;
        }

        if (MaxKeptTargets < 1)
        {
            MaxKeptTargets = 1;
        }

        Targets ??= new List<TargetRuleConfig>();

        foreach (TargetRuleConfig target in Targets)
        {
            if (target == null)
            {
                continue;
            }

            target.TypeName = target.TypeName?.Trim() ?? string.Empty;
            target.ActiveProperties ??= new List<PropertyConditionConfig>();

            if (target.BorderMarginBlocks.HasValue)
            {
                target.BorderMarginBlocks = Math.Clamp(target.BorderMarginBlocks.Value, 0, 15);
            }
        }
    }
}

public class TargetRuleConfig
{
    public string TypeName { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public int? BorderMarginBlocks { get; set; }

    public List<PropertyConditionConfig> ActiveProperties { get; set; } = new List<PropertyConditionConfig>();
}

public class PropertyConditionConfig
{
    public string Property { get; set; } = string.Empty;

    public List<string> EqualsAny { get; set; } = new List<string>();
}
