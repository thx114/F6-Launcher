using CommunityToolkit.Mvvm.Messaging;
using HoYoShadeHub.Core;
using HoYoShadeHub.Core.HoYoPlay;
using HoYoShadeHub.Extensions.Dlls;
using HoYoShadeHub.Extensions.Games;
using HoYoShadeHub.Extensions.Models;
using HoYoShadeHub.Extensions.ReShade;
using HoYoShadeHub.Extensions.Services;
using HoYoShadeHub.Features.GameLauncher;
using HoYoShadeHub.Features.GameSetting;
using HoYoShadeHub.Features.GameSelector;
using HoYoShadeHub.Features.OptiScaler;
using HoYoShadeHub.Features.Screenshot;
using HoYoShadeHub.Features.Xxmi;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace HoYoShadeHub.Features.Plugins;

/// <summary>执行 auto.json 自定义动作（或内置动作）时的上下文：当前游戏 / 宿主 / 插件服务 / 页面</summary>
public sealed class LauncherActionContext
{
    public PackAutoActionSnapshot? PackSnapshot { get; init; }
    public string? ExpectedPackHash { get; init; }
    public required GameId? GameId { get; init; }

    public required GameBiz? GameBiz { get; init; }

    public GameEntry? Entry { get; init; }

    public ShadeHost? Host { get; init; }

    /// <summary>当前游戏的插件服务（插件开关 / 预设应用都走它）；没有 ini 时可为 null</summary>
    public GamePluginService? Plugins { get; init; }

    /// <summary>启动器页（UseSmoothMotion 这类页面属性要用）；手动从插件页跑时可为 null</summary>
    public GameLauncherPage? LauncherPage { get; init; }

    /// <summary>覆盖包根目录（auto.json / presets\ / *_files\ 所在）；不在包里时 null</summary>
    public string? PackRoot { get; init; }

    public XamlRoot? XamlRoot { get; init; }

    /// <summary>true = 用户点了按钮（可以弹窗）；false = 启动前自动跑（UI 弹窗类动作跳过）</summary>
    public bool Interactive { get; init; }

    /// <summary>Only Program.RunStepsJson sets this after validating a one-step click CLI batch.</summary>
    public bool IsValidatedClickCli { get; init; }

    /// <summary>Only Program.RunStepsJson sets this after validating a one-step capture CLI batch.</summary>
    public bool IsValidatedCaptureCli { get; init; }

    public bool IsValidatedActivationCli { get; init; }

    /// <summary>进度汇报（写状态栏 / 日志）</summary>
    public Action<string>? Report { get; init; }

    /// <summary>捕获的页面/包同意上下文仍有效；切页后禁止后续步骤。</summary>
    public Func<bool>? IsContextCurrent { get; init; }
}

/// <summary>
/// auto.json 自定义动作的执行器：把每个步骤翻译成**现有的启动器接口**调用。
/// pending、未知身份、失败/partial 或上下文失效立即返回结构化 blocked，停止动作与外层批次。
/// 所有接口名大小写不敏感；手动内置开关仍是独立可重复操作。
/// </summary>
public static partial class LauncherActionRunner
{
    private static readonly ILogger _logger = AppConfig.GetLogger<GamePluginPage>();

    // 保留 CLI 的字符串 API；生产批次调用结构化 API，不从摘要文字猜 blocked。
    public static async Task<string> RunAsync(PackAutoAction action, LauncherActionContext context, bool? isPackAction = null)
        => (await RunResultAsync(action, context, isPackAction)).Summary;

    public static async Task<PackActionOncePolicy.ExecutionResult> RunResultAsync(
        PackAutoAction action, LauncherActionContext context, bool? isPackAction = null)
    {
        if (!PackActionOncePolicy.TryBindSnapshot(action, isPackAction, context.PackRoot,
            context.PackSnapshot, context.ExpectedPackHash, out bool fromPack, out var snapshot, out var boundAction))
            return PackActionOncePolicy.Block("✗ 覆盖包动作内容已变化，请显式重新确认；动作批次已阻断。", PackActionOncePolicy.BlockReason.ContextChanged);
        action = boundAction;
        string hash = fromPack ? snapshot!.Hash : string.Empty;
        PackStepSelection? selection = fromPack && context.GameBiz is { } selectionGame
            ? PackActionConsent.TrySelection(selectionGame.Value, hash) : null;
        bool StepEnabled(PackAutoAction candidate, int index) => selection?.IsEnabled(candidate, index) ?? !fromPack;
        bool Current() => (context.IsContextCurrent?.Invoke() ?? true)
            && (!fromPack || (context.GameBiz is { } biz
                && selection is not null && selection.HasEnabledSteps(action)
                && PackActionConsent.TrySelection(biz.Value, hash) is { } currentSelection
                && currentSelection.DisabledActions.SetEquals(selection.DisabledActions)
                && currentSelection.DisabledSteps.SetEquals(selection.DisabledSteps)));
        if (!Current()) return PackActionOncePolicy.Block("✗ 未获同意、已禁用或上下文已变化；动作批次已阻断。", PackActionOncePolicy.BlockReason.ContextChanged);
        IEnumerable<PackAutoAction> requirementActions = fromPack
            ? snapshot!.LoadActions().Where(candidate => selection!.HasEnabledSteps(candidate))
            : [action];
        if (await CheckLauncherRequirementsAsync(requirementActions, context, StepEnabled) is { } unmet) return unmet;
        if (!Current()) return PackActionOncePolicy.Block("✗ 版本检查期间上下文已变化；动作批次已阻断。", PackActionOncePolicy.BlockReason.ContextChanged);
        if (fromPack && !snapshot!.IsCurrent(context.PackRoot!))
            return PackActionOncePolicy.Block("✗ 覆盖包内容已变化，未初始化 INI；请重新确认。", PackActionOncePolicy.BlockReason.ContextChanged);
        try { GameLaunchIniPreparation.EnsurePackActionTarget(context.Entry, context.Host, [action], StepEnabled); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cannot prepare package ReShade.ini target");
            return PackActionOncePolicy.Block("✗ 覆盖包 INI 初始化失败：" + ex.Message, PackActionOncePolicy.BlockReason.Failed);
        }
        if (fromPack)
            return await PackActionOncePolicy.RunSnapshotAsync(action, snapshot!, context.PackRoot!, Current,
                step => DispatchStepAsync(step, context), context.Report,
                confirmPendingIniRetry: step => ConfirmPendingIniRetryAsync(step, context), isStepEnabled: StepEnabled);
        bool needsLedger = action.Steps.Any(step => PackActionOncePolicy.RequiresOnce(fromPack, step));
        PackOnceLedger.Session? ledger = null;
        try
        {
            if (needsLedger)
            {
                if (string.IsNullOrWhiteSpace(context.PackRoot))
                    return PackActionOncePolicy.Block("✗ once 动作缺少包根账本；动作批次已阻断。", PackActionOncePolicy.BlockReason.LedgerUnavailable);
                ledger = await PackOnceLedger.OpenAsync(context.PackRoot);
                if (!Current()) return PackActionOncePolicy.Block("✗ 锁等待中上下文已变化；动作批次已阻断。", PackActionOncePolicy.BlockReason.ContextChanged);
                var plan = ledger.RegisterPlan(PackActionOncePolicy.PlanKeys(new[] { action }));
                // 有历史但无 plan 的旧账仍允许 exact raw / exact stable success 迁移；未知步骤由 Reserve 阻断。
                if (plan == PackOnceLedger.PlanRegistration.NeedsMigration && ledger.HasPlan)
                    return PackActionOncePolicy.Block("✗ 包出现未获权逻辑身份（换序/新 onceId/别名/新步骤）；普通 hash 同意不扩 plan，需显式迁移，批次已阻断。", PackActionOncePolicy.BlockReason.NeedsMigration);
            }
            return await PackActionOncePolicy.RunStepsAsync(action, fromPack, ledger,
                step => DispatchStepAsync(step, context), Current, context.Report);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Pack action blocked");
            return PackActionOncePolicy.Block($"✗ once 账本或上下文不可用；动作批次已阻断：{ex.Message}", PackActionOncePolicy.BlockReason.LedgerUnavailable);
        }
        finally { ledger?.Dispose(); }
    }

