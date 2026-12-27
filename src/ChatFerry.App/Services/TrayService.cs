using System;
using System.Drawing;
using System.Windows.Forms;

namespace ChatFerry.App.Services;

/// <summary>
/// The notification-area icon. WPF has no tray icon of its own, so this wraps WinForms'
/// <see cref="NotifyIcon"/>, which is why the project enables <c>UseWindowsForms</c>.
/// </summary>
public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private bool _disposed;

    public TrayService()
    {
        _menu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("打开 ChatFerry");
        openItem.Click += (_, _) => OpenRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _menu.Items.Add(openItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _icon = new NotifyIcon
        {
            // The stock application icon keeps the build asset-free.
            Icon = SystemIcons.Application,
            Text = "ChatFerry",
            Visible = false,
            ContextMenuStrip = _menu,
        };

        // Double-clicking the tray icon is the expected way back into the window.
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    /// <summary>Raised when the user asks to see the window.</summary>
    public event Action? OpenRequested;

    /// <summary>Raised when the user asks to quit the application.</summary>
    public event Action? ExitRequested;

    /// <summary>Shows the icon and, optionally, a balloon hint.</summary>
    public void Show(string? balloonTitle = null, string? balloonText = null)
    {
        if (_disposed)
        {
            return;
        }

        _icon.Visible = true;

        if (!string.IsNullOrWhiteSpace(balloonText))
        {
            _icon.ShowBalloonTip(4000, balloonTitle ?? "ChatFerry", balloonText!, ToolTipIcon.Info);
        }
    }

    public void Hide()
    {
        if (!_disposed)
        {
            _icon.Visible = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
    }
}
