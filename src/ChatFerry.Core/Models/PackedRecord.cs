namespace ChatFerry.Core.Models;

/// <summary>
/// A "merged forward" card: what the user gets after multi-selecting messages and packing them.
/// This is the single object that travels across the app boundary.
/// </summary>
public sealed class PackedRecord
{
    /// <summary>Card heading, e.g. <c>群聊的聊天记录</c>.</summary>
    public string Title { get; set; } = "聊天记录";

    /// <summary>Short preview line ("张三: 你好\n李四: 在吗"), always regenerated from <see cref="Items"/>.</summary>
    public string Summary { get; set; } = "";

    public List<ChatMessage> Items { get; set; } = new();

    /// <summary>The app the record was read from.</summary>
    public AppKind SourceApp { get; set; }

    /// <summary>The account that produced the pack on the source side.</summary>
    public SelfProfile SourceSelf { get; set; } = new();

    public int Count => Items.Count;

    public DateTimeOffset Earliest()
        => Items.Count == 0 ? DateTimeOffset.MinValue : Items.Min(i => i.Time);

    public DateTimeOffset Latest()
        => Items.Count == 0 ? DateTimeOffset.MinValue : Items.Max(i => i.Time);

    public PackedRecord Clone() => new()
    {
        Title = Title,
        Summary = Summary,
        SourceApp = SourceApp,
        SourceSelf = SourceSelf.Clone(),
        Items = Items.Select(i => i.Clone()).ToList(),
    };
}
