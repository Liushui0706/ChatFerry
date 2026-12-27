using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ChatFerry.App.Services;
using ChatFerry.Core.Autostart;
using ChatFerry.Core.Runtime;
using ChatFerry.Core.Settings;

namespace ChatFerry.App;

/// <summary>
/// Application entry point. Owns the single-instance guard, the settings store, the tray icon and
/// the bundled-framework supervisor, and decides whether the window opens or the app boots
/// straight into the notification area.
/// </summary>
public partial class App : Application
{
    /// <summary>Passed by the registry <c>Run</c> value so autostart lands in the tray.</summary>
    public const string MinimizedSwitch = "--minimized";

    private Mutex? _instanceMutex;
    private TrayService? _tray;
    private MainWindow? _window;
    private SettingsStore? _store;
    private RuntimeSupervisor? _runtime;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // --- single instance ------------------------------------------------
        // "Local\" keeps it per-session, so it never needs elevation.
        _instanceMutex = new Mutex(initiallyOwned: true, @"Local\ChatFerry.SingleInstance", out var isFirstInstance);

        if (!isFirstInstance)
        {
            MessageBox.Show(
                "ChatFerry 已经在运行中。请在任务栏通知区域查找它的图标。",
                "ChatFerry",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            Shutdown();
            return;
        }

        // A UI-thread exception should surface as a dialog, not a silent crash loop.
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        _store = new SettingsStore();
        var settings = _store.Load();

        // The bundled frameworks live in a "runtime" folder beside the executable.
        _runtime = new RuntimeSupervisor(RuntimePaths.Resolve());

        _tray = new TrayService();
        _window = new MainWindow(_store, settings, _tray, _runtime);
        MainWindow = _window;

        var wantsMinimized = e.Args.Any(a =>
            string.Equals(a, MinimizedSwitch, StringComparison.OrdinalIgnoreCase));

        if (wantsMinimized && settings.StartMinimized)
        {
            // Booted by Windows: stay in the tray, but say hello once so the user knows it is up.
            _tray.Show(
                "ChatFerry 已启动",
                $"已在后台运行，开机自启：{(AutoStartManager.IsEnabled() ? "已开启" : "未开启")}");
        }
        else
        {
            _window.Show();
            _tray.Show();
        }

        // Data loading is async and must not block the first paint.
        _ = _window.InitializeAsync();

        // Bringing up NapCat and wcferry takes seconds, so it never gates the first paint either.
        if (settings.AutoStartRuntimes && !settings.UseMockBridge)
        {
            _ = StartRuntimesAsync(settings);
        }
    }

    /// <summary>
    /// Brings up the bundled frameworks. Failures are reported through the tray balloon and the
    /// settings window — a missing QQNT or a logged-out WeChat must not stop the app from opening.
    /// </summary>
    private async Task StartRuntimesAsync(AppSettings settings)
    {
        var supervisor = _runtime;

        if (supervisor is null)
        {
            return;
        }

        try
        {
            var options = RuntimeStartOptions.FromSettings(settings);
            var results = await supervisor.StartAllAsync(options).ConfigureAwait(true);

            var running = results.Count(r => r.State == RuntimeState.Running);
            var failed = results.Where(r => r.State == RuntimeState.Failed).ToList();

            if (failed.Count == 0)
            {
                _tray?.Show(
                    "ChatFerry：框架已启动",
                    running > 0 ? $"{running} 个组件已就绪" : "未检测到随应用提供的框架");
            }
            else
            {
                var first = failed[0];
                _tray?.Show(
                    "ChatFerry：部分框架启动失败",
                    $"{first.DisplayName}：{Truncate(first.Detail, 120)}\n可在「设置 → 内置框架」查看并手动重试。");
            }
        }
        catch (Exception ex)
        {
            _tray?.Show("ChatFerry：框架启动异常", Truncate(ex.Message, 140));
        }
    }

    private static string Truncate(string value, int max)
    {
        var text = (value ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"发生未处理的错误：{e.Exception.Message}\n\n程序会继续运行，但建议重启。",
            "ChatFerry",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);

        // Keep the app alive: a failed bridge call should not take the tray icon down with it.
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;

        _tray?.Dispose();
        _tray = null;

        // Stops the bridge shim and the wcferry injector. QQNT is left alone on purpose.
        _runtime?.Dispose();
        _runtime = null;

        if (_instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Not the owner (a second instance that already shut down) — nothing to release.
            }

            _instanceMutex.Dispose();
            _instanceMutex = null;
        }

        _ = _store;

        base.OnExit(e);
    }
}
