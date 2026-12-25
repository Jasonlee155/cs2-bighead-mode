using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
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
    private const string PlayerPawnClass = "CCSPlayerPawn";
    private const string BigHeadScaleField = "m_flBigHeadScale";

    public override string ModuleName => "BigHeadMode";
    public override string ModuleVersion => "1.0.2";
    public override string ModuleAuthor => "Jasonlee155";
    public override string ModuleDescription => "Force-enables Valve's official CS2 Big Head mutator with native reset interception and live K/D scaling.";

    public BigHeadModeConfig Config { get; set; } = new();

    private bool _isEnabled = true;
    private bool _dynamicKdEnabled = true;
    private bool _schemaChecked;
    private bool _schemaSupported;

    private readonly Dictionary<int, float> _manualScaleOverrides = new();
    private readonly Dictionary<IntPtr, float> _desiredPawnScales = new();

    // CS2 服务端每帧都会调用原生 BigHeadScaleReset(CCSPlayerPawn*) 将非官方休闲服的 m_flBigHeadScale 重置回 1.0f；
    // 这里同时使用原生函数 Post-Hook（保障帧内射线/Hitbox 同样生效）+ OnTick 帧末兜底（防止未来游戏更新改特征码后失效）。
    private MemoryFunctionVoid<IntPtr>? _bigHeadResetFunc;
    private Func<DynamicHook, HookResult>? _resetPostDelegate;
    private bool _resetHookAttached;
    private long _resetInterceptCount;
    private int _tickCounter;

    public void OnConfigParsed(BigHeadModeConfig config)
    {
        config.BaseScale = ClampFinite(config.BaseScale, 0.2f, 10.0f, 1.0f);
        config.MinScale = ClampFinite(config.MinScale, 0.2f, 10.0f, 0.60f);
        config.MaxScale = ClampFinite(config.MaxScale, config.MinScale, 10.0f, 2.50f);
        config.KdSmoothing = ClampFinite(config.KdSmoothing, 0.5f, 20.0f, 2.0f);
        config.KdExponent = ClampFinite(config.KdExponent, 0.1f, 2.0f, 0.55f);

        Config = config;
        _isEnabled = config.EnabledByDefault;
        _dynamicKdEnabled = config.DynamicKdScaling;
    }

    public override void Load(bool hotReload)
    {
        RegisterListener<Listeners.OnMapStart>(OnMapStart);
        RegisterListener<Listeners.OnMapEnd>(OnMapEnd);
        RegisterListener<Listeners.OnClientDisconnect>(OnClientDisconnect);
        RegisterListener<Listeners.OnTick>(OnTick);

        Server.NextFrame(() =>
        {
            if (!EnsureSchemaSupported())
                return;

            TryAttachNativeResetHook();

            if (TryGetGameRules() != null)
            {
                ApplyGlobalMutatorState(_isEnabled);
                if (_isEnabled)
                {
                    RefreshAllAlivePlayers();
                }
            }
        });
    }

    public override void Unload(bool hotReload)
    {
        DetachNativeResetHook();

        RemoveListener<Listeners.OnTick>(OnTick);
        RemoveListener<Listeners.OnMapStart>(OnMapStart);
        RemoveListener<Listeners.OnMapEnd>(OnMapEnd);
        RemoveListener<Listeners.OnClientDisconnect>(OnClientDisconnect);

        _manualScaleOverrides.Clear();
        _desiredPawnScales.Clear();

        try
        {
            if (_schemaSupported && TryGetGameRules() != null)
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

    private void TryAttachNativeResetHook()
    {
        if (_resetHookAttached)
            return;

        try
        {
            int scaleOffset = Schema.GetSchemaOffset(PlayerPawnClass, BigHeadScaleField);
            byte b0 = (byte)(scaleOffset & 0xFF);
            byte b1 = (byte)((scaleOffset >> 8) & 0xFF);
            byte b2 = (byte)((scaleOffset >> 16) & 0xFF);
            byte b3 = (byte)((scaleOffset >> 24) & 0xFF);

            string signature;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                // 动态填入当前服务端 CCSPlayerPawn::m_flBigHeadScale 真实偏移（规避不同版本 0x3574 / 0x3540 偏移漂移）
                signature =
                    $"55 48 89 E5 41 57 41 56 41 55 41 54 53 48 89 FB 48 81 EC ? ? 00 00 E8 ? ? ? ? 48 85 C0 74 13 49 89 C4 48 89 C7 E8 ? ? ? ? 4C 89 E7 E8 ? ? ? ? F3 0F 10 0D ? ? ? ? 0F 2E 8B {b0:X2} {b1:X2} {b2:X2} {b3:X2}";
            }
            else
            {
                signature =
                    "48 8B C4 57 48 81 EC 70 01 00 00 83 B9 ? ? 00 00 00 48 8B F9 0F 85 ? ? 00 00 48 89 58 08 48 89 70 18 E8 ? ? ? ? 48 8B D8 48 85 C0 74 10 48 8B C8 E8 ? ? ? ? 48 8B CB E8 ? ? ? ? F3 0F 10 87 ? ? 00 00 0F 2E 05 ? ? ? ? 7A";
            }

            var candidate = new MemoryFunctionVoid<IntPtr>(signature);
            if (candidate.Handle == IntPtr.Zero && RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                // 宽泛通配兜底特征码
                candidate = new MemoryFunctionVoid<IntPtr>(
                    "55 48 89 E5 41 57 41 56 41 55 41 54 53 48 89 FB 48 81 EC ? ? 00 00 E8 ? ? ? ? 48 85 C0 74 13 49 89 C4 48 89 C7 E8 ? ? ? ? 4C 89 E7 E8 ? ? ? ? F3 0F 10 0D ? ? ? ? 0F 2E 8B ? ? 00 00");
            }

            if (candidate.Handle != IntPtr.Zero)
            {
                _bigHeadResetFunc = candidate;
                _resetPostDelegate = OnBigHeadResetPost;
                _bigHeadResetFunc.Hook(_resetPostDelegate, HookMode.Post);
                _resetHookAttached = true;
                Logger.LogInformation("[BigHeadMode] Attached native BigHeadScaleReset Post-Hook at 0x{Addr:X}.", candidate.Handle);
            }
            else
            {
                Logger.LogWarning("[BigHeadMode] Native BigHeadScaleReset signature not matched; falling back to OnTick enforcement.");
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[BigHeadMode] Failed to attach native BigHeadScaleReset Post-Hook; falling back to OnTick enforcement.");
        }
    }

    private void DetachNativeResetHook()
    {
        if (!_resetHookAttached || _bigHeadResetFunc == null || _resetPostDelegate == null)
            return;

        try
        {
            _bigHeadResetFunc.Unhook(_resetPostDelegate, HookMode.Post);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[BigHeadMode] Failed to unhook BigHeadScaleReset cleanly.");
        }
        finally
        {
            _resetHookAttached = false;
            _resetPostDelegate = null;
            _bigHeadResetFunc = null;
        }
    }

    private HookResult OnBigHeadResetPost(DynamicHook hook)
    {
        if (!_isEnabled || !_schemaSupported || _desiredPawnScales.Count == 0)
            return HookResult.Continue;

        IntPtr pawnPtr = hook.GetParam<IntPtr>(0);
        if (pawnPtr == IntPtr.Zero || !_desiredPawnScales.TryGetValue(pawnPtr, out float targetScale))
            return HookResult.Continue;

        ref float currentScale = ref Schema.GetRef<float>(pawnPtr, PlayerPawnClass, BigHeadScaleField);
        if (MathF.Abs(currentScale - targetScale) >= 0.005f)
        {
            currentScale = targetScale;
            var pawn = new CCSPlayerPawn(pawnPtr);
            if (pawn.IsValid)
            {
                Utilities.SetStateChanged(pawn, PlayerPawnClass, BigHeadScaleField);
                _resetInterceptCount++;
            }
        }

        return HookResult.Continue;
    }

    private void OnTick()
    {
        if (!_isEnabled || !_schemaSupported)
            return;

        _tickCounter++;

        // 确保 GameRules 的大头变异器标志位始终在线（防止引擎或第三方竞技插件覆盖）
        ApplyGlobalMutatorState(true);

        // 若原生 Post-Hook 已挂载，每 32 tick 校验一次缓存；若未挂载则每 tick 在 GameFrame 末尾快照序列化前强制写回
        if (_resetHookAttached && (_tickCounter & 31) != 0)
            return;

        int maxPlayers = Server.MaxPlayers;
        for (int slot = 0; slot < maxPlayers; slot++)
        {
            var player = Utilities.GetPlayerFromSlot(slot);
            if (!IsAliveValidPlayer(player))
                continue;

            ApplyCalculatedScale(player!);
        }
    }

    private void OnMapStart(string mapName)
    {
        _manualScaleOverrides.Clear();
        _desiredPawnScales.Clear();

        Server.NextFrame(() =>
        {
            if (!EnsureSchemaSupported())
                return;

            TryAttachNativeResetHook();
            ApplyGlobalMutatorState(_isEnabled);
        });
    }

    private void OnMapEnd()
    {
        _desiredPawnScales.Clear();
    }

    private void OnClientDisconnect(int playerSlot)
    {
        _manualScaleOverrides.Remove(playerSlot);
    }

    [GameEventHandler(HookMode.Post)]
    public HookResult OnRoundPrestart(EventRoundPrestart @event, GameEventInfo info)
    {
        _desiredPawnScales.Clear();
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
        var victim = @event.Userid;
        if (victim != null && victim.IsValid && victim.PlayerPawn.Value != null)
        {
            _desiredPawnScales.Remove(victim.PlayerPawn.Value.Handle);
        }

        if (!_isEnabled || !_dynamicKdEnabled)
            return HookResult.Continue;

        var attacker = @event.Attacker;
        if (attacker == null || !attacker.IsValid)
            return HookResult.Continue;

        int attackerSlot = attacker.Slot;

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
            var sampleScales = Utilities.GetPlayers()
                .Where(IsAliveValidPlayer)
                .Take(5)
                .Select(p =>
                {
                    float s = Schema.GetRef<float>(p.PlayerPawn.Value!.Handle, PlayerPawnClass, BigHeadScaleField);
                    return $"{p.PlayerName}:{s:F2}x";
                });
            string sampleText = string.Join(", ", sampleScales);
            if (string.IsNullOrEmpty(sampleText))
                sampleText = "无存活玩家";

            Reply(caller, command,
                $"状态:{(_isEnabled ? "开" : "关")} | KD缩放:{(_dynamicKdEnabled ? "开" : "关")} | 原生Hook:{(_resetHookAttached ? $"已挂载(拦截{_resetInterceptCount}次)" : "OnTick兜底")} | Mutators:0x{rawMutators:X} | 当前倍率:[{sampleText}]");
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
            _desiredPawnScales.Clear();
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
                var pawn = player.PlayerPawn.Value!;
                _desiredPawnScales[pawn.Handle] = customScale;
                SetPawnBigHeadScale(pawn, customScale);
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

            _schemaSupported = hasMutators && hasHeadScale;
            if (!_schemaSupported)
            {
                Logger.LogError(
                    "[BigHeadMode] Schema check failed (m_nActiveMutators={HasMutators}, m_flBigHeadScale={HasHeadScale}).",
                    hasMutators, hasHeadScale);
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
        var rules = Utilities.GetGameRules();
        if (rules == null || rules.Handle == IntPtr.Zero)
            return null;

        return rules;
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
        NativeAPI.SchemaNetworkStateChanged(
            rules.__m_pChainEntity.Handle,
            (uint)mutatorOffset,
            uint.MaxValue,
            uint.MaxValue);
    }

    private void RefreshAllAlivePlayers()
    {
        _desiredPawnScales.Clear();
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
        if (pawn == null || !pawn.IsValid || pawn.Handle == IntPtr.Zero)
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

        _desiredPawnScales[pawn.Handle] = targetScale;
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
