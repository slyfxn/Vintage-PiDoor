using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;

namespace AutoKeepAlive;

public class AutoKeepAliveModSystem : ModSystem
{
    private const string ConfigFileName = "autokeepalive.json";
    private const string SaveKey = "autokeepalive:keptpositions";
    private const string HarmonyId = "com.pidoor.autokeepalive";
    private const double LimitWarningCooldownSeconds = 60.0;

    private static AutoKeepAliveModSystem? _instance;

    private ICoreServerAPI? _sapi;
    private Harmony? _harmony;
    private AutoKeepAliveConfig _config = new AutoKeepAliveConfig();
    private List<CompiledTargetRule> _rules = new List<CompiledTargetRule>();
    private readonly Dictionary<BlockPos, KeptEntry> _kept = new Dictionary<BlockPos, KeptEntry>();
    private readonly HashSet<BlockPos> _tracked = new HashSet<BlockPos>();
    private long _tickListenerId;
    private bool _saveGameLoaded;
    private bool _loggedEvalError;
    private DateTime _lastLimitWarningUtc = DateTime.MinValue;

    private sealed class KeptEntry
    {
        public BlockPos Pos { get; }
        public DateTime LastActiveUtc { get; set; }
        public int BorderMarginBlocks { get; set; }
        public string TypeName { get; set; }

        public KeptEntry(BlockPos pos, DateTime lastActiveUtc, int borderMarginBlocks, string typeName)
        {
            Pos = pos;
            LastActiveUtc = lastActiveUtc;
            BorderMarginBlocks = borderMarginBlocks;
            TypeName = typeName;
        }
    }

    public override bool ShouldLoad(EnumAppSide side)
    {
        return side == EnumAppSide.Server;
    }

    public override void StartServerSide(ICoreServerAPI api)
    {
        _instance = this;
        _sapi = api;
        _harmony = new Harmony(HarmonyId);

        LoadConfig();
        RegisterCommands(api);

        api.Event.SaveGameLoaded += OnSaveGameLoaded;
        api.Event.GameWorldSave += OnGameWorldSave;
        api.Event.ChunkColumnLoaded += OnChunkColumnLoaded;

        RestartTickListener();
    }

    private void LoadConfig()
    {
        if (_sapi == null)
        {
            return;
        }

        try
        {
            AutoKeepAliveConfig? loaded = _sapi.LoadModConfig<AutoKeepAliveConfig>(ConfigFileName);
            if (loaded == null)
            {
                _config = new AutoKeepAliveConfig();
                _sapi.StoreModConfig(_config, ConfigFileName);
                _sapi.Logger.Notification("[autokeepalive] Created default ModConfig/{0}.", ConfigFileName);
            }
            else
            {
                loaded.Normalize();
                _config = loaded;
            }
        }
        catch (Exception ex)
        {
            _sapi.Logger.Error("[autokeepalive] Failed to load ModConfig/{0}: {1}. Using defaults.", ConfigFileName, ex.Message);
            _config = new AutoKeepAliveConfig();
        }
    }

    private void RestartTickListener()
    {
        if (_sapi == null)
        {
            return;
        }

        if (_tickListenerId != 0)
        {
            _sapi.Event.UnregisterGameTickListener(_tickListenerId);
            _tickListenerId = 0;
        }

        _tickListenerId = _sapi.Event.RegisterGameTickListener(OnSweepTick, _config.SweepIntervalMs);
    }

    private void ResolveRulesAndPatch()
    {
        if (_sapi == null)
        {
            return;
        }

        _harmony?.UnpatchAll(HarmonyId);
        _loggedEvalError = false;

        var compiled = new List<CompiledTargetRule>();
        if (_config.Enabled)
        {
            foreach (TargetRuleConfig cfg in _config.Targets)
            {
                CompiledTargetRule? rule = CompiledTargetRule.TryCompile(cfg, _config.BorderMarginBlocks, _sapi.Logger);
                if (rule != null)
                {
                    compiled.Add(rule);
                }
            }
        }

        _rules = compiled;

        var patchedTypes = new HashSet<Type>();
        MethodInfo? postfix = typeof(AutoKeepAliveModSystem).GetMethod(
            nameof(OnTargetInitializePostfix),
            BindingFlags.Static | BindingFlags.NonPublic);

        if (_harmony != null && postfix != null)
        {
            var harmonyPostfix = new HarmonyMethod(postfix);
            foreach (CompiledTargetRule rule in _rules)
            {
                if (!patchedTypes.Add(rule.TargetType))
                {
                    continue;
                }

                MethodInfo? initMethod = rule.TargetType.GetMethod(
                    nameof(BlockEntity.Initialize),
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
                    binder: null,
                    types: new[] { typeof(ICoreAPI) },
                    modifiers: null);

                if (initMethod == null)
                {
                    _sapi.Logger.Notification(
                        "[autokeepalive] {0} does not override Initialize(ICoreAPI); it will be discovered on chunk load.",
                        rule.TargetType.FullName);
                    continue;
                }

                try
                {
                    _harmony.Patch(initMethod, postfix: harmonyPostfix);
                    _sapi.Logger.Notification("[autokeepalive] Watching {0} (border margin: {1} blocks).", rule.TargetType.FullName, rule.BorderMarginBlocks);
                }
                catch (Exception ex)
                {
                    _sapi.Logger.Warning("[autokeepalive] Failed to hook {0}.Initialize: {1}. Falling back to chunk-load discovery.", rule.TargetType.FullName, ex.Message);
                }
            }
        }
    }

