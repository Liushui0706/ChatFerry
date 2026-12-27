using System.Windows;
using ChatFerry.App.ViewModels;
using ChatFerry.Core.Autostart;
using ChatFerry.Core.Runtime;
using ChatFerry.Core.Settings;

namespace ChatFerry.App;

/// <summary>
/// The settings dialog. It applies the autostart registry change itself, so a failure there can be
/// reported while the dialog is still open instead of being swallowed.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;

    public SettingsWindow(AppSettings current, RuntimeSupervisor runtime)
    {
        InitializeComponent();

        _viewModel = new SettingsViewModel(current, runtime);
        DataContext = _viewModel;
    }

    /// <summary>The settings to persist, set only when the user saved successfully.</summary>
    public AppSettings? Result { get; private set; }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var settings = _viewModel.BuildResult();

        // Apply the registry change first: if it fails, keep the dialog open and say so rather
        // than closing on a setting that silently did not take effect.
        var applied = AutoStartManager.Set(settings.AutoStart, settings.StartMinimized);

        if (!applied.Ok)
        {
            MessageBox.Show(
                this,
                $"无法设置开机自启：{applied.Error}",
                "ChatFerry",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        Result = settings;
        DialogResult = true;
    }
}
