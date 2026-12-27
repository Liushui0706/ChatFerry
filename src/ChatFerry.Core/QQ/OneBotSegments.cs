using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using ChatFerry.Core.Models;

namespace ChatFerry.Core.QQ;

/// <summary>
/// Decoding helpers for OneBot 11 message payloads: segment arrays (<c>[{type, data}]</c>) and the
/// full message objects returned by <c>get_group_msg_history</c> / <c>get_friend_msg_history</c>.
/// </summary>
public static class OneBotSegments
{
    /// <summary>
    /// Reads a <c>content</c> value, which OneBot defines as either a plain string or an array of
    /// message segments. Non-text segments collapse to the placeholder text the clients print.
    /// </summary>
    public static (MessageKind Kind, string Text) ReadContent(JsonNode? contentNode)
    {
        switch (contentNode)
        {
            case null:
                return (MessageKind.Text, "");

            case JsonValue value when value.TryGetValue<string>(out var s):
                return (MessageKind.Text, s);

            case JsonArray array:
            {
                var sb = new StringBuilder();
                var kinds = new List<MessageKind>();

                foreach (var segment in array)
                {
                    if (segment is not JsonObject seg)
                    {
                        continue;
                    }

                    var segType = seg["type"]?.GetValue<string>() ?? "text";
                    var segData = seg["data"] as JsonObject;

                    switch (segType)
                    {
                        case "text":
                            sb.Append(segData?["text"]?.GetValue<string>() ?? "");
                            kinds.Add(MessageKind.Text);
                            break;

                        case "image":
                            sb.Append("[图片]");
                            kinds.Add(MessageKind.Image);
                            break;

                        case "record":
                            sb.Append("[语音]");
                            kinds.Add(MessageKind.Voice);
                            break;

                        case "video":
                            sb.Append("[视频]");
                            kinds.Add(MessageKind.Video);
                            break;

                        case "face":
                            sb.Append("[表情]");
                            kinds.Add(MessageKind.Emoji);
                            break;

                        case "file":
                        {
                            var fileName = ReadString(segData, "name")
                                           ?? ReadString(segData, "file")
                                           ?? "";
                            sb.Append(string.IsNullOrWhiteSpace(fileName) ? "[文件]" : $"[文件] {fileName}");
                            kinds.Add(MessageKind.File);
                            break;
                        }

                        case "forward":
                        case "node":
                            sb.Append("[聊天记录]");
                            kinds.Add(MessageKind.Forward);
                            break;

                        default:
                            kinds.Add(MessageKind.Text);
                            break;
                    }
                }

                // The item kind is the first non-text segment kind, so a picture-only node is
                // reported as an image while "看这张 [图片]" stays text.
                var kind = kinds.FirstOrDefault(k => k != MessageKind.Text, MessageKind.Text);
                return (kind, sb.ToString());
            }

            default:
                return (MessageKind.Text, contentNode.ToJsonString());
        }
    }

    /// <summary>
    /// Converts one OneBot message object from a history response into a <see cref="ChatMessage"/>.
    /// Returns <c>null</c> only for a payload that is not an object at all.
    /// </summary>
    public static ChatMessage? ReadMessage(JsonObject message)
    {
        if (message is null)
        {
            return null;
        }

        var sender = message["sender"] as JsonObject;

        var userId = ReadString(sender, "user_id")
                     ?? ReadString(message, "user_id")
                     ?? "";

        // Group messages carry a per-group display name in "card"; fall back to the nickname.
        var displayName = ReadString(sender, "card");

        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = ReadString(sender, "nickname");
        }

        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = ReadString(sender, "user_id") ?? userId;
        }

        // Prefer the structured segment array, then raw_message, then the flat "message" string.
        var contentNode = message["message"] ?? message["raw_message"];
        var (kind, text) = ReadContent(contentNode);

        if (string.IsNullOrEmpty(text))
        {
            var raw = ReadString(message, "raw_message");
            if (!string.IsNullOrWhiteSpace(raw))
            {
                text = raw!;
            }
        }

        return new ChatMessage
        {
            SenderId = userId,
            SenderName = displayName ?? "",
            AvatarUrl = ReadString(sender, "avatar") ?? "",
            Time = ReadUnixTime(ReadString(message, "time")),
            Kind = MapMessageType(kind, ReadString(message, "post_type"), ReadString(sender, "role")),
            Content = text,
            RawPayload = message.ToJsonString(),
        };
    }

    /// <summary>
    /// A system/notice line in QQ arrives with <c>post_type</c> = <c>notice</c>. Keep its text but
    /// flag the kind so the UI can style it as a notice.
    /// </summary>
    private static MessageKind MapMessageType(MessageKind parsed, string? postType, string? role)
    {
        if (string.Equals(postType, "notice", StringComparison.OrdinalIgnoreCase))
        {
            return MessageKind.System;
        }

        _ = role;
        return parsed;
    }

    /// <summary>Reads a property that may be encoded as a JSON string or a JSON number.</summary>
    public static string? ReadString(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var value) || value is null)
        {
            return null;
        }

        if (value is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue<string>(out var s))
            {
                return s;
            }

            if (jsonValue.TryGetValue<long>(out var l))
            {
                return l.ToString(CultureInfo.InvariantCulture);
            }

            if (jsonValue.TryGetValue<double>(out var d))
            {
                return ((long)d).ToString(CultureInfo.InvariantCulture);
            }

            if (jsonValue.TryGetValue<bool>(out var b))
            {
                return b ? "true" : "false";
            }
        }

        return null;
    }

    /// <summary>Reads a Unix timestamp given either in seconds or milliseconds.</summary>
    public static DateTimeOffset ReadUnixTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return default;
        }

        var t = text.Trim();

        if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix))
        {
            if (unix <= 0)
            {
                return default;
            }

            return unix > 100_000_000_000
                ? DateTimeOffset.FromUnixTimeMilliseconds(unix).ToLocalTime()
                : DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime();
        }

        if (DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
        {
            return parsed;
        }

        return default;
    }
}