    private static void OnTargetInitializePostfix(BlockEntity __instance)
    {
        AutoKeepAliveModSystem? self = _instance;
        if (self == null || __instance == null || __instance.Api?.Side != EnumAppSide.Server || __instance.Pos == null)
        {
            return;
        }

        self._tracked.Add(__instance.Pos.Copy());
    }

    private void OnSaveGameLoaded()
    {
        if (_sapi == null)
        {
            return;
        }

        _saveGameLoaded = true;
        ResolveRulesAndPatch();
        RestoreKeptPositions();
    }

    private void RestoreKeptPositions()
    {
        if (_sapi == null)
        {
            return;
        }

        byte[]? raw = _sapi.WorldManager.SaveGame.GetData(SaveKey);
        if (raw == null || raw.Length == 0)
        {
            return;
        }

        BlockPos[]? positions;
        try
        {
            positions = SerializerUtil.Deserialize<BlockPos[]>(raw);
        }
        catch (Exception ex)
        {
            _sapi.Logger.Warning("[autokeepalive] Could not read saved kept-positions list: {0}", ex.Message);
            return;
        }

        if (positions == null || positions.Length == 0)
        {
            return;
        }

        if (!_config.Enabled)
        {
            _sapi.Logger.Notification("[autokeepalive] Disabled in config; ignoring {0} saved position(s).", positions.Length);
            return;
        }

        DateTime now = DateTime.UtcNow;
        int restored = 0;
        foreach (BlockPos pos in positions)
        {
            if (pos == null)
            {
                continue;
            }

            if (_kept.Count >= _config.MaxKeptTargets)
            {
                _sapi.Logger.Warning("[autokeepalive] MaxKeptTargets ({0}) reached while restoring saved positions.", _config.MaxKeptTargets);
                break;
            }

            BlockPos copy = pos.Copy();
            if (!_kept.ContainsKey(copy))
            {
                _kept[copy] = new KeptEntry(copy, now, _config.BorderMarginBlocks, "(restored)");
                _tracked.Add(copy);
                PinColumns(copy, _config.BorderMarginBlocks);
                restored++;
            }
        }

        if (restored > 0)
        {
            _sapi.Logger.Notification("[autokeepalive] Restored {0} kept target position(s).", restored);
        }
    }

    private void OnGameWorldSave()
    {
        if (_sapi == null)
        {
            return;
        }

        BlockPos[] array = _kept.Keys.Select(p => p.Copy()).ToArray();
        _sapi.WorldManager.SaveGame.StoreData(SaveKey, SerializerUtil.Serialize(array));
    }

    private void OnChunkColumnLoaded(Vec2i chunkCoordinate, IWorldChunk[] chunks)
    {
        if (_rules.Count == 0 || chunks == null)
        {
            return;
        }

        for (int i = 0; i < chunks.Length; i++)
        {
            IWorldChunk? chunk = chunks[i];
            if (chunk?.BlockEntities == null || chunk.BlockEntities.Count == 0)
            {
                continue;
            }

            foreach (BlockEntity? be in chunk.BlockEntities.Values)
            {
                if (be != null && FindMatchingRule(be) != null)
                {
                    _tracked.Add(be.Pos.Copy());
                }
            }
        }
    }

    private CompiledTargetRule? FindMatchingRule(BlockEntity entity)
    {
        Type entityType = entity.GetType();
        for (int i = 0; i < _rules.Count; i++)
        {
            if (_rules[i].TargetType.IsAssignableFrom(entityType))
            {
                return _rules[i];
            }
        }

        return null;
    }

