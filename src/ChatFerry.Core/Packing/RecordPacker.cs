using ChatFerry.Core.Models;

namespace ChatFerry.Core.Packing;

/// <summary>
/// Turns a multi-selection of chat messages into one <see cref="PackedRecord"/> — the step the
/// user triggers with "打包转发" before choosing a target app.
/// </summary>
public static class RecordPacker
{
    /// <summary>Default heading used for a private chat.</summary>
    public const string DefaultPrivateTitle = "聊天记录";

    /// <summary>Default heading used for a group chat.</summary>
    public const string DefaultGroupTitle = "群聊的聊天记录";

    /// <summary>
    /// Packs <paramref name="selected"/> into a record, ordering items chronologically so the
    /// converted card reads the same way in both apps.
    /// </summary>
    /// <param name="selected">The checked messages.</param>
    /// <param name="sourceApp">The app the messages were read from.</param>
    /// <param name="sourceSelf">The logged-in account of the source app.</param>
    /// <param name="isGroupChat">Selects the default heading.</param>
    /// <param name="title">Explicit heading; <c>null</c> falls back to the default.</param>
    public static PackedRecord Pack(
        IEnumerable<ChatMessage> selected,
        AppKind sourceApp,
        SelfProfile sourceSelf,
        bool isGroupChat = false,
        string? title = null)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(sourceSelf);

        var items = selected
            .Select(m => m.Clone())
            // OrderBy is a stable sort, so messages sharing a timestamp keep their list order.
            .OrderBy(m => m.Time)
            .ToList();

        var record = new PackedRecord
        {
            Items = items,
            SourceApp = sourceApp,
            SourceSelf = sourceSelf.Clone(),
            Title = string.IsNullOrWhiteSpace(title)
                ? (isGroupChat ? DefaultGroupTitle : DefaultPrivateTitle)
                : title!.Trim(),
        };

        record.Summary = RecordSummary.Build(items);
        return record;
    }
}
