using System;
using System.Globalization;
using System.Windows.Media;
using ChatFerry.App.Infrastructure;
using ChatFerry.Core.Models;

namespace ChatFerry.App.ViewModels;

/// <summary>One row in the multi-select message list.</summary>
public sealed class MessageItemVm : ObservableObject
{
    private bool _isSelected;

    public MessageItemVm(ChatMessage message)
    {
        Message = message ?? throw new ArgumentNullException(nameof(message));
    }

    public ChatMessage Message { get; }

    /// <summary>Bound two-way to the row's checkbox.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    public string SenderName => Message.DisplayName();

    public string Initial => Avatar.Initial(SenderName);

    public Brush AvatarBrush => Avatar.BrushFor(SenderName);

    public string TimeText => Message.Time == default
        ? ""
        : Message.Time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public string ContentText => Message.DisplayText();

    /// <summary>A short badge for non-text items, empty for plain text.</summary>
    public string KindBadge => Message.Kind switch
    {
        MessageKind.Image => "图片",
        MessageKind.Voice => "语音",
        MessageKind.Video => "视频",
        MessageKind.File => "文件",
        MessageKind.Emoji => "表情",
        MessageKind.Forward => "聊天记录",
        MessageKind.System => "系统",
        _ => "",
    };

    public bool HasKindBadge => KindBadge.Length > 0;
}