    private void OnSweepTick(float dt)
    {
        if (_sapi == null || !_saveGameLoaded)
        {
            return;
        }

        if (!_config.Enabled || _rules.Count == 0)
        {
            if (_kept.Count > 0)
            {
                ReleaseAllKept();
            }

            return;
        }

        DateTime now = DateTime.UtcNow;
        IBlockAccessor ba = _sapi.World.BlockAccessor;
        List<BlockPos>? dropFromTracked = null;
        List<KeptEntry>? toRelease = null;
        HashSet<(int cx, int cz)>? shrunkColumns = null;

        foreach (BlockPos pos in _tracked)
        {
            if (ba.GetChunkAtBlockPos(pos) == null)
            {
                if (_kept.TryGetValue(pos, out KeptEntry? keptUnloaded))
                {
                    PinColumns(pos, keptUnloaded.BorderMarginBlocks);
                }
                else
                {
                    (dropFromTracked ??= new List<BlockPos>()).Add(pos);
                }

                continue;
            }

            BlockEntity? be = ba.GetBlockEntity(pos);
            CompiledTargetRule? rule = be != null ? FindMatchingRule(be) : null;
            if (be == null || rule == null)
            {
                (dropFromTracked ??= new List<BlockPos>()).Add(pos);
                if (_kept.TryGetValue(pos, out KeptEntry? removedEntry))
                {
                    (toRelease ??= new List<KeptEntry>()).Add(removedEntry);
                }

                continue;
            }

            bool active = rule.IsActive(be, _sapi.Logger, ref _loggedEvalError);
            if (active)
            {
                if (_kept.TryGetValue(pos, out KeptEntry? existing))
                {
                    existing.LastActiveUtc = now;
                    existing.TypeName = be.GetType().Name;
                    if (existing.BorderMarginBlocks != rule.BorderMarginBlocks)
                    {
                        if (rule.BorderMarginBlocks < existing.BorderMarginBlocks)
                        {
                            (shrunkColumns ??= new HashSet<(int cx, int cz)>()).UnionWith(ColumnsOf(pos, existing.BorderMarginBlocks));
                        }

                        existing.BorderMarginBlocks = rule.BorderMarginBlocks;
                        PinColumns(pos, existing.BorderMarginBlocks);
                    }
                }
                else if (_kept.Count < _config.MaxKeptTargets)
                {
                    var entry = new KeptEntry(pos.Copy(), now, rule.BorderMarginBlocks, be.GetType().Name);
                    _kept[entry.Pos] = entry;
                    PinColumns(entry.Pos, entry.BorderMarginBlocks);
                    _sapi.Logger.Notification(
                        "[autokeepalive] Keeping chunk(s) loaded for {0} at {1} ({2}/{3}).",
                        entry.TypeName,
                        entry.Pos,
                        _kept.Count,
                        _config.MaxKeptTargets);
                }
                else if ((now - _lastLimitWarningUtc).TotalSeconds >= LimitWarningCooldownSeconds)
                {
                    _lastLimitWarningUtc = now;
                    _sapi.Logger.Warning(
                        "[autokeepalive] MaxKeptTargets ({0}) reached; cannot keep {1} at {2} loaded.",
                        _config.MaxKeptTargets,
                        be.GetType().Name,
                        pos);
                }
            }
            else if (_kept.TryGetValue(pos, out KeptEntry? idleEntry))
            {
                if ((now - idleEntry.LastActiveUtc).TotalSeconds >= _config.IdleGraceSeconds)
                {
                    (toRelease ??= new List<KeptEntry>()).Add(idleEntry);
                }
            }
        }

        // Ensure every kept entry stays tracked and pinned even if dropped externally.
        foreach (KeptEntry keptEntry in _kept.Values)
        {
            if (_tracked.Add(keptEntry.Pos) && ba.GetChunkAtBlockPos(keptEntry.Pos) == null)
            {
                PinColumns(keptEntry.Pos, keptEntry.BorderMarginBlocks);
            }
        }

        if (dropFromTracked != null)
        {
            foreach (BlockPos pos in dropFromTracked)
            {
                _tracked.Remove(pos);
            }
        }

        if (toRelease != null)
        {
            ReleaseEntries(toRelease);
        }

        if (shrunkColumns != null)
        {
            ReleaseRemovedColumns(shrunkColumns);
        }
    }

