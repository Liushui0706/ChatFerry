using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatFerry.Core.Conversion;
using ChatFerry.Core.Models;
using ChatFerry.Core.Serialization;

namespace ChatFerry.Bridges;

/// <summary>
/// WeChat adapter talking to the local HTTP shim in <c>tools/wcferry_http_bridge.py</c>, which in
/// turn drives the third-party <c>wcferry</c> (WeChatFerry) client.
/// </summary>
/// <remarks>
/// The shim owns the wcferry wire protocol, so this class only deals with JSON. Merged forward is
/// attempted as a real <c>appmsg</c> card when the installed wcferry build exposes an appmsg send
/// call; otherwise the shim reports <c>strategy: "text-fallback"</c> and this bridge surfaces that
/// degradation in <see cref="SendResult.Note"/> rather than pretending a card was delivered.
/// </remarks>
public sealed class WeChatHttpBridge : IClientBridge
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    private string _lastError = "";

    /// <param name="baseUrl">Shim endpoint, e.g. <c>http://127.0.0.1:10089</c>.</param>
    /// <param name="httpClient">Injected client (tests supply one with a stub handler).</param>
    public WeChatHttpBridge(string baseUrl, HttpClient? httpClient = null)
    {
        _baseUrl = (baseUrl ?? "").Trim().TrimEnd('/');

        if (_baseUrl.Length == 0)
        {
            _baseUrl = "http://127.0.0.1:10089";
        }

        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public AppKind App => AppKind.WeChat;

    public string DisplayName => "微信 (wcferry 桥接)";

    public string Endpoint => _baseUrl;

    public string LastError => _lastError;

    public BridgeCapabilities Capabilities { get; } = new(
        CanListSessions: true,
        CanReadMessages: true,
        CanSendText: true,
        // True in the sense of "will attempt a real card"; the realised strategy comes back in
        // SendResult.Strategy so the UI can tell the user when it degraded to text.
        CanSendMergeForward: true,
        CanSendFile: true);

    // ---------------------------------------------------------------------
    // Probe / identity
    // ---------------------------------------------------------------------

    public async Task<BridgeStatus> ProbeAsync(CancellationToken ct = default)
    {
        var (ok, root, error) = await GetAsync("/health", ct).ConfigureAwait(false);

        if (!ok)
        {
            return BridgeStatus.Offline(_baseUrl, error);
        }

        var installed = ReadBool(root, "wcferryInstalled");
        var loggedIn = ReadBool(root, "loggedIn");
        var wxid = ReadString(root, "wxid") ?? "";

        if (!installed)
        {
            return BridgeStatus.Offline(_baseUrl, "桥接已连通，但本机未安装 wcferry（pip install wcferry）");
        }

        return loggedIn
            ? BridgeStatus.Ready(_baseUrl, $"已登录：{wxid}")
            : BridgeStatus.Offline(_baseUrl, "wcferry 已安装但微信未登录");
    }

    public async Task<SelfProfile> GetSelfAsync(CancellationToken ct = default)
    {
        var (ok, root, error) = await GetAsync("/me", ct).ConfigureAwait(false);

        if (!ok)
        {
            _lastError = error;
            return new SelfProfile { App = AppKind.WeChat };
        }

        return new SelfProfile
        {
            App = AppKind.WeChat,
            UserId = ReadString(root, "userId") ?? "",
            DisplayName = ReadString(root, "displayName") ?? "",
            AvatarUrl = ReadString(root, "avatarUrl") ?? "",
        };
    }

    // ---------------------------------------------------------------------
    // Sessions
    // ---------------------------------------------------------------------

    public async Task<IReadOnlyList<ChatSession>> GetSessionsAsync(CancellationToken ct = default)
    {
        var (ok, root, error) = await GetAsync("/sessions?kind=all", ct).ConfigureAwait(false);

        if (!ok)
        {
            _lastError = error;
            return Array.Empty<ChatSession>();
        }

        var sessions = new List<ChatSession>();

        if (root?["sessions"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is not JsonObject session)
                {
                    continue;
                }

                var id = ReadString(session, "id") ?? "";
                if (id.Length == 0)
                {
                    continue;
                }

                sessions.Add(new ChatSession
                {
                    App = AppKind.WeChat,
                    Id = id,
                    Name = ReadString(session, "name") ?? id,
                    IsGroup = ReadBool(session, "isGroup"),
                    AvatarUrl = ReadString(session, "avatarUrl") ?? "",
                });
            }
        }

        return OneBot11Bridge.OrderSessions(sessions);
    }

    // ---------------------------------------------------------------------
    // Messages
    // ---------------------------------------------------------------------

    public async Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(
        ChatSession session,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        var clamped = Math.Clamp(limit, 1, 1000);
        var path = $"/messages?session={Uri.EscapeDataString(session.Id)}&limit={clamped}";

        var (ok, root, error) = await GetAsync(path, ct).ConfigureAwait(false);

        if (!ok)
        {
            _lastError = error;
            return Array.Empty<ChatMessage>();
        }

        var messages = new List<ChatMessage>();

        if (root?["messages"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is JsonObject obj)
                {
                    messages.Add(ReadMessage(obj));
                }
            }
        }

        return messages;
    }

    // ---------------------------------------------------------------------
    // Send
    // ---------------------------------------------------------------------

    public async Task<SendResult> SendPackedRecordAsync(
        PackedRecord record,
        ChatSession target,
        ForwardOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(options);

        var self = await GetSelfAsync(ct).ConfigureAwait(false);
        var prepared = RecordConverter.Prepare(record, self, options);

        var items = new JsonArray();
        foreach (var item in prepared.Items)
        {
            items.Add(WriteMessage(item));
        }

        var body = new JsonObject
        {
            ["session"] = target.Id,
            ["title"] = prepared.Title,
            ["summary"] = prepared.Summary,
            ["inheritSelfIdentity"] = options.InheritSelfIdentity,
            ["items"] = items,
        };

        var (ok, root, error) = await PostAsync("/send_forward", body, ct).ConfigureAwait(false);

        if (!ok)
        {
            _lastError = error;
            return SendResult.Failure(error);
        }

        var strategy = MapStrategy(ReadString(root, "strategy"));
        var messageId = ReadString(root, "messageId") ?? "";

        var result = SendResult.Success(strategy, messageId);

        if (strategy != SendStrategy.MergeForwardCard)
        {
            // Be explicit: the user asked for a card and did not get one.
            result.Note = "当前 wcferry 版本不支持发送合并转发卡片，已改发文本。";
        }

        return result;
    }

    public async Task<SendResult> SendTextAsync(ChatSession target, string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        var body = new JsonObject
        {
            ["session"] = target.Id,
            ["text"] = text ?? "",
        };

        var (ok, root, error) = await PostAsync("/send_text", body, ct).ConfigureAwait(false);

        if (!ok)
        {
            _lastError = error;
            return SendResult.Failure(error);
        }

        return SendResult.Success(SendStrategy.TextFallback, ReadString(root, "messageId") ?? "");
    }

    /// <summary>Maps the shim's strategy token onto <see cref="SendStrategy"/>.</summary>
    internal static SendStrategy MapStrategy(string? token)
    {
        return (token ?? "").Trim().ToLowerInvariant() switch
        {
            "appmsg" => SendStrategy.MergeForwardCard,
            "text-fallback" => SendStrategy.TextFallback,
            "file-fallback" => SendStrategy.FileFallback,
            _ => SendStrategy.TextFallback,
        };
    }

    // ---------------------------------------------------------------------
    // Payload mapping
    // ---------------------------------------------------------------------

    internal static ChatMessage ReadMessage(JsonObject obj)
    {
        return new ChatMessage
        {
            SenderId = ReadString(obj, "senderId") ?? "",
            SenderName = ReadString(obj, "senderName") ?? "",
            AvatarUrl = ReadString(obj, "avatarUrl") ?? "",
            Time = ReadTime(ReadString(obj, "time")),
            Kind = ChatMessage.ParseToken(ReadString(obj, "kind")),
            Content = ReadString(obj, "content") ?? "",
            FileName = ReadString(obj, "fileName") ?? "",
            FileSize = ReadLong(obj, "fileSize"),
            DurationSec = (int)ReadLong(obj, "durationSec"),
            RawPayload = obj.ToJsonString(),
        };
    }

    internal static JsonObject WriteMessage(ChatMessage message)
    {
        return new JsonObject
        {
            ["senderId"] = message.SenderId,
            ["senderName"] = message.DisplayName(),
            ["avatarUrl"] = message.AvatarUrl,
            // Round-trip ISO 8601 with the local offset, which is what the shim emits.
            ["time"] = message.Time == default
                ? ""
                : message.Time.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
            ["kind"] = message.KindToken,
            ["content"] = message.DisplayText(),
            ["fileName"] = message.FileName,
            ["fileSize"] = message.FileSize,
            ["durationSec"] = message.DurationSec,
        };
    }

    private static DateTimeOffset ReadTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return default;
        }

        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
            ? parsed
            : default;
    }

    // ---------------------------------------------------------------------
    // Transport
    // ---------------------------------------------------------------------

    private Task<(bool Ok, JsonObject? Root, string Error)> GetAsync(string path, CancellationToken ct)
        => SendAsync(HttpMethod.Get, path, null, ct);

    private Task<(bool Ok, JsonObject? Root, string Error)> PostAsync(string path, JsonObject body, CancellationToken ct)
        => SendAsync(HttpMethod.Post, path, body, ct);

    private async Task<(bool Ok, JsonObject? Root, string Error)> SendAsync(
        HttpMethod method,
        string path,
        JsonObject? body,
        CancellationToken ct)
    {
        var url = _baseUrl + path;

        try
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(JsonDefaults.Compact), Encoding.UTF8, "application/json");
            }

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);

            var payload = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            // The shim always answers 200 with an "ok" flag, except for unknown routes (404).
            if (!response.IsSuccessStatusCode)
            {
                return (false, null, $"HTTP {(int)response.StatusCode}: {Shorten(payload)}");
            }

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(payload);
            }
            catch (JsonException ex)
            {
                return (false, null, $"返回内容不是 JSON：{ex.Message}");
            }

            if (node is not JsonObject root)
            {
                return (false, null, "返回内容不是 JSON 对象");
            }

            if (!ReadBool(root, "ok"))
            {
                return (false, null, ReadString(root, "error") ?? "桥接返回失败");
            }

            return (true, root, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, null, "已取消");
        }
        catch (TaskCanceledException)
        {
            return (false, null, $"请求超时：{_baseUrl}");
        }
        catch (HttpRequestException ex)
        {
            return (false, null, $"无法连接 {_baseUrl}：{ex.Message}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
        {
            return (false, null, $"地址无效：{ex.Message}");
        }
    }

    private static string? ReadString(JsonObject? obj, string key)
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

            if (jsonValue.TryGetValue<bool>(out var b))
            {
                return b ? "true" : "false";
            }

            if (jsonValue.TryGetValue<long>(out var l))
            {
                return l.ToString(CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static bool ReadBool(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var value) || value is null)
        {
            return false;
        }

        if (value is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue<bool>(out var b))
            {
                return b;
            }

            if (jsonValue.TryGetValue<string>(out var s))
            {
                return string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
            }

            if (jsonValue.TryGetValue<long>(out var l))
            {
                return l != 0;
            }
        }

        return false;
    }

    private static long ReadLong(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var value) || value is null)
        {
            return 0;
        }

        if (value is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue<long>(out var l))
            {
                return l;
            }

            if (jsonValue.TryGetValue<double>(out var d))
            {
                return (long)d;
            }

            if (jsonValue.TryGetValue<string>(out var s) &&
                long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private static string Shorten(string text)
    {
        var flat = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return flat.Length <= 160 ? flat : flat[..160] + "…";
    }
}