    private static async Task<bool> ConfirmPendingIniRetryAsync(PackActionStep step, LauncherActionContext context)
    {
        if (!context.Interactive || context.XamlRoot is null || !PackIniAction.IsIniAction(step)) return false;
        string target = PackIniAction.ResolveTarget(step, context.Entry);
        var dialog = new ContentDialog
        {
            XamlRoot = context.XamlRoot,
            Title = "重试未完成的 INI 配置？",
            Content = $"上次这个配置步骤未完成：\n{target}\n\n"
                + "重试会按覆盖包写入此步骤指定的键，保留其他设置和已完成动作。缺少 ReShade.ini 时将自动生成。",
            PrimaryButtonText = "重试此 INI 步骤",
            CloseButtonText = "暂不重试",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private static async Task<string> DispatchStepAsync(PackActionStep step, LauncherActionContext context)
        => step.Action.Trim().ToLowerInvariant() switch
        {
            "require_launcher_version" or "request_launcher_version" => CheckLauncherVersion(step),
            // ===== 插件 =====
            "set_addon" or "set_addons" => SetAddons(step, context),

            // ===== 预设 =====
            "import_preset" => ImportPreset(step, context),
            "apply_preset" => ApplyPreset(step, context),

            // ===== ini =====
            "clear_game_ini" => ClearGameIni(context),
            "set_ini_keys" or "set_ini" or "write_ini" => SetIniKeys(step, context),

            // ===== 启动选项 =====
            "set_dx12" => SetDx12(step, context),
            "set_smooth_motion" or "set_ai_frame" or "set_ai_interpolation" => await SetSmoothMotionAsync(step, context),
            "set_inject_mode" => SetInjectMode(step, context),
            "set_cmd_launch" => SetCmdLaunch(step, context),
            "set_cmd_args" => SetCmdArgs(step, context),
            "set_launch_option" => SetLaunchOption(step, context),
            "reset_launch_options" => ResetLaunchOptions(context),

            // ===== OptiScaler / 模块 / XXMI =====
            "set_opt" or "set_optiscaler" => SetOptiScaler(step, context),
            "set_opt_build" or "set_optiscaler_build" or "select_opt_build" => SetOptiScalerBuild(step, context),
            "set_opt_nr" or "set_optiscaler_nr" => await SetOptNrAsync(step, context),
            "set_module" => SetModule(step, context),
            "import_opt_config" => ImportOptConfig(step, context),
            "import_opt_config_with_asi" => ImportOptConfigWithAsi(step, context),
            "install_opt_filters" => await InstallOptFiltersAsync(step, context),
            "update_opt_config" => UpdateOptConfig(step, context),
            "set_opt_config" or "apply_opt_config" or "select_opt_config" => SetOptConfig(step, context),
            "set_opt_dll" => SetOptDll(step, context),
            "import_xxmi" => ImportXxmi(step, context),

            // ===== 其余 =====
            "switch_dll" => await SwitchDllAsync(step, context),
            "set_inject_delay" => SetInjectDelay(step, context),
            "set_game_setting" => SetGameSetting(step, context),
            "set_window_mode" or "force_window_mode" => SetWindowMode(step, context),
            "override_files" => await Task.Run(() => OverrideFiles(step, context)),
            "copy_file" or "place_file" => await PlaceFileAsync(step, context),
            "import_shader" => await Task.Run(() => ImportShader(step, context)),
            "set_shader" => SetShader(step, context),
            "delete_shader" => DeleteShader(step, context),
            "run_compat_check" => await RunCompatCheckAsync(step, context),
            "add_game_from_registry" => AddGameFromRegistry(step, context),

            // ===== 启动 / 结束游戏（CLI / auto.json 都能用）=====
            "launch_game" or "launch" or "start_game" => await LaunchGameAsync(context),
            "stop_game" or "close_game" or "kill_game" or "stopgame" => await StopGameAsync(context),
            "wait" or "sleep" or "delay" => await WaitAsync(step),
            "click_game" or "click_window" => await ClickGameAsync(step, context),
            "capture_game" => await CaptureGameAsync(step, context),
            "activate_game" => await ActivateGameAsync(step, context),
            "press_key" or "send_key" => await PressGameKeyAsync(step, context),
            "test_game" or "launch_wait_stop" or "self_test" => await TestGameAsync(step, context),
            "test_map" or "map_test" => await TestMapAsync(step, context),

            _ => $"✗ 不支持的接口：{step.Action}",
        };

    /// <summary>launch_game / stop_game 共用的游戏解析</summary>
    private static GameId? ResolveGameId(LauncherActionContext context)
        => context.GameId
           ?? (context.GameBiz is { } biz ? GameId.FromGameBiz(biz) : null);

    // ==================== 启动游戏 ====================

    /// <summary>
    /// launch_game：按启动选项完整启动上下文指定的游戏（GameLaunchPipeline：shade 注入器 /
    /// 模块 / OptiScaler / 帧率解锁一个不少，和启动页「启动游戏」同行为）。
    /// 纯 CLI（无 UI 上下文）会等到注入完成才返回；启动器里触发则后台注入。
    /// </summary>
    private static async Task<string> LaunchGameAsync(LauncherActionContext context)
    {
        GameId? gameId = ResolveGameId(context);
        if (gameId is null)
        {
            return "✗ launch_game 需要先指定游戏（--biz xxx）";
        }

        GameEntry? entry = context.Entry;
        if (entry is null)
        {
            try
            {
                entry = GameCatalog.GetOrCreate(GameCatalog.CreateService(), gameId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "launch_game: resolve game entry");
            }
        }

        bool blockForInjection = context.LauncherPage is null && context.XamlRoot is null;
        System.Diagnostics.Process? process = await GameLaunchPipeline.LaunchAsync(
            gameId, entry, blockForInjection, context.Report);
        return process is null ? "✗ 启动游戏失败（看日志）" : $"已启动游戏（PID {process.Id}）";
    }


    // ==================== 游戏窗口输入 ====================

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out NativeRect rect);
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hWnd, ref NativePoint point);
    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint hWnd, int command);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(nint hWnd, bool altTab);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint hWnd);
    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint hWnd);
    [DllImport("user32.dll")]
    private static extern nint SetActiveWindow(nint hWnd);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, nint processId);
    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachState);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nint extraInfo);
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, nint extraInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput { public uint Type; public NativeInputUnion Data; }
    [StructLayout(LayoutKind.Explicit)]
    private struct NativeInputUnion
    {
        [FieldOffset(0)] public NativeMouseInput Mouse;
        [FieldOffset(0)] public NativeKeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMouseInput
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public nint ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeKeyboardInput
    {
        public ushort VirtualKey, ScanCode;
        public uint Flags, Time;
        public nint ExtraInfo;
    }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, NativeInput[] inputs, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpShowWindow = 0x0040;
    private static readonly nint HwndTop = new(-1);
    private static readonly nint HwndNoTopMost = new(-2);


    private static bool SendMouseButton(uint flags)
    {
        var input = new NativeInput {
            Type = 0,
            Data = new NativeInputUnion { Mouse = new NativeMouseInput { Flags = flags } }
        };
        return SendInput(1, new[] { input }, Marshal.SizeOf<NativeInput>()) == 1;
    }

    private static bool SendKey(byte virtualKey, bool keyUp)
    {
        var input = new NativeInput {
            Type = 1,
            Data = new NativeInputUnion { Keyboard = new NativeKeyboardInput {
                VirtualKey = virtualKey, Flags = keyUp ? 0x0002u : 0u
            } }
        };
        return SendInput(1, new[] { input }, Marshal.SizeOf<NativeInput>()) == 1;
    }

    private static async Task<(bool Ok, string Error)> ActivateGameWindowAsync(nint hwnd)
    {
        ShowWindowAsync(hwnd, 9);
        uint currentThread = GetCurrentThreadId();
        uint targetThread = GetWindowThreadProcessId(hwnd, nint.Zero);
        bool attached = targetThread != 0 && currentThread != targetThread &&
            AttachThreadInput(currentThread, targetThread, true);
        SetForegroundWindow(hwnd);
        SwitchToThisWindow(hwnd, true);
        SetWindowPos(hwnd, HwndTop, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
        SetWindowPos(hwnd, HwndNoTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
        BringWindowToTop(hwnd);
        SetActiveWindow(hwnd);
        SetFocus(hwnd);
        await Task.Delay(200);
        nint foreground = GetForegroundWindow();
        if (attached)
            AttachThreadInput(currentThread, targetThread, false);
        if (foreground != hwnd)
            return (false, $"前台激活失败 hwnd=0x{hwnd.ToInt64():X} foreground=0x{foreground.ToInt64():X}");
        return (true, string.Empty);
    }

    /// <summary>
    /// activate_game：仅显式精确身份 CLI，请求 Windows 前台激活；不发送输入。
    /// </summary>
    private static async Task<string> ActivateGameAsync(PackActionStep step, LauncherActionContext context)
    {
        if (!context.IsValidatedActivationCli || !AppConfig.IsAdmin || context.PackRoot is not null
            || context.GameBiz is not { } biz || biz.Value != GameBiz.hk4e_cn
            || !string.Equals(step.Action, "activate_game", StringComparison.OrdinalIgnoreCase))
            return "✗ activate_game 只允许已提权的 hk4e_cn 单步 CLI 调用";
        try
        {
            var request = ExactGameActivationRequest.Parse(step.Raw);
            GameEntry? entry = GameCatalog.GetOrCreate(GameCatalog.CreateService(), context.GameId);
            string result = await ExactGameActivation.ExecuteAsync(request, entry?.ExePath ?? string.Empty);
            _logger.LogInformation("{Result}", result);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "activate_game rejected or denied by Windows");
            return "✗ activate_game 被拒绝：" + ex.Message;
        }
    }

    private static async Task<string> CaptureGameAsync(PackActionStep step, LauncherActionContext context)
    {
        if (!context.IsValidatedCaptureCli || context.PackRoot is not null
            || context.GameBiz is not { } biz || biz.Value != GameBiz.hk4e_cn
            || !string.Equals(step.Action, "capture_game", StringComparison.OrdinalIgnoreCase))
            return "✗ capture_game 只允许 hk4e_cn 单步 CLI 调用";
        try
        {
            ExactGameCaptureRequest request = ExactGameCaptureRequest.Parse(step.Raw);
            GameEntry? entry = GameCatalog.GetOrCreate(GameCatalog.CreateService(), context.GameId);
            var result = await ExactGameCapture.ExecuteAsync(request, entry?.ExePath ?? string.Empty,
                GameSessionLogCollector.CliCaptureDirectory(request.Pid, request.CreationFileTime), ExactGameFrameCapture.CapturePngAsync);
            _logger.LogInformation("capture_game pid={Pid} filetime={FileTime} path={Path} size={Width}x{Height} sha256={Sha256}",
                request.Pid, request.CreationFileTime, result.Path, result.Width, result.Height, result.Sha256);
            return $"capture_game: pid={request.Pid} filetime={request.CreationFileTime} png={result.Path} size={result.Width}x{result.Height} sha256={result.Sha256}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "capture_game rejected or failed");
            return "✗ capture_game 被拒绝：" + ex.Message;
        }
    }

    private static async Task<string> ClickGameAsync(PackActionStep step, LauncherActionContext context)
    {
        if (!context.IsValidatedClickCli || !AppConfig.IsAdmin || context.PackRoot is not null
            || context.GameBiz is not { } biz || biz.Value != GameBiz.hk4e_cn
            || !string.Equals(step.Action, "click_game", StringComparison.OrdinalIgnoreCase))
            return "✗ click_game 只允许已提权的 hk4e_cn 单步 CLI 调用";
        try
        {
            ExactGameClickRequest request = ExactGameClickRequest.Parse(step.Raw);
            GameEntry? entry = GameCatalog.GetOrCreate(GameCatalog.CreateService(), context.GameId);
            string result = ExactGameClick.Execute(request, entry?.ExePath ?? string.Empty);
            _logger.LogInformation("{Result}", result);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "click_game rejected: pid/creation/window/coordinate validation failed");
            return "✗ click_game 被拒绝：" + ex.Message;
        }
    }


    private static async Task<string> PressGameKeyAsync(PackActionStep step, LauncherActionContext context)
    {
        GameId? gameId = ResolveGameId(context);
        if (gameId is null)
            return "✗ press_key 需要先指定游戏（--biz xxx）";
        Process? process = await AppConfig.GetService<GameLauncherService>().GetGameProcessAsync(gameId);
        if (process is null || process.HasExited || process.MainWindowHandle == nint.Zero)
            return "✗ 游戏窗口不存在";
        string key = (step.GetString("key") ?? "enter").Trim().ToLowerInvariant();
        byte vk = key switch
        {
            "enter" or "return" => 0x0D,
            "space" => 0x20,
            "escape" or "esc" => 0x1B,
            "f5" => 0x74,
            "f6" => 0x75,
            "f10" => 0x79,
            "home" => 0x24,
            _ => 0
        };
        if (vk == 0) return $"✗ 不支持按键：{key}";
        var activation = await ActivateGameWindowAsync(process.MainWindowHandle);
        if (!activation.Ok)
            return "✗ " + activation.Error;
        bool down = SendKey(vk, false);
        await Task.Delay(60);
        bool up = SendKey(vk, true);
        await Task.Delay(250);
        if (!down || !up)
            return $"✗ 键盘注入失败 win32={Marshal.GetLastWin32Error()}";
        return $"已发送按键：{key}";
    }


    // ==================== 结束游戏 ====================

    /// <summary>stop_game：结束上下文指定的游戏。先给主窗口发关闭消息（游戏有机会存档收尾），5 秒不退再强杀。</summary>
    private static async Task<string> StopGameAsync(LauncherActionContext context)
    {
        GameId? gameId = ResolveGameId(context);
        if (gameId is null)
        {
            return "✗ stop_game 需要先指定游戏（--biz xxx）";
        }

        System.Diagnostics.Process? process = await AppConfig.GetService<GameLauncherService>()
            .GetGameProcessAsync(gameId);
        if (process is null)
        {
            return "游戏没在运行";
        }

        try
        {
            process.CloseMainWindow();
            for (int i = 0; i < 20 && !process.HasExited; i++)
            {
                await Task.Delay(250);
            }

            if (!process.HasExited)
            {
                process.Kill();
                return $"已强杀游戏（PID {process.Id}）";
            }

            return $"游戏已退出（PID {process.Id}）";
        }
        catch (Exception ex)
        {
            return "✗ 结束游戏失败：" + ex.Message;
        }
    }

    /// <summary>
    /// test_game：启动 → 等待 → 关闭，压缩成一个 CLI 步骤，适合自动采集日志。
    /// 参数同 wait：seconds / milliseconds / ms / duration_ms；默认 60 秒。
    /// </summary>
    private static async Task<string> TestGameAsync(PackActionStep step, LauncherActionContext context)
    {
        string launched = await LaunchGameAsync(context);
        if (launched.StartsWith("✗", StringComparison.Ordinal))
        {
            return launched;
        }

        string waited = await WaitAsync(step, 60_000);
        if (waited.StartsWith("✗", StringComparison.Ordinal))
        {
            await StopGameAsync(context);
            return waited;
        }

        string stopped = await StopGameAsync(context);
        return $"{launched}；{waited}；{stopped}";
    }


    /// <summary>test_map：启动 → 等待 → 点击登录/进入 → 发送按键 → 等待 → 关闭。</summary>
    private static async Task<string> TestMapAsync(PackActionStep step, LauncherActionContext context)
    {
        string launched = await LaunchGameAsync(context);
        if (launched.StartsWith("✗", StringComparison.Ordinal))
            return launched;

        double preSeconds = step.GetNumber("pre_seconds") ?? 50.0;
        double postSeconds = step.GetNumber("post_seconds") ?? 30.0;
        if (!double.IsFinite(preSeconds) || !double.IsFinite(postSeconds) ||
            preSeconds < 0 || postSeconds < 0 || preSeconds > 600 || postSeconds > 600)
            return "✗ test_map 的 pre_seconds/post_seconds 必须在 0 到 600 之间";

        await Task.Delay((int)Math.Round(preSeconds * 1000.0, MidpointRounding.AwayFromZero));
        string clicked = await ClickGameAsync(step, context);
        string pressed = await PressGameKeyAsync(step, context);
        await Task.Delay((int)Math.Round(postSeconds * 1000.0, MidpointRounding.AwayFromZero));
        string stopped = await StopGameAsync(context);
        return $"{launched}；{clicked}；{pressed}；已等待 {postSeconds:0.###} s；{stopped}";
    }

    private static PackLocalActionExecutor.Context LocalContext(LauncherActionContext context, bool preparePlugins = false) => new()
    {
        Entry = context.Entry, Host = context.Host, Plugins = context.Plugins
            ?? (preparePlugins && context.Entry is not null ? GamePluginServiceFactory.Create(context.Entry, context.Host) : null),
        PackRoot = context.PackRoot, LauncherDirectory = AppContext.BaseDirectory,
        LauncherVersion = AppConfig.AppVersion,
    };

    private static Task<string> WaitAsync(PackActionStep step, double? defaultMilliseconds = null)
        => PackLocalActionExecutor.WaitAsync(step, defaultMilliseconds);

    private static string SetAddons(PackActionStep step, LauncherActionContext context)
        => PackLocalActionExecutor.SetAddons(step, LocalContext(context, preparePlugins: true));

    private static string ImportPreset(PackActionStep step, LauncherActionContext context)
        => PackLocalActionExecutor.ImportPreset(step, LocalContext(context));

    private static string ApplyPreset(PackActionStep step, LauncherActionContext context)
        => PackLocalActionExecutor.ApplyPreset(step, LocalContext(context));

    private static string ClearGameIni(LauncherActionContext context)
        => PackLocalActionExecutor.ClearGameIni(LocalContext(context));

    private static string SetIniKeys(PackActionStep step, LauncherActionContext context)
        => PackLocalActionExecutor.SetIniKeys(step, LocalContext(context));

    private static string OverrideFiles(PackActionStep step, LauncherActionContext context)
        => PackLocalActionExecutor.OverrideFiles(step, LocalContext(context));

    private static string ImportShader(PackActionStep step, LauncherActionContext context)
        => PackLocalActionExecutor.ImportShader(step, LocalContext(context));

    private static string SetShader(PackActionStep step, LauncherActionContext context)
        => PackLocalActionExecutor.SetShader(step, LocalContext(context));

    private static string DeleteShader(PackActionStep step, LauncherActionContext context)
        => PackLocalActionExecutor.DeleteShader(step, LocalContext(context));

    // ==================== 启动选项 ====================

    private static string SetDx12(PackActionStep step, LauncherActionContext context)
    {
        if (context.GameBiz is not { } biz || step.GetBool("enabled") is not { } enabled)
        {
            return "✗ set_dx12 需要 enabled 参数和当前游戏";
        }

        AppConfig.SetEnableDX12(biz, enabled);
        return enabled ? "已开启 DX12 启动" : "已关闭 DX12 启动";
    }

    private static async Task<string> SetSmoothMotionAsync(PackActionStep step, LauncherActionContext context)
    {
        if (step.GetBool("enabled") is not { } enabled)
        {
            return "✗ set_smooth_motion 需要 enabled 参数";
        }

        if (enabled && OptiSmoothMotionInterlock.IsBlocked(context.GameId,
                context.GameId is { } selected && AppConfig.GetUseOptiScalerLaunchOption(selected)))
        {
            await OptiSmoothMotionInterlock.EnsureAsync(context.GameId, context.Entry?.ExePath, true);
            return "此游戏已启用 OptiScaler，禁止同时开启 AI 插帧。";
        }

        // 启动器页在上下文里：走页面属性（连带低延迟 Ultra / 还原那一套）
        if (context.LauncherPage is not null)
        {
            context.LauncherPage.UseSmoothMotion = enabled;
            return enabled ? "已开启 AI 插帧（重启游戏生效）" : "已关闭 AI 插帧";
        }

        // 没有页面（插件页上下文）：直接写驱动配置（不动低延迟，那套还原逻辑是页面私有的）
        string? exeName = context.Entry?.ExePath is { } exe && exe.Length > 0
            ? Path.GetFileName(exe)
            : null;
        if (exeName is null)
        {
            return "✗ 不知道这个游戏的主程序名";
        }

        NvDrsInterop.State state = await OptiSmoothMotionInterlock.RunSerializedAsync(() =>
        {
            if (enabled && OptiSmoothMotionInterlock.IsBlocked(context.GameId,
                    context.GameId is { } game && AppConfig.GetUseOptiScalerLaunchOption(game)))
                return new NvDrsInterop.State(false, false, 0, "", "OptiScaler 与 AI 插帧不可同时启用。");
            return NvDrsInterop.WriteSmoothMotionEnable(exeName, enabled);
        });
        return state.Ok
            ? (enabled ? "已开启 AI 插帧（重启游戏生效）" : "已关闭 AI 插帧")
            : "✗ 写驱动配置失败：" + (state.Error ?? "未知原因");
    }

    private static string SetInjectMode(PackActionStep step, LauncherActionContext context)
    {
        if (step.GetBool("enabled") is not { } enabled)
        {
            return "✗ set_inject_mode 需要 enabled 参数";
        }

        if (context.Entry is null)
        {
            return "✗ 没有当前游戏";
        }

        GameCatalog.SetInjectMode(GameCatalog.CreateService(), context.Entry, enabled);
        return enabled ? "已开启注入模式" : "已关闭注入模式";
    }

    /// <summary>set_cmd_launch：切换是否用 CMD 启动游戏（启动器全局开关，没有按游戏的）</summary>
    private static string SetCmdLaunch(PackActionStep step, LauncherActionContext context)
    {
        if (step.GetBool("enabled") is not { } enabled)
        {
            return "✗ set_cmd_launch 需要 enabled 参数";
        }

        AppConfig.StartGameWithCMD = enabled;
        return (enabled ? "已开启" : "已关闭") + " CMD 启动游戏（全局）";
    }

    /// <summary>set_cmd_args：增减 / 完全替换游戏命令行（按空格切词）。mode=add|remove|replace，缺省 replace。</summary>
    private static string SetCmdArgs(PackActionStep step, LauncherActionContext context)
    {
        if (context.GameBiz is not { } biz)
        {
            return "✗ 没有当前游戏";
        }

        string mode = (step.GetString("mode") ?? "replace").Trim().ToLowerInvariant();
        List<string> args = step.GetStringList("args");
        if (args.Count == 0 && mode != "replace")
        {
            return "✗ set_cmd_args 需要 args 参数";
        }

        List<string> current = SplitArgs(AppConfig.GetStartArgument(biz));
        switch (mode)
        {
            case "replace":
                AppConfig.SetStartArgument(biz, string.Join(' ', args));
                return $"命令行已替换为：{(args.Count > 0 ? string.Join(' ', args) : "（空）")}";
            case "add":
            {
                int added = 0;
                foreach (string arg in args)
                {
                    if (!current.Contains(arg, StringComparer.OrdinalIgnoreCase))
                    {
                        current.Add(arg);
                        added++;
                    }
                }

                AppConfig.SetStartArgument(biz, string.Join(' ', current));
                return $"命令行新增 {added} 个参数（现有 {current.Count} 个）";
            }
            case "remove":
            {
                int removed = current.RemoveAll(c => args.Contains(c, StringComparer.OrdinalIgnoreCase));
                AppConfig.SetStartArgument(biz, string.Join(' ', current));
                return $"命令行移除 {removed} 个参数（剩 {current.Count} 个）";
            }
            default:
                return $"✗ 未知 mode：{mode}（用 add / remove / replace）";
        }
    }

    private static List<string> SplitArgs(string? raw) => string.IsNullOrWhiteSpace(raw)
        ? []
        : [.. raw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <summary>
    /// set_launch_option：启动页左下那一组开关。key = useXxmiInject / useHoYoShade / useOpenHoYoShade /
    /// useFpsUnlock / useModules / useOptiScaler / useStarward / genshinBlender / zzzBlender。
    /// </summary>
    private static string SetLaunchOption(PackActionStep step, LauncherActionContext context)
    {
        if (context.GameId is not { } gameId || step.GetBool("enabled") is not { } enabled)
        {
            return "✗ set_launch_option 需要 enabled 参数和当前游戏";
        }

        string key = (step.GetString("key") ?? string.Empty).Trim().ToLowerInvariant();
        switch (key)
        {
            case "usexxmiinject": AppConfig.SetUseXxmiInjectLaunchOption(gameId, enabled); break;
            case "usehoyoshade": AppConfig.SetUseHoYoShadeLaunchOption(gameId, enabled); break;
            case "useopenhoyoshade": AppConfig.SetUseOpenHoYoShadeLaunchOption(gameId, enabled); break;
            case "usefpsunlock": AppConfig.SetUseFpsUnlockLaunchOption(gameId, enabled); break;
            case "usemodules": AppConfig.SetUseModulesLaunchOption(gameId, enabled); break;
            case "useoptiscaler": AppConfig.SetUseOptiScalerLaunchOption(gameId, enabled); break;
            default:
                return $"✗ 未知启动选项：{key}";
        }

        return $"启动选项 {key} = {(enabled ? "开" : "关")}";
    }

    // ==================== OptiScaler / 模块 / XXMI ====================

    private static string SetOptiScaler(PackActionStep step, LauncherActionContext context)
    {
        if (context.GameId is not { } gameId || step.GetBool("enabled") is not { } enabled)
        {
            return "✗ set_opt 需要 enabled 参数和当前游戏";
        }

        AppConfig.SetUseOptiScalerLaunchOption(gameId, enabled);
        return enabled ? "已启用 OptiScaler" : "已关闭 OptiScaler";
    }

    /// <summary>
    /// set_opt_build：给当前游戏选择 OptiScaler 构建（build="source/版本"，或 source+version 分开给），
    /// 顺便启用这个游戏的 OptiScaler 启动项。配合 once=true = 导入时选一次，之后用户在 OptiScaler 页可改。
    /// </summary>
    private static string SetOptiScalerBuild(PackActionStep step, LauncherActionContext context)
    {
        if (context.GameId is not { } gameId)
        {
            return "✗ set_opt_build：没有当前游戏";
        }

        string? id = step.GetString("build") ?? step.GetString("id");
        if (string.IsNullOrWhiteSpace(id))
        {
            string? source = step.GetString("source") ?? step.GetString("sourceId");
            string? version = step.GetString("version");
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(version))
            {
                return "✗ set_opt_build：需要 build=\"source/版本\" 或 source+version";
            }

            id = source.Trim().TrimEnd('/') + "/" + version.Trim();
        }

        AppConfig.SetSelectedOptiScalerId(gameId, id);
        AppConfig.SetUseOptiScalerLaunchOption(gameId, true);
        return $"已为当前游戏选择 OptiScaler 构建 {id}";
    }

    /// <summary>
    /// set_module：带 id = 开关那个模块（全局 + 挂到 / 摘出这个游戏的模块列表）；
    /// 不带 id = 开关这个游戏的「启用模块」总选项。
    /// </summary>
    private static string SetModule(PackActionStep step, LauncherActionContext context)
    {
        if (step.GetBool("enabled") is not { } enabled)
        {
            return "✗ set_module 需要 enabled 参数";
        }

        string? moduleId = step.GetString("id") ?? step.GetString("module");
        if (string.IsNullOrWhiteSpace(moduleId))
        {
            if (context.GameId is null)
            {
                return "✗ 没有当前游戏";
            }

            AppConfig.SetUseModulesLaunchOption(context.GameId, enabled);
            return enabled ? "已启用模块注入" : "已关闭模块注入";
        }

        AppConfig.SetModuleEnabled(moduleId!, enabled);

        if (context.GameId is { } gameId)
        {
            List<string> keys = [.. (AppConfig.GetUsedModuleKeysOrNull(gameId) ?? [])];
            if (enabled && !keys.Contains(moduleId!, StringComparer.OrdinalIgnoreCase))
            {
                keys.Add(moduleId!);
                AppConfig.SetUsedModuleKeys(gameId, keys);
            }
            else if (!enabled)
            {
                keys.RemoveAll(k => string.Equals(k, moduleId, StringComparison.OrdinalIgnoreCase));
                AppConfig.SetUsedModuleKeys(gameId, keys);
            }
        }

        return $"模块 {moduleId} = {(enabled ? "开" : "关")}";
    }

    /// <summary>set_opt_dll：改 OptiScaler 注入 dll 的名字（默认 OptiScaler.dll → 复制成 &lt;名字&gt;.dll 再注）</summary>
    private static string SetOptDll(PackActionStep step, LauncherActionContext context)
    {
        if (context.GameId is null)
        {
            return "✗ 没有当前游戏";
        }

        string? name = step.GetString("name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return "✗ set_opt_dll 需要 name 参数";
        }

        AppConfig.SetOptiScalerDllName(context.GameId, name!);
        return "OptiScaler 注入 dll 名 → " + name;
    }

    /// <summary>import_xxmi：把包里的 zip / 文件夹导成这个游戏的 XXMI 模型</summary>
    private static string ImportXxmi(PackActionStep step, LauncherActionContext context)
    {
        string? file = step.GetString("file");
        if (string.IsNullOrWhiteSpace(file))
        {
            return "✗ import_xxmi 需要 file 参数（zip 或文件夹）";
        }

        string? source = ResolvePackFile(context, file!);
        if (source is null && Directory.Exists(Path.Combine(context.PackRoot ?? string.Empty, file!)))
        {
            source = Path.Combine(context.PackRoot!, file!);
        }

        if (source is null)
        {
            return $"✗ 包里找不到 {file}";
        }

        string? instance = XxmiLocator.FindInstance(
            context.GameBiz?.Value,
            context.Entry?.DisplayName,
            out string? _);
        if (instance is null)
        {
            return "✗ 找不到这个游戏的 XXMI 实例（先装好 / 定位 XXMI）";
        }

        string modsDirectory = XxmiLocator.ModsDirectory(instance);
        try
        {
            string name = source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? XxmiModManager.ImportZip(modsDirectory, source)
                : XxmiModManager.ImportFolder(modsDirectory, source);
            return "已导入 XXMI 模型：" + name;
        }
        catch (Exception ex)
        {
            return "✗ XXMI 导入失败：" + ex.Message;
        }
    }

    // ==================== 其余 ====================

    /// <summary>switch_dll：换插件运行时 dll 家族版本（streamline / dlssnr），下载装进当前插件目录</summary>
    private static async Task<string> SwitchDllAsync(PackActionStep step, LauncherActionContext context)
    {
        string? familyId = step.GetString("family");
        if (string.IsNullOrWhiteSpace(familyId))
        {
            return "✗ switch_dll 需要 family 参数（streamline / dlssnr）";
        }

        DllFamily? family = DllComponentCatalog.FamilyOf(familyId!);
        if (family is null)
        {
            return $"✗ 不认识 dll 家族：{familyId}";
        }

        string? addonDir = context.Plugins?.AddonDirectory ?? context.Host?.AddonsPath;
        if (string.IsNullOrWhiteSpace(addonDir))
        {
            return "✗ 没有插件目录";
        }

        var catalog = await DllComponentCatalog.LoadAsync();
        IReadOnlyList<DllComponent> versions = catalog.Of(family.Id);
        if (versions.Count == 0)
        {
            return "✗ 拉不到组件清单（网络不通？）";
        }

        DllComponent? chosen;
        string? wanted = step.GetString("version");
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            chosen = versions.FirstOrDefault(v =>
                string.Equals(v.Version, wanted, StringComparison.OrdinalIgnoreCase));
            if (chosen is null) return $"✗ 清单中没有 {family.Id} {wanted}，请明确选择可用版本";
        }
        else
        {
            chosen = DllSelectionPolicy.SelectDefault(family, versions, OptiScalerPresetCatalog.GpuClass);
            if (chosen is null) return $"✗ 没有适合当前显卡的 {family.Id} 默认版本，请手动选择";
        }

        var progress = new Progress<DownloadProgress>(p =>
            context.Report?.Invoke($"下载 {family.DisplayName} {chosen.Version}… "
                + (p.Percent is { } percent ? $"{percent:F0}%" : string.Empty)));

        DllInstallResult install = await DllInstaller.InstallAsync(addonDir, chosen, progress);
        if (!install.Ok)
        {
            return "✗ 安装失败：" + install.Error;
        }

        AppConfig.SetInstalledDllVariant(family.Id, chosen.Version);
        AppConfig.SetInstalledDllVariantSize(
            family.Id,
            DllInstaller.GetInstalledSize(DllInstaller.Scan(addonDir), family));
        try
        {
            new DllVersionStore(AppConfig.CacheRoot).Archive(
                family.Id,
                chosen.Version,
                install.Installed.Select(name => Path.Combine(addonDir, name)));
        }
        catch
        {
            // 归档失败不影响已完成的安装；下次仍可依靠记账和 PE 版本识别。
        }
        return $"已切换 {family.DisplayName} → {chosen.Version}（重启游戏生效）";
    }

    /// <summary>set_inject_delay：target = plugin|module|opt；秒数留空 = 清除（跟随全局）</summary>
    private static string SetInjectDelay(PackActionStep step, LauncherActionContext context)
    {
        string target = (step.GetString("target") ?? string.Empty).Trim().ToLowerInvariant();
        int? seconds = step.GetNumber("seconds") is { } value ? (int)Math.Clamp(value, 0, 60) : null;
        string text = seconds is { } s ? $"{s} 秒" : "跟随全局";

        switch (target)
        {
            case "plugin" or "shade" or "reshade":
                if (context.GameBiz is not { } biz)
                {
                    return "✗ 没有当前游戏";
                }

                AppConfig.SetShadeInjectDelaySeconds(biz, seconds);
                return $"插件注入时机 → {text}";
            case "module":
                string? moduleId = step.GetString("id") ?? step.GetString("module");
                if (string.IsNullOrWhiteSpace(moduleId))
                {
                    return "✗ module 目标需要 id 参数";
                }

                AppConfig.SetModuleInjectDelaySeconds(moduleId!, seconds);
                return $"模块 {moduleId} 注入时机 → {text}";
            case "opt" or "optiscaler":
                if (context.GameBiz is not { } biz2)
                {
                    return "✗ 没有当前游戏";
                }

                AppConfig.SetOptiScalerInjectDelaySeconds(biz2, seconds);
                return $"OptiScaler 注入时机 → {text}";
            default:
                return "✗ target 需要 plugin / module / opt";
        }
    }

    /// <summary>set_game_setting：key = fps_target(int) / start_argument(串) / use_popup_window(布尔)</summary>
    private static string SetGameSetting(PackActionStep step, LauncherActionContext context)
    {
        string key = (step.GetString("key") ?? string.Empty).Trim().ToLowerInvariant();
        switch (key)
        {
            case "fps_target":
            {
                if (context.GameId is not { } gameId)
                {
                    return "✗ 没有当前游戏";
                }

                int? value = step.GetNumber("value") is { } v ? (int)v : null;
                if (value is null)
                {
                    return "✗ fps_target 需要数字 value";
                }

                AppConfig.SetFpsUnlockTarget(gameId, Math.Clamp(value.Value, 60, 1000));
                return $"帧率解锁目标 → {Math.Clamp(value.Value, 60, 1000)} fps";
            }
            case "start_argument":
                if (context.GameBiz is not { } biz)
                {
                    return "✗ 没有当前游戏";
                }

                AppConfig.SetStartArgument(biz, step.GetString("value"));
                return "启动参数已写入";
            case "use_popup_window":
                if (context.GameBiz is not { } biz2 || step.GetBool("value") is not { } popup)
                {
                    return "✗ use_popup_window 需要布尔 value 和当前游戏";
                }

                AppConfig.SetUsePopupWindow(biz2, popup);
                return $"弹窗模式 = {(popup ? "开" : "关")}";
            default:
                return $"✗ 未知设置项：{key}（支持 fps_target / start_argument / use_popup_window）";
        }
    }

    /// <summary>
    /// set_window_mode：设置游戏栏窗口模式。value = fullscreen / borderless / windowed；
    /// borderless = 关全屏（Unity registry）+ 无边框启动参数，fullscreen / windowed 同理。
    /// only_if = fullscreen|windowed|borderless 时仅当当前模式匹配才改 —— 配合**不带 once**
    /// 每次启动执行，即为"禁止全屏：全屏才改无边框，其余不动"。
    /// </summary>
    private static string SetWindowMode(PackActionStep step, LauncherActionContext context)
    {
        if (context.GameBiz is not { } biz)
        {
            return "✗ set_window_mode：没有当前游戏";
        }

        string? value = step.GetString("value");
        if (string.IsNullOrWhiteSpace(value))
        {
            return "✗ set_window_mode：需要 value=fullscreen|borderless|windowed";
        }

        var current = GameSettingService.GetGameResolutionSetting(biz);
        bool curFull = current?.IsFullScreen == true;
        bool curPopup = AppConfig.GetUsePopupWindow(biz);

        string? onlyIf = step.GetString("only_if");
        if (!string.IsNullOrWhiteSpace(onlyIf))
        {
            bool matches = onlyIf.Trim().ToLowerInvariant() switch
            {
                "fullscreen" or "full" => curFull,
                "windowed" or "window" => !curFull && !curPopup,
                "borderless" => !curFull && curPopup,
                _ => false,
            };
            if (!matches)
            {
                return $"set_window_mode：当前模式不满足 only_if={onlyIf}，跳过";
            }
        }

        bool full; bool popup;
        switch (value.Trim().ToLowerInvariant())
        {
            case "fullscreen": full = true; popup = false; break;
            case "borderless": full = false; popup = true; break;
            case "windowed": full = false; popup = false; break;
            default: return $"✗ set_window_mode：不认识 value={value}";
        }

        if (full == curFull && popup == curPopup)
        {
            return "set_window_mode：已是目标模式，无改动";
        }

        if (current is not null)
        {
            current.IsFullScreen = full;
            GameSettingService.SetGameResolutionSetting(biz, current);
        }

        AppConfig.SetUsePopupWindow(biz, popup);
        return $"窗口模式 → {value.Trim().ToLowerInvariant()}（registry 全屏标志 + 无边框启动参数已更新）";
    }

    // ==================== 兼容性检测 / 注册表加游戏 ====================

    /// <summary>run_compat_check：跑 DLSS5 兼容性检测。交互模式弹结果摘要；启动前自动跑只汇总到日志。</summary>
    private static async Task<string> RunCompatCheckAsync(PackActionStep step, LauncherActionContext context)
    {
        ShadeHost? host = context.Host ?? PluginHostLocator.Resolve(out _);

        GamePluginService? plugins = context.Plugins;
        if (context.Entry is not null)
        {
            try
            {
                plugins = GamePluginServiceFactory.Create(context.Entry, host);
            }
            catch
            {
                // 用上下文里那份
            }
        }

        var compatContext = new Dlss5CompatContext
        {
            ShadeHost = host,
            Game = context.Entry,
            GameId = context.GameId,
            Profile = plugins?.Profile,
            ProfileError = plugins?.ProfileError,
            AddonStates = plugins?.GetAddons(),
            HookPoint = plugins?.GetHookPoint() ?? 0,
            PluginService = plugins,
            Delivery = Dlss5CompatContext.ResolveDelivery(context.GameId, host),
            OptiScalerDllPath = AppConfig.GetSelectedOptiScalerDll(context.GameId),
        };

        // RunAsync 内部是同步读盘（没有真正的 await）：挪到线程池，别冻结调用它的 UI 线程
        List<Dlss5CompatItem> items = await Task.Run(() => Dlss5CompatibilityCheck.RunAsync(compatContext));
        List<Dlss5CompatItem> problems = [.. items.Where(i => i.Level is Dlss5CheckLevel.Warning or Dlss5CheckLevel.Error)];
        string summary = problems.Count == 0
            ? $"兼容性检测通过（{items.Count} 项全绿）"
            : $"兼容性检测：{problems.Count} 项要注意（共 {items.Count} 项）";

        if (context.Interactive && context.XamlRoot is not null)
        {
            var lines = new StringBuilder();
            foreach (Dlss5CompatItem item in items)
            {
                string mark = item.Level switch
                {
                    Dlss5CheckLevel.Ok => "✓",
                    Dlss5CheckLevel.Warning => "⚠",
                    Dlss5CheckLevel.Error => "✗",
                    _ => "·",
                };
                lines.AppendLine($"{mark} {item.HeaderText}  {item.Message}");
            }

            var scroll = new ScrollViewer
            {
                Content = new TextBlock
                {
                    Text = lines.ToString(),
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                    FontSize = 12,
                },
            };
            var dialog = new ContentDialog
            {
                XamlRoot = context.XamlRoot,
                Title = "DLSS5 兼容性检测结果",
                Content = scroll,
                CloseButtonText = "关闭",
                MaxWidth = 560,
            };
            await dialog.ShowAsync();
        }

        return summary;
    }

    /// <summary>
    /// add_game_from_registry：从注册表读游戏目录，找到主程序 exe 并加进游戏列表。
    /// 参数：key（注册表完整路径，如 HKEY_LOCAL_MACHINE\SOFTWARE\...）、valueName（默认 GameInstallPath）、
    /// exe（可选，目录下主程序名；不给就挑目录下第一个 exe）。
    /// </summary>
    private static string AddGameFromRegistry(PackActionStep step, LauncherActionContext context)
    {
        string? key = step.GetString("key");
        if (string.IsNullOrWhiteSpace(key))
        {
            return "✗ add_game_from_registry 需要 key 参数（注册表完整路径）";
        }

        string? valueName = step.GetString("valueName") ?? "GameInstallPath";
        string? directory;
        try
        {
            directory = Registry.GetValue(key!, valueName, null) as string;
        }
        catch (Exception ex)
        {
            return "✗ 读注册表失败：" + ex.Message;
        }

        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return $"✗ 注册表 {key} 的 {valueName} 不是有效目录";
        }

        string? exe = null;
        string? exeHint = step.GetString("exe");
        if (!string.IsNullOrWhiteSpace(exeHint))
        {
            string candidate = Path.Combine(directory, exeHint!);
            if (File.Exists(candidate))
            {
                exe = candidate;
            }
        }

        exe ??= Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (exe is null)
        {
            return $"✗ {directory} 下找不到 exe";
        }

        try
        {
            GameDiscoveryService service = GameCatalog.CreateService();
            AddCustomResult result = service.AddCustom(exe);
            if (result.Entry is not { } added)
            {
                return result.Added ? "✗ 添加失败" : ("✗ " + (result.Error ?? "这个游戏已经在列表里了"));
            }

            GameCatalog.RegisterCustomGame(added);
            WeakReferenceMessenger.Default.Send(new CustomGameAddedMessage());
            return "已添加游戏：" + added.DisplayName + "（" + exe + "）";
        }
        catch (Exception ex)
        {
            return "✗ 添加游戏失败：" + ex.Message;
        }
    }

    // ==================== 公共工具 ====================

    private static string? ResolvePackFile(LauncherActionContext context, string file)
        => PackLocalActionExecutor.ResolvePackFile(LocalContext(context), file);

}