    private void ReleaseEntries(List<KeptEntry> released)
    {
        if (_sapi == null || released.Count == 0)
        {
            return;
        }

        foreach (KeptEntry entry in released)
        {
            _kept.Remove(entry.Pos);
            _sapi.Logger.Notification(
                "[autokeepalive] Releasing chunk(s) for {0} at {1} ({2}/{3}).",
                entry.TypeName,
                entry.Pos,
                _kept.Count,
                _config.MaxKeptTargets);
        }

        var needed = new HashSet<(int cx, int cz)>();
        foreach (KeptEntry remaining in _kept.Values)
        {
            foreach ((int cx, int cz) col in ColumnsOf(remaining.Pos, remaining.BorderMarginBlocks))
            {
                needed.Add(col);
            }
        }

        foreach (KeptEntry entry in released)
        {
            if (IsPlayerNear(entry.Pos))
            {
                continue;
            }

            foreach ((int cx, int cz) col in ColumnsOf(entry.Pos, entry.BorderMarginBlocks))
            {
                if (needed.Add(col))
                {
                    _sapi.WorldManager.UnloadChunkColumn(col.cx, col.cz);
                }
            }
        }
    }

    private int ReleaseAllKept()
    {
        if (_kept.Count == 0)
        {
            return 0;
        }

        List<KeptEntry> all = _kept.Values.ToList();
        ReleaseEntries(all);
        return all.Count;
    }

    private void ReleaseRemovedColumns(HashSet<(int cx, int cz)> previousColumns)
    {
        if (_sapi == null || previousColumns.Count == 0)
        {
            return;
        }

        var stillNeeded = new HashSet<(int cx, int cz)>();
        foreach (KeptEntry remaining in _kept.Values)
        {
            foreach ((int cx, int cz) col in ColumnsOf(remaining.Pos, remaining.BorderMarginBlocks))
            {
                stillNeeded.Add(col);
            }
        }

        int chunkSize = _sapi.WorldManager.ChunkSize;
        foreach ((int cx, int cz) col in previousColumns)
        {
            if (stillNeeded.Contains(col))
            {
                continue;
            }

            var center = new BlockPos(col.cx * chunkSize + chunkSize / 2, 0, col.cz * chunkSize + chunkSize / 2);
            if (!IsPlayerNear(center))
            {
                _sapi.WorldManager.UnloadChunkColumn(col.cx, col.cz);
            }
        }
    }

    private HashSet<(int cx, int cz)> SnapshotKeptColumns()
    {
        var cols = new HashSet<(int cx, int cz)>();
        foreach (KeptEntry entry in _kept.Values)
        {
            foreach ((int cx, int cz) col in ColumnsOf(entry.Pos, entry.BorderMarginBlocks))
            {
                cols.Add(col);
            }
        }

        return cols;
    }

    private IEnumerable<(int cx, int cz)> ColumnsOf(BlockPos pos, int margin)
    {
        int chunkSize = _sapi!.WorldManager.ChunkSize;
        if (margin <= 0)
        {
            yield return (FloorDiv(pos.X, chunkSize), FloorDiv(pos.Z, chunkSize));
            yield break;
        }

        var seen = new HashSet<(int, int)>();
        int[] offsets = { -margin, 0, margin };
        for (int i = 0; i < offsets.Length; i++)
        {
            for (int j = 0; j < offsets.Length; j++)
            {
                var col = (FloorDiv(pos.X + offsets[i], chunkSize), FloorDiv(pos.Z + offsets[j], chunkSize));
                if (seen.Add(col))
                {
                    yield return col;
                }
            }
        }
    }

    private static int FloorDiv(int value, int divisor)
    {
        return (int)Math.Floor((double)value / divisor);
    }

    private void PinColumns(BlockPos pos, int margin)
    {
        if (_sapi == null)
        {
            return;
        }

        foreach ((int cx, int cz) col in ColumnsOf(pos, margin))
        {
            _sapi.WorldManager.LoadChunkColumnPriority(col.cx, col.cz, new ChunkLoadOptions
            {
                KeepLoaded = true
            });
        }
    }

    private bool IsPlayerNear(BlockPos pos)
    {
        if (_sapi == null)
        {
            return false;
        }

        double clearance = _config.UnloadClearanceBlocks;
        IPlayer[] players = _sapi.World.AllOnlinePlayers;
        for (int i = 0; i < players.Length; i++)
        {
            EntityPlayer? entity = players[i]?.Entity;
            if (entity != null
                && Math.Abs(entity.Pos.X - pos.X) < clearance
                && Math.Abs(entity.Pos.Z - pos.Z) < clearance)
            {
                return true;
            }
        }

        return false;
    }

