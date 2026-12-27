using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using ChatFerry.App.Services;
using ChatFerry.App.ViewModels;
using ChatFerry.Core.Autostart;
using ChatFerry.Core.Runtime;
using ChatFerry.Core.Settings;

namespace ChatFerry.App;

/// <summary>
/// The main window. It is a thin shell: all behaviour lives in <see cref="MainViewModel"/>, and this
/// class only handles the things a view model cannot — dialogs, the tray, and window lifetime.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly SettingsStore _store;
    private readonly TrayService _tray;
    private readonly RuntimeSupervisor _runtime;
    private readonly AppSettings _initialSettings;

    private bool _forceClose;
    private SettingsWindow? _settingsWindow;

    public MainWindow(SettingsStore store, AppSettings settings, TrayService tray, RuntimeSupervisor runtime)
    {
        InitializeComponent();

        _store = store;
        _initialSettings = settings;
        _tray = tray;
        _runtime = runtime;

        _viewModel = new MainViewModel(store, settings)
        {
            ConfirmHandler = Confirm,
        };

        DataContext = _viewModel;

        _tray.OpenRequested += ShowFromTray;
        _tray.ExitRequested += ExitApplication;
        Closing += OnWindowClosing;
    }

    /// <summary>Kicks off the first data load without blocking the window from painting.</summary>
    public Task InitializeAsync() => _viewModel.InitializeAsync();

    private bool Confirm(string message)
    {
        return MessageBox.Show(
            this,
            message,
            "确认转发",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question) == MessageBoxResult.Yes;
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Activate();
            return;
        }

        // Re-read autostart from the registry rather than trusting the in-memory flag, so the
        // checkbox reflects reality even if the value was changed outside the app.
        var current = _viewModel.Settings.Clone();
        current.AutoStart = AutoStartManager.IsEnabled();

        _settingsWindow = new SettingsWindow(current, _runtime) { Owner = this };

        try
        {
            if (_settingsWindow.ShowDialog() == true && _settingsWindow.Result is { } updated)
            {
                if (!_store.Save(updated))
                {
                    MessageBox.Show(
                        this,
                        $"设置保存失败：{_store.LastError}",
                        "ChatFerry",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }

                _ = _viewModel.ApplySettingsAsync(updated);
            }
        }
        finally
        {
            _settingsWindow = null;
        }
    }

    private void ShowFromTray()
    {
        Show();

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();

        // Toggling Topmost is the reliable way to pull a window to the foreground on Windows,
        // which refuses a plain Activate() from a background tray click.
        Topmost = true;
        Topmost = false;

        _ = _initialSettings;
    }

    private void ExitApplication()
    {
        _forceClose = true;
        Application.Current.Shutdown();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_forceClose)
        {
            return;
        }

        // Read the live settings so a change made in this session takes effect immediately.
        if (_viewModel.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _tray.Show("ChatFerry 仍在后台运行", "双击通知区域的图标可以重新打开窗口。");
            return;
        }

        _forceClose = true;
        Application.Current.Shutdown();
    }
}
