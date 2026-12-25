using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace BigHeadMode;

public class BigHeadModeConfig : BasePluginConfig
{
    [JsonPropertyName("EnabledByDefault")]
    public bool EnabledByDefault { get; set; } = true;

    [JsonPropertyName("DynamicKdScaling")]
    public bool DynamicKdScaling { get; set; } = true;

    [JsonPropertyName("BaseScale")]
    public float BaseScale { get; set; } = 1.0f;

    [JsonPropertyName("MinScale")]
    public float MinScale { get; set; } = 0.60f;

    [JsonPropertyName("MaxScale")]
    public float MaxScale { get; set; } = 2.50f;

    // 平滑系数：Scale = BaseScale * ((Kills + KdSmoothing) / (Deaths + KdSmoothing)) ^ KdExponent
    // 0杀0死 或 KD=1.0 时恒为 1.0x；8杀0死约 2.42x；0杀4死约 0.60x
    [JsonPropertyName("KdSmoothing")]
    public float KdSmoothing { get; set; } = 2.0f;

    [JsonPropertyName("KdExponent")]
    public float KdExponent { get; set; } = 0.55f;

    [JsonPropertyName("AnnounceToggleInChat")]
    public bool AnnounceToggleInChat { get; set; } = true;

    [JsonPropertyName("AdminPermission")]
    public string AdminPermission { get; set; } = "@css/generic";
}

[MinimumApiVersion(300)]
public class BigHeadModePlugin : BasePlugin, IPluginConfig<BigHeadModeConfig>
{
    private const int BigHeadMutatorBit = 1 << 0;
    private const string GameRulesClass = "CCSGameRules";
    private const string ActiveMutatorsField = "m_nActiveMutators";
    private const string ChainEntityField = "__m_pChainEntity";
    private const string PlayerPawnClass = "CCSPlayerPawn";
    private const string BigHeadScaleField = "m_flBigHeadScale";

    public override string ModuleName => "BigHeadMode";
    public override string ModuleVersion => "1.0.0";
    public override string ModuleAuthor => "Jasonlee155";
    public override string ModuleDescription => "Force-enables Valve's official CS2 Big Head mutator with live K/D dynamic head scaling.";

    public BigHeadModeConfig Config { get; set; } = new();

    private bool _isEnabled = true;
    private bool _dynamicKdEnabled = true;
    private bool _schemaChecked;
    private bool _schemaSupported;
    private readonly Dictionary<int, float> _manualScaleOverrides = new();

    public void OnConfigParsed(BigHeadModeConfig config)
    {
        config.BaseScale = ClampFinite(config.BaseScale, 0.2f, 5.0f, 1.0f);
        config.MinScale = ClampFinite(config.MinScale, 0.2f, 5.0f, 0.60f);
        config.MaxScale = ClampFinite(config.MaxScale, config.MinScale, 5.0f, 2.50f);
        config.KdSmoothing = ClampFinite(config.KdSmoothing, 0.5f, 20.0f, 2.0f);
        config.KdExponent = ClampFinite(config.KdExponent, 0.1f, 2.0f, 0.55f);

        Config = config;
        _isEnabled = config.EnabledByDefault;
        _dynamicKdEnabled = config.DynamicKdScaling;
    }

    public override void Load(bool hotReload)
    {
        RegisterListener<Listeners.OnMapStart>(OnMapStart);
        RegisterListener<Listeners.OnClientDisconnect>(OnClientDisconnect);

        if (hotReload)
        {
            Server.NextFrame(() =>
            {
                if (!EnsureSchemaSupported())
                    return;

                ApplyGlobalMutatorState(_isEnabled);
                RefreshAllAlivePlayers();
            });
        }
    }

