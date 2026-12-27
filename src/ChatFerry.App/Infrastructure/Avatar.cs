using System.Windows.Media;

namespace ChatFerry.App.Infrastructure;

/// <summary>
/// Builds the initial-letter avatars shown in the lists.
/// </summary>
/// <remarks>
/// Real avatars are deliberately *not* downloaded for the lists: the URLs come from the clients and
/// may be unreachable, and a blocked network call must never make the UI hang. The avatar that
/// matters for the feature — the identity a forwarded record inherits — travels in the converted
/// payload as a URL/id, not as a picture in this window.
/// </remarks>
public static class Avatar
{
    private static readonly Color[] Palette =
    {
        Color.FromRgb(0x4C, 0x8B, 0xF5),
        Color.FromRgb(0x34, 0xB3, 0x5F),
        Color.FromRgb(0xF2, 0x99, 0x4A),
        Color.FromRgb(0xE0, 0x5A, 0x6B),
        Color.FromRgb(0x8E, 0x6F, 0xD8),
        Color.FromRgb(0x21, 0xB8, 0xC7),
        Color.FromRgb(0xA1, 0x88, 0x5F),
    };

    /// <summary>The character drawn inside the avatar circle.</summary>
    public static string Initial(string? name)
    {
        var text = (name ?? "").Trim();

        if (text.Length == 0)
        {
            return "?";
        }

        // A leading ASCII letter is upper-cased; a CJK ideograph is used as-is.
        var first = text[0];
        return char.IsAsciiLetter(first) ? char.ToUpperInvariant(first).ToString() : first.ToString();
    }

    /// <summary>A stable colour for a given name, so the same person keeps the same avatar colour.</summary>
    public static Brush BrushFor(string? name)
    {
        var text = name ?? "";

        // FNV-1a so the colour is stable across runs (string.GetHashCode is randomised per process).
        const uint offset = 2166136261;
        const uint prime = 16777619;
        var hash = offset;

        foreach (var ch in text)
        {
            hash ^= ch;
            hash *= prime;
        }

        var brush = new SolidColorBrush(Palette[hash % (uint)Palette.Length]);
        brush.Freeze();
        return brush;
    }
}
