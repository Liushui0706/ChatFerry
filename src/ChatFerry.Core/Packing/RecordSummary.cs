using ChatFerry.Core.Models;

namespace ChatFerry.Core.Packing;

/// <summary>
/// Builds the one-line-per-message preview that both WeChat and QQ show underneath a
/// merged-record card heading.
/// </summary>
public static class RecordSummary
{
    /// <summary>Maximum number of preview lines kept in a card summary.</summary>
    public const int MaxPreviewLines = 4;

    /// <summary>Upper bound on the summary length, in characters.</summary>
    public const int MaxLength = 120;

    public static string Build(IReadOnlyList<ChatMessage> items)
    {
        if (items.Count == 0)
        {
            return "";
        }

        var lines = items
            .Take(MaxPreviewLines)
            .Select(item =>
            {
                // Newlines inside a preview line would break the card layout on both platforms.
                var text = item.DisplayText().Replace("\r", " ").Replace("\n", " ").Trim();
                return $"{item.DisplayName()}: {text}";
            })
            .ToList();

        var body = string.Join("\n", lines);

        // The "… 共 N 条" marker is the only place the true total survives, so it is reserved for
        // *before* the preview is clipped — otherwise a long preview would cut the count off.
        var marker = items.Count > MaxPreviewLines ? $"\n… 共 {items.Count} 条" : "";

        var budget = MaxLength - marker.Length;
        if (budget < 0)
        {
            // An absurdly long count could outgrow the whole budget; keep the marker anyway.
            return marker.TrimStart('\n');
        }

        if (body.Length > budget)
        {
            body = TruncateSafely(body, budget);
        }

        return body + marker;
    }

    /// <summary>
    /// Truncates without splitting a surrogate pair, which would leave a lone surrogate and make
    /// the string un-serialisable.
    /// </summary>
    private static string TruncateSafely(string text, int length)
    {
        if (length <= 0)
        {
            return "";
        }

        if (length >= text.Length)
        {
            return text;
        }

        var cut = length;

        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text[..cut];
    }
}
