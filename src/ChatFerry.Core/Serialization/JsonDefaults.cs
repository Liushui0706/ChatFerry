using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChatFerry.Core.Serialization;

/// <summary>
/// The JSON settings shared by everything that writes machine-readable output: bridge request
/// bodies, generated OneBot node arrays, and the settings file itself.
/// </summary>
public static class JsonDefaults
{
    /// <summary>
    /// Compact output with <em>relaxed</em> escaping.
    /// </summary>
    /// <remarks>
    /// By default <c>System.Text.Json</c> escapes every non-ASCII character, so a Chinese message
    /// goes out as <c>\u6211\u7684</c>. That is legal JSON, but it bloats every payload and some
    /// third-party OneBot implementations handle the escapes poorly. Relaxed escaping writes the
    /// characters as real UTF-8, which is valid JSON over a UTF-8 channel and much easier to debug.
    /// It is "unsafe" only in the HTML sense (it stops escaping <c>&lt; &gt; &amp; ' +</c>), which
    /// does not matter for JSON API payloads.
    /// </remarks>
    public static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Indented variant for human-edited files (the settings file).</summary>
    public static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };
}
