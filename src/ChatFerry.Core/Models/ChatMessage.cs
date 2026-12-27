using System.Text.Json.Serialization;

namespace ChatFerry.Core.Models;

/// <summary>Which messenger a record came from (or is going to).</summary>
public enum AppKind
{
    WeChat,
    QQ,
}

/// <summary>The payload kind of a single chat message, normalised across WeChat and QQ.</summary>
public enum MessageKind
{
    Text,
    Image,
    Voice,
    Video,
    File,
    Emoji,
    /// <summary>A nested "merged forward" record.</summary>
    Forward,
    /// <summary>System / notice line (recall, group announcement, ...).</summary>
    System,
}

/// <summary>
/// One chat message in the app-agnostic intermediate form. Both the WeChat and the QQ
/// adapters translate into this shape, and both packed-record formats are rendered out of it.
/// </summary>
public sealed class ChatMessage
{
    /// <summary>Platform-stable sender id: a <c>wxid_*</c> for WeChat, a QQ number for QQ.</summary>
    public string SenderId { get; set; } = "";

    /// <summary>Display name shown on the record card.</summary>
    public string SenderName { get; set; } = "";

    /// <summary>Avatar URL. Empty when the platform gives us no reachable URL.</summary>
    public string AvatarUrl { get; set; } = "";

    public DateTimeOffset Time { get; set; }

    public MessageKind Kind { get; set; } = MessageKind.Text;

    /// <summary>
    /// Text body for <see cref="MessageKind.Text"/>, otherwise a short placeholder such as
    /// <c>[图片]</c>. This is always the string that ends up in the converted record.
    /// </summary>
    public string Content { get; set; } = "";

    public string FileName { get; set; } = "";

    public long FileSize { get; set; }

    public int DurationSec { get; set; }

    /// <summary>
    /// The original, un-converted payload (RawItem Xml/JSON) when the record was read back
    /// from a client. Kept so lossless re-forwarding stays possible.
    /// </summary>
    public string RawPayload { get; set; } = "";

    /// <summary>Wire token used by every bridge payload, e.g. <c>"text"</c>.</summary>
    [JsonIgnore]
    public string KindToken => ToToken(Kind);

    /// <summary>The text that a viewer actually sees on a merged-record card.</summary>
    public string DisplayText()
    {
        if (!string.IsNullOrWhiteSpace(Content))
        {
            return Content;
        }

        return Kind switch
        {
            MessageKind.Image => "[图片]",
            MessageKind.Voice => "[语音]",
            MessageKind.Video => "[视频]",
            MessageKind.Emoji => "[表情]",
            MessageKind.File => string.IsNullOrWhiteSpace(FileName) ? "[文件]" : $"[文件] {FileName}",
            MessageKind.Forward => "[聊天记录]",
            MessageKind.System => "[系统消息]",
            _ => "",
        };
    }

    /// <summary>Display name, falling back to the id when the platform gave us no name.</summary>
    public string DisplayName()
    {
        if (!string.IsNullOrWhiteSpace(SenderName))
        {
            return SenderName;
        }

        return string.IsNullOrWhiteSpace(SenderId) ? "未知" : SenderId;
    }

    public ChatMessage Clone() => new()
    {
        SenderId = SenderId,
        SenderName = SenderName,
        AvatarUrl = AvatarUrl,
        Time = Time,
        Kind = Kind,
        Content = Content,
        FileName = FileName,
        FileSize = FileSize,
        DurationSec = DurationSec,
        RawPayload = RawPayload,
    };

    public static string ToToken(MessageKind kind) => kind switch
    {
        MessageKind.Text => "text",
        MessageKind.Image => "image",
        MessageKind.Voice => "voice",
        MessageKind.Video => "video",
        MessageKind.File => "file",
        MessageKind.Emoji => "emoji",
        MessageKind.Forward => "forward",
        MessageKind.System => "system",
        _ => "text",
    };

    /// <summary>Tolerant token parser: unknown values degrade to <see cref="MessageKind.Text"/>.</summary>
    public static MessageKind ParseToken(string? token)
    {
        return (token ?? "").Trim().ToLowerInvariant() switch
        {
            "text" => MessageKind.Text,
            "image" or "img" or "pic" => MessageKind.Image,
            "voice" or "audio" or "ptt" => MessageKind.Voice,
            "video" => MessageKind.Video,
            "file" => MessageKind.File,
            "emoji" or "face" => MessageKind.Emoji,
            "forward" or "merge" or "record" => MessageKind.Forward,
            "system" or "notice" => MessageKind.System,
            _ => MessageKind.Text,
        };
    }
}
