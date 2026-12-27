using System.Windows.Media;
using ChatFerry.Core.Runtime;

namespace ChatFerry.App.ViewModels;

/// <summary>One row of the "bundled frameworks" panel in the settings window.</summary>
public sealed class RuntimeRowVm
{
    private static readonly Brush RunningBrush = Freeze(Color.FromRgb(0x1E, 0x9E, 0x5A));
    private static readonly Brush StoppedBrush = Freeze(Color.FromRgb(0x8A, 0x90, 0x99));
    private static readonly Brush FailedBrush = Freeze(Color.FromRgb(0xD9, 0x3B, 0x3B));

    public RuntimeRowVm(RuntimeStatus status)
    {
        DisplayName = status.DisplayName;
        Detail = status.Detail;
        Location = status.Location;

        StateText = status.State switch
        {
            RuntimeState.Running => "运行中",
            RuntimeState.Stopped => "未启动",
            RuntimeState.Failed => "启动失败",
            _ => "未随应用提供",
        };

        StateBrush = status.State switch
        {
            RuntimeState.Running => RunningBrush,
            RuntimeState.Failed => FailedBrush,
            _ => StoppedBrush,
        };
    }

    public string DisplayName { get; }

    public string StateText { get; }

    public string Detail { get; }

    public string Location { get; }

    public Brush StateBrush { get; }

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
