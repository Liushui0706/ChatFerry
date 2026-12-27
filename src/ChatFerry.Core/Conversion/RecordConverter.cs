using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using ChatFerry.Core.Models;
using ChatFerry.Core.Packing;
using ChatFerry.Core.QQ;
using ChatFerry.Core.WeChat;

namespace ChatFerry.Core.Conversion;

/// <summary>
/// The cross-app bridge: converts a <see cref="PackedRecord"/> into whichever wire format the
/// target app wants, and applies the identity-inheritance rule.
/// </summary>
public static class RecordConverter
{
    /// <summary>
    /// Rewrites every item to be attributed to <paramref name="identity"/>. This is what
    /// "继承当前软件的用户名和头像" means in practice — the converted card carries the *target*
    /// account's nickname and avatar instead of the source senders'.
    /// </summary>
    public static PackedRecord ApplyIdentity(PackedRecord record, SelfProfile identity)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(identity);

        var copy = record.Clone();
        copy.SourceSelf = identity.Clone();

        foreach (var item in copy.Items)
        {
            item.SenderId = identity.UserId;
            item.SenderName = identity.EffectiveName();
            item.AvatarUrl = identity.AvatarUrl;
        }

        copy.Summary = RecordSummary.Build(copy.Items);
        return copy;
    }

    /// <summary>
    /// Prepares <paramref name="record"/> for <paramref name="target"/>: applies the identity mode
    /// and the optional heading override.
    /// </summary>
    public static PackedRecord Prepare(
        PackedRecord record,
        SelfProfile targetSelf,
        ForwardOptions options)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(targetSelf);
        ArgumentNullException.ThrowIfNull(options);

        var prepared = options.InheritSelfIdentity
            ? ApplyIdentity(record, targetSelf)
            : record.Clone();

        if (!string.IsNullOrWhiteSpace(options.TitleOverride))
        {
            prepared.Title = options.TitleOverride!.Trim();
            prepared.Summary = RecordSummary.Build(prepared.Items);
        }

        return prepared;
    }

    /// <summary>Renders the record as a WeChat <c>&lt;msg&gt;</c> merged-forward payload.</summary>
    public static string ToWeChatXml(PackedRecord record, SelfProfile targetSelf, ForwardOptions options)
    {
        var prepared = Prepare(record, targetSelf, options);
        var fromUser = options.InheritSelfIdentity ? targetSelf.UserId : record.SourceSelf.UserId;
        return WeChatMergeForwardXml.Build(prepared, fromUser);
    }

    /// <summary>Renders the record as OneBot 11 forward-message nodes.</summary>
    public static List<JsonObject> ToQQNodes(PackedRecord record, SelfProfile targetSelf, ForwardOptions options)
    {
        var prepared = Prepare(record, targetSelf, options);
        return QQForwardNodes.Build(prepared, targetSelf, options.InheritSelfIdentity);
    }

    /// <summary>Serialises built OneBot nodes into the JSON array string the action expects.</summary>
    public static string SerializeNodes(IReadOnlyList<JsonObject> nodes) => QQForwardNodes.Serialize(nodes);

    /// <summary>
    /// Renders the record as readable plain text. Used whenever a bridge cannot emit a real
    /// merged-forward card, so the user still gets the content across.
    /// </summary>
    public static string ToPlainText(PackedRecord record, int maxLength = 4000)
    {
        ArgumentNullException.ThrowIfNull(record);

        var sb = new StringBuilder();
        sb.Append("[合并转发] ").AppendLine(string.IsNullOrWhiteSpace(record.Title) ? "聊天记录" : record.Title);

        foreach (var item in record.Items)
        {
            sb.Append(item.DisplayName());

            if (item.Time != default)
            {
                var local = item.Time.ToLocalTime();
                sb.Append(" (")
                  .Append(local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                  .Append(')');
            }

            sb.Append(": ").AppendLine(item.DisplayText());
        }

        sb.Append("—— 共 ").Append(record.Count).Append(" 条");

        var text = sb.ToString();
        if (text.Length <= maxLength)
        {
            return text;
        }

        return text[..maxLength] + "\n… (内容过长已截断)";
    }

    /// <summary>Format-agnostic parse: tries WeChat XML then QQ node JSON.</summary>
    public static bool TryParseAny(string? payload, out PackedRecord record, out string error)
    {
        if (!string.IsNullOrWhiteSpace(payload))
        {
            var trimmed = payload.TrimStart();
            if (trimmed.StartsWith('<') && WeChatMergeForwardXml.TryParse(payload, out record, out error))
            {
                return true;
            }

            if ((trimmed.StartsWith('[') || trimmed.StartsWith('{')) &&
                QQForwardNodes.TryParse(payload, out record, out error))
            {
                return true;
            }
        }

        record = new PackedRecord();
        error = "payload is neither a WeChat merge-forward XML nor a QQ node array";
        return false;
    }
}
