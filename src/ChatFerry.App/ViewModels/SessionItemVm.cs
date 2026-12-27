using System;
using System.Collections.Generic;
using System.Windows.Media;
using ChatFerry.App.Infrastructure;
using ChatFerry.Core.Models;

namespace ChatFerry.App.ViewModels;

/// <summary>One conversation in the source or target session list.</summary>
public sealed class SessionItemVm : ObservableObject
{
    public SessionItemVm(ChatSession session)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
    }

    public ChatSession Session { get; }

    public string DisplayName => Session.DisplayName;

    public string KindLabel => Session.KindLabel;

    public string Initial => Avatar.Initial(DisplayName);

    public Brush AvatarBrush => Avatar.BrushFor(DisplayName);

    public string Id => Session.Id;

    public override string ToString() => $"{DisplayName} ({TypeBadge})";

    private string TypeBadge => Session.IsGroup ? "群聊" : "好友";
}

/// <summary>An entry in the "which messenger" drop-downs.</summary>
public sealed class AppOptionVm : ObservableObject
{
    public AppOptionVm(AppKind kind, string label)
    {
        Kind = kind;
        Label = label;
    }

    public AppKind Kind { get; }

    public string Label { get; }

    public override string ToString() => Label;
}

/// <summary>One read-only row in the packed-record preview.</summary>
public sealed class PackedPreviewItemVm
{
    public PackedPreviewItemVm(ChatMessage message)
    {
        SenderName = message.DisplayName();
        TimeText = message.Time == default
            ? ""
            : message.Time.ToLocalTime().ToString("HH:mm:ss");
        Text = message.DisplayText();
    }

    public string SenderName { get; }

    public string TimeText { get; }

    public string Text { get; }
}
