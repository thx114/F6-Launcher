using Microsoft.UI.Dispatching;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;
using HoYoShadeHub.Features.UrlProtocol;
using HoYoShadeHub.Features.ViewHost;
using System;
using System.Collections;
using System.IO;
using System.Text;
using System.Threading.Tasks;


namespace HoYoShadeHub;

public partial class App : Application
{
    private static readonly Microsoft.Extensions.Logging.ILogger _log =
        AppConfig.GetLogger<AppLogToken>();
    private sealed class AppLogToken { }
    private bool _legacyCleanupChecked;


    private readonly DispatcherQueue _uiDispatcherQueue;

    // 跨版本单实例：第二个实例通过这个命名事件把已有窗口叫到前台
    public const string ActivateEventName = "Local\\HoYoShadeHub.Activate.v1";

    private System.Threading.EventWaitHandle? _activateEvent;

    public static new App Current => (App)Application.Current;


    public App()
    {
        Features.GameLauncher.BackgroundModeCoordinator.IsGuiProcess = true;
        this.InitializeComponent();
        RequestedTheme = ApplicationTheme.Dark;
        _uiDispatcherQueue = DispatcherQueue.GetForCurrentThread();
        UnhandledException += App_UnhandledException;
        _ = AppConfig.Language;
    }


    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        string logFile = AppConfig.LogFile;
        if (string.IsNullOrWhiteSpace(logFile))
        {
            Directory.CreateDirectory(AppConfig.LogFolder);
            logFile = Path.Combine(AppConfig.LogFolder, $"HoYoShadeHub_{DateTime.Now:yyMMdd}.log");
        }
        var sb = new StringBuilder();
        sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] App Crash:");
        sb.AppendLine(e.Exception.ToString());
        if (e.Exception.Data.Count > 0)
        {
            foreach (DictionaryEntry item in e.Exception.Data)
            {
                sb.AppendLine($"{item.Key}: {item.Value}");
            }
        }
        using var fs = File.Open(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using var sw = new StreamWriter(fs);
        sw.Write(sb);
    }


    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs launchArgs)
    {
        instance = AppInstance.GetCurrent();
        instance.Activated += AppInstance_Activated;
        var args = Environment.GetCommandLineArgs();
        if (args.Length > 1)
        {
            if (Uri.TryCreate(args[1], UriKind.Absolute, out Uri? uri))
            {
                if (uri.Host is "test")
                {
                    new TestUrlProtocolWindow().Activate();
                    return;
                }
            }
        }
        var main = AppInstance.FindOrRegisterForKey("main");
        if (!main.IsCurrent)
        {
            // 重定向到已运行实例；对方以更高权限运行时 Redirect 会挂起/拒绝 ——
            // 加 3s 超时并吞异常直接退出，避免每次重开都留下一个吃内存的后台进程
            try
            {
                Task redirect = main.RedirectActivationToAsync(instance.GetActivatedEventArgs()).AsTask();
                if (await Task.WhenAny(redirect, Task.Delay(3000)) != redirect)
                {
                    _log.LogWarning("单实例重定向超时（已运行实例可能为管理员权限），本实例直接退出");
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "单实例重定向失败，本实例直接退出");
            }

            this.Exit();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--hide"))
        {
            m_SystemTrayWindow = new SystemTrayWindow();
        }
        else
        {
            m_MainWindow = new MainWindow();
            m_MainWindow.Activate();
        }

        StartActivateWatcher();
        _ = Features.GameLauncher.BackgroundModeCoordinator.InitializeAsync();
        _ = Task.Run(Features.GameLauncher.GameSessionLogCollector.PruneAtLauncherStartup);
        if (m_MainWindow is not null) QueueLegacyCleanup(m_MainWindow);
    }

    private void StartActivateWatcher()
    {
        _activateEvent = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, ActivateEventName);
        System.Threading.ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) => _uiDispatcherQueue.TryEnqueue(() =>
            {
                EnsureMainWindow();
            }),
            null,
            System.Threading.Timeout.Infinite,
            false);
    }



    private AppInstance instance;

    private MainWindow m_MainWindow;

    private SystemTrayWindow m_SystemTrayWindow;



    public void EnsureMainWindow()
    {
        Features.GameLauncher.BackgroundModeCoordinator.ShowRequested();
        m_MainWindow ??= new MainWindow();
        m_MainWindow.Activate();
        m_MainWindow.Show();
        QueueLegacyCleanup(m_MainWindow);
    }

    private void QueueLegacyCleanup(MainWindow window)
    {
        if (_legacyCleanupChecked || window.Content is not FrameworkElement content) return;
        _legacyCleanupChecked = true;
        if (content.IsLoaded) _ = ShowLegacyCleanupAsync(content);
        else content.Loaded += OnLoaded;

        void OnLoaded(object sender, RoutedEventArgs args)
        {
            content.Loaded -= OnLoaded;
            _ = ShowLegacyCleanupAsync(content);
        }
    }

    private static async Task ShowLegacyCleanupAsync(FrameworkElement content)
    {
        try
        {
            string marker = Path.Combine(AppConfig.LogFolder, ".legacy-artifacts-cleanup-v1");
            if (File.Exists(marker)) return;
            DateTime cutoffUtc = DateTime.UtcNow.AddMinutes(-10);
            var preview = await Task.Run(() => Features.GameLauncher.GameSessionLogCollector.PreviewLegacyArtifacts(cutoffUtc));
            if (preview.Count == 0 || content.XamlRoot is not { } root) return;
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = "发现旧日志和诊断文件",
                Content = $"会话目录外有 {preview.Count:N0} 个旧文件，共 {preview.Bytes / 1048576d:N1} MiB。清理会删除这些日志、转储和诊断；已归档的游戏会话会继续按保留规则管理。",
                PrimaryButtonText = "清理旧文件",
                SecondaryButtonText = "保留，不再提示",
                CloseButtonText = "稍后",
                DefaultButton = ContentDialogButton.Close,
            };
            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.None) return;
            if (choice == ContentDialogResult.Primary)
            {
                var result = await Task.Run(() => Features.GameLauncher.GameSessionLogCollector.CleanLegacyArtifacts(cutoffUtc));
                _log.LogInformation("历史诊断清理：删除 {Count} 个文件（{Bytes} 字节）", result.Count, result.Bytes);
                if (result.Errors.Count != 0)
                {
                    foreach (string error in result.Errors) _log.LogDebug("历史诊断清理：{Error}", error);
                    if (content.XamlRoot is { } resultRoot)
                    {
                        await new ContentDialog
                        {
                            XamlRoot = resultRoot,
                            Title = "部分旧文件未清理",
                            Content = $"已删除 {result.Count:N0} 个文件。未清理的文件会在下次启动时重新检查。",
                            CloseButtonText = "知道了",
                        }.ShowAsync();
                    }
                    return;
                }
            }
            await File.WriteAllTextAsync(marker, choice.ToString());
        }
        catch (Exception ex) { _log.LogWarning(ex, "检查启动器的旧日志和诊断文件失败"); }
    }


    public void EnsureSystemTray()
    {
        m_SystemTrayWindow ??= new SystemTrayWindow();
    }



    private void AppInstance_Activated(object? sender, AppActivationArguments e)
    {
        _uiDispatcherQueue.TryEnqueue(EnsureMainWindow);
    }



    public static AppInstance? FindInstanceForKey(string key)
    {
        foreach (var item in AppInstance.GetInstances())
        {
            if (item.Key == key)
            {
                return item;
            }
        }
        return null;
    }



    public new void Exit()
    {
        m_MainWindow?.Close();
        m_SystemTrayWindow?.Close();
        Application.Current.Exit();
    }



}