    public override void Unload(bool hotReload)
    {
        RemoveListener<Listeners.OnMapStart>(OnMapStart);
        RemoveListener<Listeners.OnClientDisconnect>(OnClientDisconnect);
        _manualScaleOverrides.Clear();

        try
        {
            if (_schemaSupported)
            {
                ResetAllAlivePlayersScale();
                ApplyGlobalMutatorState(false);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[BigHeadMode] Cleanup skipped during unload (map or entities unavailable).");
        }
    }

    private void OnMapStart(string mapName)
    {
        _manualScaleOverrides.Clear();

        // 地图刚加载时 cs_gamerules 可能尚未完成初始化，延迟到下一帧以及回合开始时同步
        Server.NextFrame(() =>
        {
            if (!EnsureSchemaSupported())
                return;

            ApplyGlobalMutatorState(_isEnabled);
        });
    }

    private void OnClientDisconnect(int playerSlot)
    {
        _manualScaleOverrides.Remove(playerSlot);
    }

    [GameEventHandler(HookMode.Post)]
    public HookResult OnRoundPrestart(EventRoundPrestart @event, GameEventInfo info)
    {
        if (_isEnabled && EnsureSchemaSupported())
        {
            ApplyGlobalMutatorState(true);
        }

        return HookResult.Continue;
    }

    [GameEventHandler(HookMode.Post)]
    public HookResult OnRoundStart(EventRoundStart @event, GameEventInfo info)
    {
        Server.NextFrame(() =>
        {
            if (!EnsureSchemaSupported())
                return;

            ApplyGlobalMutatorState(_isEnabled);
            if (_isEnabled)
            {
                RefreshAllAlivePlayers();
            }
        });

        return HookResult.Continue;
    }

    [GameEventHandler(HookMode.Post)]
    public HookResult OnWarmupEnd(EventWarmupEnd @event, GameEventInfo info)
    {
        Server.NextFrame(() =>
        {
            if (!EnsureSchemaSupported())
                return;

            ApplyGlobalMutatorState(_isEnabled);
            if (_isEnabled)
            {
                RefreshAllAlivePlayers();
            }
        });

        return HookResult.Continue;
    }

    [GameEventHandler(HookMode.Post)]
    public HookResult OnPlayerSpawn(EventPlayerSpawn @event, GameEventInfo info)
    {
        if (!_isEnabled)
            return HookResult.Continue;

        var player = @event.Userid;
        if (player == null || !player.IsValid)
            return HookResult.Continue;

        int slot = player.Slot;
        Server.NextFrame(() =>
        {
            if (!_isEnabled || !EnsureSchemaSupported())
                return;

            var target = Utilities.GetPlayerFromSlot(slot);
            if (IsAliveValidPlayer(target))
            {
                ApplyCalculatedScale(target!);
            }
        });

        return HookResult.Continue;
    }

    [GameEventHandler(HookMode.Post)]
    public HookResult OnPlayerDeath(EventPlayerDeath @event, GameEventInfo info)
    {
        if (!_isEnabled || !_dynamicKdEnabled)
            return HookResult.Continue;

        var attacker = @event.Attacker;
        if (attacker == null || !attacker.IsValid)
            return HookResult.Continue;

        int attackerSlot = attacker.Slot;

        // 延迟一帧等待 ActionTrackingServices.MatchStats 完成击杀/死亡计数更新，实时放大/缩小击杀者的头
        Server.NextFrame(() =>
        {
            if (!_isEnabled || !_dynamicKdEnabled || !EnsureSchemaSupported())
                return;

            var liveAttacker = Utilities.GetPlayerFromSlot(attackerSlot);
            if (IsAliveValidPlayer(liveAttacker))
            {
                ApplyCalculatedScale(liveAttacker!);
            }
        });

        return HookResult.Continue;
    }

    [ConsoleCommand("css_bighead", "开启/关闭官方大头模式: css_bighead [on|off|toggle|status]")]
    [CommandHelper(minArgs: 0, usage: "[on|off|toggle|status]", whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    public void OnBigHeadCommand(CCSPlayerController? caller, CommandInfo command)
    {
        if (!HasAdminAccess(caller, command))
            return;

        if (!EnsureSchemaSupported())
        {
            Reply(caller, command, "当前 CS2 服务端 Schema 不包含 m_nActiveMutators 或 m_flBigHeadScale，无法启用大头模式。");
            return;
        }

        string action = command.ArgCount >= 2 ? command.GetArg(1).Trim().ToLowerInvariant() : "toggle";

        if (action is "status" or "info")
        {
            int rawMutators = GetCurrentActiveMutators();
            Reply(caller, command,
                $"状态: {(_isEnabled ? "已开启" : "已关闭")} | 动态KD缩放: {(_dynamicKdEnabled ? "开启" : "关闭")} | 范围: {Config.MinScale:F2}x ~ {Config.MaxScale:F2}x | ActiveMutators: 0x{rawMutators:X}");
            return;
        }

        bool targetState;
        if (action is "on" or "1" or "true" or "enable")
        {
            targetState = true;
        }
        else if (action is "off" or "0" or "false" or "disable")
        {
            targetState = false;
        }
        else if (action is "toggle" or "")
        {
            targetState = !_isEnabled;
        }
        else
        {
            Reply(caller, command, "用法: css_bighead [on|off|toggle|status]");
            return;
        }

        _isEnabled = targetState;
        ApplyGlobalMutatorState(_isEnabled);

        if (_isEnabled)
        {
            RefreshAllAlivePlayers();
        }
        else
        {
            ResetAllAlivePlayersScale();
        }

        string stateText = _isEnabled ? "已开启" : "已关闭";
        Reply(caller, command, $"官方大头模式 {stateText}。");

        if (Config.AnnounceToggleInChat)
        {
            Server.PrintToChatAll($" {ChatColors.Green}[BigHead]{ChatColors.Default} 大头模式 {(_isEnabled ? $"{ChatColors.Lime}已开启" : $"{ChatColors.LightRed}已关闭")}{ChatColors.Default}！");
        }
    }

    [ConsoleCommand("css_bighead_kd", "开启/关闭按实时 KD 动态缩放头部: css_bighead_kd [on|off|toggle]")]
    [CommandHelper(minArgs: 0, usage: "[on|off|toggle]", whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    public void OnBigHeadKdCommand(CCSPlayerController? caller, CommandInfo command)
    {
        if (!HasAdminAccess(caller, command))
            return;

        string action = command.ArgCount >= 2 ? command.GetArg(1).Trim().ToLowerInvariant() : "toggle";

        if (action is "on" or "1" or "true")
            _dynamicKdEnabled = true;
        else if (action is "off" or "0" or "false")
            _dynamicKdEnabled = false;
        else if (action is "toggle" or "")
            _dynamicKdEnabled = !_dynamicKdEnabled;
        else
        {
            Reply(caller, command, "用法: css_bighead_kd [on|off|toggle]");
            return;
        }

        if (_isEnabled && EnsureSchemaSupported())
        {
            RefreshAllAlivePlayers();
        }

        Reply(caller, command, $"动态 KD 头部缩放已{(_dynamicKdEnabled ? "开启" : $"关闭（统一使用基础倍率 {Config.BaseScale:F2}x）")}。");
    }

    [ConsoleCommand("css_bighead_scale", "手动锁定玩家头部倍率或恢复自动 KD 计算: css_bighead_scale <@all|@ct|@t|@me|#userid|玩家名> <倍率|reset>")]
    [CommandHelper(minArgs: 2, usage: "<@all|@ct|@t|@me|#userid|name> <scale|reset>", whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    public void OnBigHeadScaleCommand(CCSPlayerController? caller, CommandInfo command)
    {
        if (!HasAdminAccess(caller, command))
            return;

        if (!EnsureSchemaSupported())
        {
            Reply(caller, command, "当前 CS2 服务端 Schema 不支持大头模式字段。");
            return;
        }

        string targetPattern = command.GetArg(1).Trim();
        string valueArg = command.GetArg(2).Trim().ToLowerInvariant();

        var targets = ResolveTargets(targetPattern, caller);
        if (targets.Count == 0)
        {
            Reply(caller, command, $"未找到匹配的目标玩家: {targetPattern}");
            return;
        }

        if (valueArg is "reset" or "auto" or "kd")
        {
            foreach (var player in targets)
            {
                _manualScaleOverrides.Remove(player.Slot);
                if (_isEnabled && IsAliveValidPlayer(player))
                {
                    ApplyCalculatedScale(player);
                }
            }

            Reply(caller, command, $"已将 {targets.Count} 名玩家恢复为动态 KD 头部缩放。");
            return;
        }

        if (!float.TryParse(valueArg, NumberStyles.Float, CultureInfo.InvariantCulture, out float customScale) ||
            !float.IsFinite(customScale) || customScale <= 0.1f || customScale > 10.0f)
        {
            Reply(caller, command, "倍率必须是 0.1 ~ 10.0 之间的数字，或填 reset 恢复自动 KD 缩放。");
            return;
        }

        if (!_isEnabled)
        {
            _isEnabled = true;
            ApplyGlobalMutatorState(true);
        }

        foreach (var player in targets)
        {
            _manualScaleOverrides[player.Slot] = customScale;
            if (IsAliveValidPlayer(player))
            {
                SetPawnBigHeadScale(player.PlayerPawn.Value!, customScale);
            }
        }

        Reply(caller, command, $"已将 {targets.Count} 名玩家的头部倍率设为 {customScale:F2}x。");
    }

    private bool EnsureSchemaSupported()
    {
        if (_schemaChecked)
            return _schemaSupported;

        _schemaChecked = true;
        try
        {
            bool hasMutators = Schema.IsSchemaFieldNetworked(GameRulesClass, ActiveMutatorsField);
            bool hasHeadScale = Schema.IsSchemaFieldNetworked(PlayerPawnClass, BigHeadScaleField);
            int chainOffset = Schema.GetSchemaOffset(GameRulesClass, ChainEntityField);

            _schemaSupported = hasMutators && hasHeadScale && chainOffset > 0;
            if (!_schemaSupported)
            {
                Logger.LogError(
                    "[BigHeadMode] Schema check failed (m_nActiveMutators={HasMutators}, m_flBigHeadScale={HasHeadScale}, chainOffset={ChainOffset}).",
                    hasMutators, hasHeadScale, chainOffset);
            }
        }
        catch (Exception ex)
        {
            _schemaSupported = false;
            Logger.LogError(ex, "[BigHeadMode] Failed to query CS2 schema for Big Head Mode.");
        }

        return _schemaSupported;
    }

    private static CCSGameRules? TryGetGameRules()
    {
        var proxy = Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault();
        if (proxy == null || !proxy.IsValid || proxy.GameRules == null || proxy.GameRules.Handle == IntPtr.Zero)
            return null;

        return proxy.GameRules;
    }

    private static int GetCurrentActiveMutators()
    {
        var rules = TryGetGameRules();
        if (rules == null)
            return 0;

        return Schema.GetRef<int>(rules.Handle, GameRulesClass, ActiveMutatorsField);
    }

    private static void ApplyGlobalMutatorState(bool enabled)
    {
        var rules = TryGetGameRules();
        if (rules == null)
            return;

        ref int activeMutators = ref Schema.GetRef<int>(rules.Handle, GameRulesClass, ActiveMutatorsField);
        int updated = enabled
            ? (activeMutators | BigHeadMutatorBit)
            : (activeMutators & ~BigHeadMutatorBit);

        if (updated == activeMutators)
            return;

        activeMutators = updated;

        int mutatorOffset = Schema.GetSchemaOffset(GameRulesClass, ActiveMutatorsField);
        int chainOffset = Schema.GetSchemaOffset(GameRulesClass, ChainEntityField);
        NativeAPI.SchemaNetworkStateChanged(
            rules.Handle + chainOffset,
            (uint)mutatorOffset,
            uint.MaxValue,
            uint.MaxValue);
    }

    private void RefreshAllAlivePlayers()
    {
        foreach (var player in Utilities.GetPlayers())
        {
            if (IsAliveValidPlayer(player))
            {
                ApplyCalculatedScale(player);
            }
        }
    }

    private static void ResetAllAlivePlayersScale()
    {
        foreach (var player in Utilities.GetPlayers())
        {
            if (IsAliveValidPlayer(player))
            {
                SetPawnBigHeadScale(player.PlayerPawn.Value!, 1.0f);
            }
        }
    }

    private void ApplyCalculatedScale(CCSPlayerController player)
    {
        var pawn = player.PlayerPawn.Value;
        if (pawn == null || !pawn.IsValid)
            return;

        float targetScale;
        if (_manualScaleOverrides.TryGetValue(player.Slot, out float manualScale))
        {
            targetScale = manualScale;
        }
        else if (_dynamicKdEnabled)
        {
            int kills = Math.Max(0, player.ActionTrackingServices?.MatchStats.Kills ?? 0);
            int deaths = Math.Max(0, player.ActionTrackingServices?.MatchStats.Deaths ?? 0);
            targetScale = ComputeKdScale(kills, deaths);
        }
        else
        {
            targetScale = Config.BaseScale;
        }

        SetPawnBigHeadScale(pawn, targetScale);
    }

    private float ComputeKdScale(int kills, int deaths)
    {
        float smooth = Config.KdSmoothing;
        float smoothedRatio = (kills + smooth) / (deaths + smooth);
        float rawScale = Config.BaseScale * MathF.Pow(smoothedRatio, Config.KdExponent);
        return Math.Clamp(rawScale, Config.MinScale, Config.MaxScale);
    }

    private static void SetPawnBigHeadScale(CCSPlayerPawn pawn, float scale)
    {
        if (!pawn.IsValid || pawn.Handle == IntPtr.Zero || !float.IsFinite(scale) || scale <= 0f)
            return;

        ref float currentScale = ref Schema.GetRef<float>(pawn.Handle, PlayerPawnClass, BigHeadScaleField);
        if (MathF.Abs(currentScale - scale) < 0.005f)
            return;

        currentScale = scale;
        Utilities.SetStateChanged(pawn, PlayerPawnClass, BigHeadScaleField);
    }

    private static bool IsAliveValidPlayer(CCSPlayerController? player)
    {
        if (player == null || !player.IsValid || player.IsHLTV)
            return false;

        var pawn = player.PlayerPawn.Value;
        return pawn != null && pawn.IsValid && pawn.LifeState == (byte)LifeState_t.LIFE_ALIVE;
    }

    private bool HasAdminAccess(CCSPlayerController? caller, CommandInfo command)
    {
        if (caller == null)
            return true;

        if (string.IsNullOrWhiteSpace(Config.AdminPermission) ||
            AdminManager.PlayerHasPermissions(caller, Config.AdminPermission))
        {
            return true;
        }

        Reply(caller, command, $"权限不足（需要 {Config.AdminPermission}）。");
        return false;
    }

    private static void Reply(CCSPlayerController? caller, CommandInfo command, string message)
    {
        if (caller == null)
        {
            Server.PrintToConsole($"[BigHeadMode] {message}");
            return;
        }

        command.ReplyToCommand($" {ChatColors.Green}[BigHead]{ChatColors.Default} {message}");
    }

    private static List<CCSPlayerController> ResolveTargets(string pattern, CCSPlayerController? caller)
    {
        var allPlayers = Utilities.GetPlayers().Where(p => p.IsValid && !p.IsHLTV).ToList();

        switch (pattern.ToLowerInvariant())
        {
            case "@all":
                return allPlayers;
            case "@ct":
                return allPlayers.Where(p => p.Team == CsTeam.CounterTerrorist).ToList();
            case "@t":
                return allPlayers.Where(p => p.Team == CsTeam.Terrorist).ToList();
            case "@bots":
                return allPlayers.Where(p => p.IsBot).ToList();
            case "@humans":
                return allPlayers.Where(p => !p.IsBot).ToList();
            case "@me":
                return caller != null && caller.IsValid ? new List<CCSPlayerController> { caller } : new List<CCSPlayerController>();
        }

        if (pattern.StartsWith('#') && int.TryParse(pattern.AsSpan(1), out int userId))
        {
            var byUserId = Utilities.GetPlayerFromUserid(userId);
            return byUserId != null && byUserId.IsValid
                ? new List<CCSPlayerController> { byUserId }
                : new List<CCSPlayerController>();
        }

        if (ulong.TryParse(pattern, out ulong steamId64))
        {
            var matchBySteam = allPlayers.FirstOrDefault(p => p.SteamID == steamId64);
            if (matchBySteam != null)
                return new List<CCSPlayerController> { matchBySteam };
        }

        return allPlayers
            .Where(p => !string.IsNullOrEmpty(p.PlayerName) &&
                        p.PlayerName.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static float ClampFinite(float value, float min, float max, float fallback)
    {
        if (!float.IsFinite(value))
            return fallback;

        return Math.Clamp(value, min, max);
    }
}
