namespace SteamworksXSkillsCompat;

public sealed class CompatConfig
{
    public bool Enabled { get; set; } = true;
    public bool IgnoreCreativeMode { get; set; } = true;
    public bool DebugLogging { get; set; } = false;

    public SteamForgeConfig SteamForge { get; set; } = new();
    public SteamSmelterConfig SteamSmelter { get; set; } = new();
}

public sealed class SteamForgeConfig
{
    public bool Enabled { get; set; } = true;
    public bool EnableBlacksmith { get; set; } = true;
    public bool EnableDuplicator { get; set; } = true;
    public bool EnableHammerExpert { get; set; } = true;
    public bool EnableHeatingHits { get; set; } = true;
    public bool EnableMetalRecovery { get; set; } = true;
    public bool EnableFinishingTouch { get; set; } = true;

    /// <summary>
    /// ForgeGrid is 32x6x32 (4x the horizontal area of vanilla 16x6x16 anvil),
    /// so divide split voxel count by this factor before converting to metal bits.
    /// </summary>
    public int MetalRecoveryVoxelsPerSplit { get; set; } = 4;
}

public sealed class SteamSmelterConfig
{
    public bool Enabled { get; set; } = true;
    public bool EnableSmelterInputRefund { get; set; } = true;
    public float SmelterRefundMultiplier { get; set; } = 1.0f;
    public bool EnableBloomeryExpertSpeed { get; set; } = true;
    public float BloomeryExpertSpeedPerTier { get; set; } = 0.10f;
}
