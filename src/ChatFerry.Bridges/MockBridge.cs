using ChatFerry.Core.Conversion;
using ChatFerry.Core.Models;

namespace ChatFerry.Bridges;

/// <summary>
/// An in-memory bridge with canned data, so the whole UI — multi-select, pack, cross-app convert,
/// send — can be exercised on a machine with neither WeChat nor QQ installed.
/// </summary>
/// <remarks>
/// It deliberately reports <see cref="SendStrategy.Simulated"/>: nothing is delivered to any client,
/// and the UI says so. It is the offline counterpart to <see cref="OneBot11Bridge"/> and
/// <see cref="WeChatHttpBridge"/>.
/// </remarks>
public sealed class MockBridge : IClientBridge
{
    private readonly AppKind _app;
    private readonly List<ChatSession> _sessions;
    private readonly List<ChatMessage> _messages = new();

    private string _lastError = "";

    public MockBridge(AppKind app)
    {
        _app = app;

        if (app == AppKind.WeChat)
        {
            _sessions = new List<ChatSession>
            {
                new() { App = app, Id = "12345678@chatroom", Name = "产品讨论组", IsGroup = true, AvatarUrl = "" },
                new() { App = app, Id = "wxid_zhangsan", Name = "张三", IsGroup = false, AvatarUrl = "" },
            };
        }
        else
        {
            _sessions = new List<ChatSession>
            {
                new() { App = app, Id = "778899001", Name = "技术交流群", IsGroup = true, AvatarUrl = OneBot11Bridge.GroupAvatarUrl("778899001") },
                new() { App = app, Id = "10001", Name = "李四", IsGroup = false, AvatarUrl = OneBot11Bridge.UserAvatarUrl("10001") },
            };
        }

        Seed();
    }

    public AppKind App => _app;

    public string DisplayName => _app == AppKind.WeChat ? "微信 (模拟)" : "QQ (模拟)";

    public string Endpoint => "(mock)";

    public string LastError => _lastError;

    public BridgeCapabilities Capabilities { get; } = BridgeCapabilities.Full;

    private void Seed()
    {
        var baseTime = new DateTimeOffset(2024, 5, 20, 9, 30, 0, TimeSpan.FromHours(8));

        // The WeChat identity and the QQ identity differ, which is exactly what the identity
        // inheritance option is about.
        var self = _app == AppKind.WeChat
            ? (Id: "wxid_me", Name: "我（微信）")
            : (Id: "10086", Name: "我（QQ）");

        var senders = _app == AppKind.WeChat
            ? new[] { ("wxid_zhangsan", "张三"), ("wxid_lisi", "李四"), ("wxid_wangwu", "王五") }
            : new[] { ("10001", "李四"), ("10002", "王五"), ("10003", "赵六") };

        var texts = new[]
        {
            "大家下午三点开个会，讨论下跨应用转发的方案。",
            "收到，我准备一下演示材料。",
            "合并转发的时候要注意保留原来的发言人和时间。",
            "另外头像和昵称要继承当前软件的账号。",
            "[图片]",
            "好的，那就这么定了。",
        };

        for (var i = 0; i < texts.Length; i++)
        {
            var sender = senders[i % senders.Length];
            _messages.Add(new ChatMessage
            {
                SenderId = sender.Item1,
                SenderName = sender.Item2,
                Time = baseTime.AddMinutes(i * 7),
                Kind = texts[i] == "[图片]" ? MessageKind.Image : MessageKind.Text,
                Content = texts[i] == "[图片]" ? "[图片]" : texts[i],
            });
        }

        _ = self;
    }

    public Task<BridgeStatus> ProbeAsync(CancellationToken ct = default)
        => Task.FromResult(BridgeStatus.Ready("(mock)", "模拟模式：不连接任何客户端"));

    public Task<SelfProfile> GetSelfAsync(CancellationToken ct = default)
    {
        var profile = _app == AppKind.WeChat
            ? new SelfProfile { App = _app, UserId = "wxid_me", DisplayName = "我（微信）", AvatarUrl = "" }
            : new SelfProfile
            {
                App = _app,
                UserId = "10086",
                DisplayName = "我（QQ）",
                AvatarUrl = OneBot11Bridge.UserAvatarUrl("10086"),
            };

        return Task.FromResult(profile);
    }

    public Task<IReadOnlyList<ChatSession>> GetSessionsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ChatSession>>(_sessions.Select(s => s.Clone()).ToList());

    public Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(ChatSession session, int limit, CancellationToken ct = default)
    {
        _ = session;
        var clamped = Math.Clamp(limit, 1, 1000);
        return Task.FromResult<IReadOnlyList<ChatMessage>>(
            _messages.Skip(Math.Max(0, _messages.Count - clamped)).Select(m => m.Clone()).ToList());
    }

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

        // Do the conversion for real so the payload is exercised, then throw it away — the point of
        // the mock is to prove the pipeline runs, not to deliver anything.
        var payload = _app == AppKind.WeChat
            ? RecordConverter.ToWeChatXml(record, self, options)
            : RecordConverter.SerializeNodes(RecordConverter.ToQQNodes(record, self, options));

        var note = _app == AppKind.WeChat
            ? "模拟模式：已生成微信合并转发 XML，未发送。"
            : "模拟模式：已生成 QQ 转发节点，未发送。";

        return await Task.FromResult(
            SendResult.Success(SendStrategy.Simulated, "", $"{note}（{payload.Length} 字符 → {target.DisplayName}）"))
            .ConfigureAwait(false);
    }

    public Task<SendResult> SendTextAsync(ChatSession target, string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Task.FromResult(SendResult.Success(
            SendStrategy.Simulated,
            "",
            $"模拟模式：未发送「{(text ?? "").Length} 字符」到 {target.DisplayName}。"));
    }
}