    private void ScanLoadedChunks()
    {
        if (_sapi == null || _rules.Count == 0)
        {
            return;
        }

        // Re-scan currently kept positions and already-loaded world chunks around online players
        // isn't exposed directly via IWorldManagerAPI without iterating; newly loaded chunks and
        // initialized entities populate _tracked automatically. Keep existing kept positions tracked.
        foreach (BlockPos pos in _kept.Keys)
        {
            _tracked.Add(pos);
        }
    }

    private void RegisterCommands(ICoreServerAPI api)
    {
        api.ChatCommands.Create("autokeepalive")
            .WithDescription("Inspect and manage automatic chunk keep-alive targets.")
            .RequiresPrivilege(Privilege.chat)
            .BeginSubCommand("status")
                .WithDescription("Show active keep-alive status.")
                .HandleWith(OnCommandStatus)
            .EndSubCommand()
            .BeginSubCommand("reload")
                .WithDescription("Reload ModConfig/autokeepalive.json and re-evaluate rules.")
                .RequiresPrivilege(Privilege.controlserver)
                .HandleWith(OnCommandReload)
            .EndSubCommand()
            .BeginSubCommand("clear")
                .WithDescription("Release all kept chunk columns and clear the saved list.")
                .RequiresPrivilege(Privilege.controlserver)
                .HandleWith(OnCommandClear)
            .EndSubCommand();
    }

    private TextCommandResult OnCommandStatus(TextCommandCallingArgs args)
    {
        var sb = new StringBuilder();
        sb.Append($"AutoKeepAlive: {(_config.Enabled ? "ON" : "OFF")} | Kept: {_kept.Count}/{_config.MaxKeptTargets} | Tracked: {_tracked.Count} | Rules: {_rules.Count}");

        bool isAdmin = args.Caller.Player == null || args.Caller.HasPrivilege(Privilege.controlserver);
        if (isAdmin && _rules.Count > 0)
        {
            sb.Append("\nTargets: ").Append(string.Join(", ", _rules.Select(r => $"{r.TargetType.Name} (margin={r.BorderMarginBlocks})")));
        }

        if (isAdmin && _kept.Count > 0)
        {
            DateTime now = DateTime.UtcNow;
            foreach (KeptEntry entry in _kept.Values)
            {
                int idleSec = Math.Max(0, (int)(now - entry.LastActiveUtc).TotalSeconds);
                string cols = string.Join(", ", ColumnsOf(entry.Pos, entry.BorderMarginBlocks).Select(c => $"({c.cx},{c.cz})"));
                sb.Append($"\n- {entry.TypeName} @ {entry.Pos.X},{entry.Pos.Y},{entry.Pos.Z} | idle={idleSec}s | chunks={cols}");
            }
        }

        return TextCommandResult.Success(sb.ToString());
    }

    private TextCommandResult OnCommandReload(TextCommandCallingArgs args)
    {
        HashSet<(int cx, int cz)> before = SnapshotKeptColumns();

        LoadConfig();
        RestartTickListener();
        ResolveRulesAndPatch();
        ScanLoadedChunks();
        OnSweepTick(0f);

        HashSet<(int cx, int cz)> after = SnapshotKeptColumns();
        if (before.Except(after).Any())
        {
            ReleaseRemovedColumns(before);
        }

        return TextCommandResult.Success(
            $"Reloaded {ConfigFileName}: enabled={_config.Enabled}, rules={_rules.Count}, kept={_kept.Count}/{_config.MaxKeptTargets}.");
    }

    private TextCommandResult OnCommandClear(TextCommandCallingArgs args)
    {
        int released = ReleaseAllKept();
        OnGameWorldSave();
        return TextCommandResult.Success($"Cleared {released} kept target(s).");
    }

    public override void Dispose()
    {
        if (_sapi != null)
        {
            _sapi.Event.SaveGameLoaded -= OnSaveGameLoaded;
            _sapi.Event.GameWorldSave -= OnGameWorldSave;
            _sapi.Event.ChunkColumnLoaded -= OnChunkColumnLoaded;

            if (_tickListenerId != 0)
            {
                _sapi.Event.UnregisterGameTickListener(_tickListenerId);
                _tickListenerId = 0;
            }
        }

        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _kept.Clear();
        _tracked.Clear();
        _rules.Clear();
        _sapi = null;

        if (_instance == this)
        {
            _instance = null;
        }
    }
}
