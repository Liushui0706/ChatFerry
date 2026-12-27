using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using ChatFerry.App.Services;
using ChatFerry.Core.Autostart;
using ChatFerry.Core.Settings;

namespace ChatFerry.App;

/// <summary>
/// Application entry point. Owns the single-instance guard, the settings store and the tray icon,
/// and decides whether the window opens or the app boots straight into the notification area.
/// </summary>
public partial class App : Application
{
    /// <summary>Passed by the registry <c>Run</c> value so autostart lands in the tray.</summary>
    public const string MinimizedSwitch = "--minimized";

    private Mutex? _instanceMutex;
    private TrayService? _tray;
    private MainWindow? _window;
    private SettingsStore? _store;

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

        _tray = new TrayService();
        _window = new MainWindow(_store, settings, _tray);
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
