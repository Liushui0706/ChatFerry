using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatFerry.Core.Conversion;
using ChatFerry.Core.Models;
using ChatFerry.Core.QQ;
using ChatFerry.Core.Serialization;

namespace ChatFerry.Bridges;

/// <summary>
/// QQ adapter speaking the OneBot 11 HTTP API, as implemented by NapCat and LLOneBot.
/// </summary>
/// <remarks>
/// Merged forward is sent with the <c>send_group_forward_msg</c> / <c>send_private_forward_msg</c>
/// extensions, which both NapCat and LLOneBot provide. If the action is rejected the bridge falls
/// back to a formatted text message rather than failing the send.
/// </remarks>
public sealed class OneBot11Bridge : IClientBridge
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _token;

    private string _lastError = "";

    /// <param name="baseUrl">OneBot HTTP endpoint, e.g. <c>http://127.0.0.1:3000</c>.</param>
    /// <param name="accessToken">OneBot access token; empty when the endpoint is unauthenticated.</param>
    /// <param name="httpClient">Injected client (tests supply one with a stub handler).</param>
    public OneBot11Bridge(string baseUrl, string accessToken = "", HttpClient? httpClient = null)
    {
        _baseUrl = (baseUrl ?? "").Trim().TrimEnd('/');

        if (_baseUrl.Length == 0)
        {
            _baseUrl = "http://127.0.0.1:3000";
        }

        _token = (accessToken ?? "").Trim();

        // The default client is created once per bridge and lives as long as the app; HttpClient is
        // designed to be long-lived, so there is nothing to dispose.
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public AppKind App => AppKind.QQ;

    public string DisplayName => "QQ (OneBot 11)";

    public string Endpoint => _baseUrl;

    public string LastError => _lastError;

    public BridgeCapabilities Capabilities { get; } = new(
        CanListSessions: true,
        CanReadMessages: true,
        CanSendText: true,
        CanSendMergeForward: true,
        CanSendFile: false);

    // ---------------------------------------------------------------------
    // Probe / identity
    // ---------------------------------------------------------------------

    public async Task<BridgeStatus> ProbeAsync(CancellationToken ct = default)
    {
        var (ok, data, error) = await CallAsync("get_login_info", null, ct).ConfigureAwait(false);

        if (!ok)
        {
            return BridgeStatus.Offline(_baseUrl, error);
        }

        var nickname = OneBotSegments.ReadString(data as JsonObject, "nickname") ?? "";
        var userId = OneBotSegments.ReadString(data as JsonObject, "user_id") ?? "";

        return string.IsNullOrWhiteSpace(userId)
            ? BridgeStatus.Offline(_baseUrl, "connected but not logged in")
            : BridgeStatus.Ready(_baseUrl, $"已登录：{nickname} ({userId})");
    }

    public async Task<SelfProfile> GetSelfAsync(CancellationToken ct = default)
    {
        var (ok, data, error) = await CallAsync("get_login_info", null, ct).ConfigureAwait(false);

        if (!ok)
        {
            _lastError = error;
            return new SelfProfile { App = AppKind.QQ };
        }

        var obj = data as JsonObject;
        var userId = OneBotSegments.ReadString(obj, "user_id") ?? "";
        var nickname = OneBotSegments.ReadString(obj, "nickname") ?? "";

        return new SelfProfile
        {
            App = AppKind.QQ,
            UserId = userId,
            DisplayName = nickname,
            AvatarUrl = UserAvatarUrl(userId),
        };
    }

    // ---------------------------------------------------------------------
    // Sessions
    // ---------------------------------------------------------------------

    public async Task<IReadOnlyList<ChatSession>> GetSessionsAsync(CancellationToken ct = default)
    {
        var result = new List<ChatSession>();

        var (groupsOk, groupsData, groupsError) = await CallAsync("get_group_list", null, ct).ConfigureAwait(false);
        if (groupsOk)
        {
            foreach (var node in EnumerateArray(groupsData))
            {
                if (node is not JsonObject group)
                {
                    continue;
                }

                var id = OneBotSegments.ReadString(group, "group_id") ?? "";
                if (id.Length == 0)
                {
                    continue;
                }

                result.Add(new ChatSession
                {
                    App = AppKind.QQ,
                    Id = id,
                    Name = OneBotSegments.ReadString(group, "group_name") ?? id,
                    IsGroup = true,
                    AvatarUrl = GroupAvatarUrl(id),
                });
            }
        }
        else
        {
            _lastError = groupsError;
        }

        var (friendsOk, friendsData, friendsError) = await CallAsync("get_friend_list", null, ct).ConfigureAwait(false);
        if (friendsOk)
        {
            foreach (var node in EnumerateArray(friendsData))
            {
                if (node is not JsonObject friend)
                {
                    continue;
                }

                var id = OneBotSegments.ReadString(friend, "user_id") ?? "";
                if (id.Length == 0)
                {
                    continue;
                }

                // A remark is what the user actually sees, so prefer it over the nickname.
                var remark = OneBotSegments.ReadString(friend, "remark");
                var nickname = OneBotSegments.ReadString(friend, "nickname") ?? id;

                result.Add(new ChatSession
                {
                    App = AppKind.QQ,
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(remark) ? nickname : remark,
                    IsGroup = false,
                    AvatarUrl = UserAvatarUrl(id),
                });
            }
        }
        else
        {
            _lastError = friendsError;
        }

        return OrderSessions(result);
    }

    /// <summary>Groups first, then friends, each alphabetical — matches the WeChat bridge ordering.</summary>
    internal static List<ChatSession> OrderSessions(List<ChatSession> sessions)
    {
        return sessions
            .GroupBy(s => s.Id)
            .Select(g => g.First())
            .OrderByDescending(s => s.IsGroup)
            .ThenBy(s => s.Name, StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), ignoreCase: true))
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();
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

        var body = new JsonObject
        {
            ["count"] = Math.Clamp(limit, 1, 500),
        };

        var action = session.IsGroup ? "get_group_msg_history" : "get_friend_msg_history";
        body[session.IsGroup ? "group_id" : "user_id"] = IdNode(session.Id);

        var (ok, data, error) = await CallAsync(action, body, ct).ConfigureAwait(false);
        if (!ok)
        {
            _lastError = error;
            return Array.Empty<ChatMessage>();
        }

        // NapCat wraps the list as { messages: [...] }; some builds return the array directly.
        var listNode = data switch
        {
            JsonObject obj when obj["messages"] is JsonArray wrapped => wrapped,
            JsonArray array => array,
            _ => null,
        };

        if (listNode is null)
        {
            return Array.Empty<ChatMessage>();
        }

        var messages = new List<ChatMessage>();
        foreach (var node in listNode)
        {
            if (node is JsonObject obj)
            {
                var message = OneBotSegments.ReadMessage(obj);
                if (message is not null)
                {
                    message.AvatarUrl = UserAvatarUrl(message.SenderId);
                    messages.Add(message);
                }
            }
        }

        // History comes back newest-first; the UI reads oldest-first.
        messages.Reverse();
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
        var nodes = RecordConverter.ToQQNodes(record, self, options);

        var array = new JsonArray();
        foreach (var node in nodes)
        {
            array.Add(node.DeepClone());
        }

        var body = new JsonObject { ["messages"] = array };
        body[target.IsGroup ? "group_id" : "user_id"] = IdNode(target.Id);

        var action = target.IsGroup ? "send_group_forward_msg" : "send_private_forward_msg";
        var (ok, data, error) = await CallAsync(action, body, ct).ConfigureAwait(false);

        if (ok)
        {
            var messageId = OneBotSegments.ReadString(data as JsonObject, "message_id")
                            ?? OneBotSegments.ReadString(data as JsonObject, "messageId")
                            ?? "";

            return SendResult.Success(SendStrategy.MergeForwardCard, messageId);
        }

        // The forward extension is not universally available (older builds, restricted accounts),
        // so degrade to a readable text block instead of losing the content.
        var fallbackText = RecordConverter.ToPlainText(prepared);
        var fallback = await SendTextAsync(target, fallbackText, ct).ConfigureAwait(false);

        if (fallback.Ok)
        {
            fallback.Strategy = SendStrategy.TextFallback;
            fallback.Note = $"合并转发失败（{error}），已改发文本。";
        }

        return fallback;
    }

    public async Task<SendResult> SendTextAsync(ChatSession target, string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        var body = new JsonObject
        {
            ["message"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["data"] = new JsonObject { ["text"] = text ?? "" },
            }),
        };
        body[target.IsGroup ? "group_id" : "user_id"] = IdNode(target.Id);

        var action = target.IsGroup ? "send_group_msg" : "send_private_msg";
        var (ok, data, error) = await CallAsync(action, body, ct).ConfigureAwait(false);

        if (!ok)
        {
            _lastError = error;
            return SendResult.Failure(error);
        }

        var messageId = OneBotSegments.ReadString(data as JsonObject, "message_id") ?? "";
        return SendResult.Success(SendStrategy.TextFallback, messageId);
    }

    // ---------------------------------------------------------------------
    // Transport
    // ---------------------------------------------------------------------

    /// <summary>
    /// POSTs one OneBot action. A non-zero <c>retcode</c>, or a <c>status</c> of anything but
    /// <c>ok</c>/<c>async</c>, is reported as a failure rather than an exception.
    /// </summary>
    private async Task<(bool Ok, JsonNode? Data, string Error)> CallAsync(
        string action,
        JsonObject? body,
        CancellationToken ct)
    {
        var url = $"{_baseUrl}/{action}";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(
                    (body ?? new JsonObject()).ToJsonString(JsonDefaults.Compact),
                    Encoding.UTF8,
                    "application/json"),
            };

            if (_token.Length > 0)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            }

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);

            var payload = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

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

            var status = OneBotSegments.ReadString(root, "status") ?? "";
            var retcodeText = OneBotSegments.ReadString(root, "retcode");

            var retcodeFailed = long.TryParse(retcodeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var retcode)
                                && retcode != 0;

            if (retcodeFailed || (status.Length > 0 && status is not ("ok" or "async")))
            {
                var message = OneBotSegments.ReadString(root, "message")
                              ?? OneBotSegments.ReadString(root, "wording")
                              ?? OneBotSegments.ReadString(root, "msg")
                              ?? status;

                return (false, null, string.IsNullOrWhiteSpace(message) ? "OneBot 调用失败" : message!);
            }

            return (true, root["data"], "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, null, "已取消");
        }
        catch (TaskCanceledException)
        {
            // HttpClient signals its own timeout as a cancellation, not a TimeoutException.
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

    private static IEnumerable<JsonNode?> EnumerateArray(JsonNode? node)
    {
        return node is JsonArray array ? array : Enumerable.Empty<JsonNode?>();
    }

    private static string Shorten(string text)
    {
        var flat = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return flat.Length <= 160 ? flat : flat[..160] + "…";
    }

    /// <summary>Ids go out as JSON numbers when they look numeric; QQ ids always are.</summary>
    private static JsonNode IdNode(string id)
    {
        var trimmed = (id ?? "").Trim();

        if (trimmed.Length > 0
            && trimmed.All(char.IsAsciiDigit)
            && long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            return JsonValue.Create(number)!;
        }

        return JsonValue.Create(trimmed)!;
    }

    public static string UserAvatarUrl(string uin)
    {
        var id = (uin ?? "").Trim();
        return id.Length == 0 ? "" : $"https://q1.qlogo.cn/g?b=qq&nk={id}&s=640";
    }

    public static string GroupAvatarUrl(string groupId)
    {
        var id = (groupId ?? "").Trim();
        return id.Length == 0 ? "" : $"https://p.qlogo.cn/gh/{id}/{id}/640";
    }
}
