using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using ChatFerry.Bridges;
using ChatFerry.Core.Models;
using ChatFerry.Core.Packing;

namespace ChatFerry.Tests;

/// <summary>
/// Tests for the two real bridges against a stub HTTP handler, plus the offline mock bridge.
/// Nothing here opens a socket.
/// </summary>
internal static class BridgeTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("QQ bridge: probe reports an online account", QQProbeOnline);
        runner.Add("QQ bridge: sessions put groups before friends", QQSessions);
        runner.Add("QQ bridge: history is returned oldest-first", QQMessages);
        runner.Add("QQ bridge: send uses send_group_forward_msg with converted nodes", QQSendForward);
        runner.Add("QQ bridge: a rejected forward degrades to text", QQSendForwardFallback);
        runner.Add("QQ bridge: access token is sent as a bearer header", QQTokenHeader);
        runner.Add("QQ bridge: an unreachable endpoint reports failure, not an exception", QQUnreachable);
        runner.Add("WeChat bridge: probe distinguishes missing wcferry from logged-out", WeChatProbe);
        runner.Add("WeChat bridge: sessions and messages are mapped", WeChatRead);
        runner.Add("WeChat bridge: an appmsg strategy is reported as a real card", WeChatSendCard);
        runner.Add("WeChat bridge: a text-fallback strategy is reported honestly", WeChatSendFallback);
        runner.Add("Mock bridge: an end-to-end pack and send succeeds", MockEndToEnd);
    }

    private static PackedRecord SampleRecord() => new()
    {
        Title = "产品讨论组",
        SourceApp = AppKind.WeChat,
        SourceSelf = new SelfProfile { App = AppKind.WeChat, UserId = "wxid_me", DisplayName = "我自己" },
        Summary = "张三: 大家下午三点开会",
        Items =
        {
            new ChatMessage
            {
                SenderId = "wxid_a",
                SenderName = "张三",
                Content = "大家下午三点开会",
                Kind = MessageKind.Text,
                Time = new DateTimeOffset(2024, 5, 20, 9, 30, 0, TimeSpan.FromHours(8)),
            },
            new ChatMessage
            {
                SenderId = "wxid_b",
                SenderName = "李四",
                Content = "[图片]",
                Kind = MessageKind.Image,
                Time = new DateTimeOffset(2024, 5, 20, 9, 35, 0, TimeSpan.FromHours(8)),
            },
        },
    };

    private static ChatSession GroupTarget() => new()
    {
        App = AppKind.QQ,
        Id = "778899001",
        Name = "技术交流群",
        IsGroup = true,
    };

    private static ChatSession FriendTarget() => new()
    {
        App = AppKind.QQ,
        Id = "10001",
        Name = "李四",
        IsGroup = false,
    };

    // ------------------------------------------------------------------
    // QQ / OneBot 11
    // ------------------------------------------------------------------

    private static OneBot11Bridge QQBridge(StubHandler handler, string token = "")
        => new("http://127.0.0.1:3000", token, new HttpClient(handler));

    private static HttpResponseMessage QQRoute(HttpRequestMessage request, string body)
    {
        return request.RequestUri!.Segments[^1] switch
        {
            "get_login_info" => StubHandler.Json("""{"status":"ok","retcode":0,"data":{"user_id":10086,"nickname":"我的QQ"}}"""),
            "get_group_list" => StubHandler.Json("""{"status":"ok","retcode":0,"data":[{"group_id":778899001,"group_name":"技术交流群"},{"group_id":123,"group_name":"另外的群"}]}"""),
            "get_friend_list" => StubHandler.Json("""{"status":"ok","retcode":0,"data":[{"user_id":10001,"nickname":"张三","remark":"老张"}]}"""),
            "get_group_msg_history" => StubHandler.Json("""
                {"status":"ok","retcode":0,"data":{"messages":[
                  {"message_id":2,"sender":{"user_id":10001,"nickname":"张三"},"time":1716169500,
                   "message":[{"type":"text","data":{"text":"后一条"}}]},
                  {"message_id":1,"sender":{"user_id":10002,"nickname":"李四"},"time":1716168600,
                   "message":[{"type":"image","data":{"file":"x.png"}}]}
                ]}}
                """),
            "send_group_forward_msg" => StubHandler.Json("""{"status":"ok","retcode":0,"data":{"message_id":4242}}"""),
            "send_private_forward_msg" => StubHandler.Json("""{"status":"ok","retcode":0,"data":{"message_id":4343}}"""),
            "send_group_msg" => StubHandler.Json("""{"status":"ok","retcode":0,"data":{"message_id":5151}}"""),
            "send_private_msg" => StubHandler.Json("""{"status":"ok","retcode":0,"data":{"message_id":5252}}"""),
            _ => StubHandler.Json("""{"status":"failed","retcode":1404,"message":"unknown action"}"""),
        };
    }

    private static async Task QQProbeOnline()
    {
        var bridge = QQBridge(new StubHandler(QQRoute));
        var status = await bridge.ProbeAsync().ConfigureAwait(false);

        Check.True(status.Online, "a valid response means online");
        Check.Contains(status.Detail, "我的QQ", "detail names the logged-in account");
        Check.Equal("http://127.0.0.1:3000", status.Endpoint, "endpoint is reported");
    }

    private static async Task QQSessions()
    {
        var bridge = QQBridge(new StubHandler(QQRoute));
        var sessions = await bridge.GetSessionsAsync().ConfigureAwait(false);

        Check.Equal(3, sessions.Count, "two groups plus one friend");

        // Groups must come first so the target picker reads the same for both apps.
        Check.True(sessions[0].IsGroup, "first session is a group");
        Check.True(sessions[1].IsGroup, "second session is a group");
        Check.False(sessions[2].IsGroup, "last session is the friend");

        Check.Equal("技术交流群", sessions[0].Name, "group name");
        Check.Equal("778899001", sessions[0].Id, "group id as a string");
        Check.Equal(AppKind.QQ, sessions[0].App, "app is QQ");

        // A remark is what the user sees in QQ, so it wins over the nickname.
        Check.Equal("老张", sessions[2].Name, "friend remark takes precedence");
    }

    private static async Task QQMessages()
    {
        var bridge = QQBridge(new StubHandler(QQRoute));
        var messages = await bridge.GetMessagesAsync(GroupTarget(), 50).ConfigureAwait(false);

        Check.Equal(2, messages.Count, "two messages");
        Check.Equal("李四", messages[0].SenderName, "history is reversed to oldest-first");
        Check.Equal(MessageKind.Image, messages[0].Kind, "an image segment maps to Image");
        Check.Equal("[图片]", messages[0].Content, "the image becomes a placeholder");

        Check.Equal("张三", messages[1].SenderName, "newest message is last");
        Check.Equal("后一条", messages[1].Content, "text content");
        Check.True(messages[1].AvatarUrl.Contains("10001"), "avatar url is derived from the uin");
    }

    private static async Task QQSendForward()
    {
        var handler = new StubHandler(QQRoute);
        var bridge = QQBridge(handler);

        var options = new ForwardOptions { IdentityMode = ForwardIdentityMode.InheritSelf };
        var result = await bridge.SendPackedRecordAsync(SampleRecord(), GroupTarget(), options).ConfigureAwait(false);

        Check.True(result.Ok, $"send must succeed: {result.Error}");
        Check.Equal(SendStrategy.MergeForwardCard, result.Strategy, "a real forward card was sent");
        Check.Equal("4242", result.MessageId, "message id is surfaced");

        var sent = handler.Requests.Last();
        Check.Equal("send_group_forward_msg", sent.LastSegment, "the group forward action is used");
        Check.Contains(sent.Body, "group_id", "the target group is addressed");
        Check.Contains(sent.Body, "778899001", "the group id is numeric");

        // Two items → two nodes, each carrying my QQ nickname, in one message envelope.
        Check.Contains(sent.Body, "node", "nodes are present");
        Check.Contains(sent.Body, "我的QQ", "identity is inherited by every node");
        Check.Equal(2, CountOccurrences(sent.Body, "\"type\":\"node\""), "one node per selected message");

        // A private target must use the private action and the user_id field.
        var privateResult = await bridge.SendPackedRecordAsync(SampleRecord(), FriendTarget(), options).ConfigureAwait(false);
        Check.True(privateResult.Ok, "private send must succeed");
        Check.Equal("send_private_forward_msg", handler.Requests.Last().LastSegment, "private forward action");
        Check.Contains(handler.Requests.Last().Body, "user_id", "the friend is addressed by user_id");
    }

    private static async Task QQSendForwardFallback()
    {
        // Reject only the forward extension, as an older OneBot build would.
        var handler = new StubHandler((request, body) =>
            request.RequestUri!.Segments[^1] == "send_group_forward_msg"
                ? StubHandler.Json("""{"status":"failed","retcode":1404,"message":"unsupported action"}""")
                : QQRoute(request, body));

        var bridge = QQBridge(handler);
        var result = await bridge.SendPackedRecordAsync(
            SampleRecord(),
            GroupTarget(),
            new ForwardOptions()).ConfigureAwait(false);

        Check.True(result.Ok, "the fallback path must still deliver");
        Check.Equal(SendStrategy.TextFallback, result.Strategy, "the strategy is reported as text");
        Check.Contains(result.Note, "unsupported action", "the reason is surfaced to the user");

        var sent = handler.Requests.Last();
        Check.Equal("send_group_msg", sent.LastSegment, "a plain message action is used");
        Check.Contains(sent.Body, "[合并转发]", "the text carries a record header");
        Check.Contains(sent.Body, "大家下午三点开会", "the text carries the content");
    }

    private static async Task QQTokenHeader()
    {
        var handler = new StubHandler(QQRoute);
        var bridge = QQBridge(handler, "s3cret");

        await bridge.ProbeAsync().ConfigureAwait(false);

        Check.Equal("Bearer s3cret", handler.Last.Authorization, "the token is sent as a bearer header");
    }

    private static async Task QQUnreachable()
    {
        var handler = new StubHandler((_, _) =>
            throw new HttpRequestException("connection refused"));

        var bridge = QQBridge(handler);

        var status = await bridge.ProbeAsync().ConfigureAwait(false);
        Check.False(status.Online, "an unreachable endpoint is offline");
        Check.Contains(status.Detail, "connection refused", "the transport error is reported");

        var result = await bridge.SendPackedRecordAsync(
            SampleRecord(),
            GroupTarget(),
            new ForwardOptions()).ConfigureAwait(false);
        Check.False(result.Ok, "send must fail rather than throw");
        Check.True(result.Error.Length > 0, "the failure carries a reason");
    }

    // ------------------------------------------------------------------
    // WeChat HTTP shim
    // ------------------------------------------------------------------

    private static WeChatHttpBridge WeChatBridge(StubHandler handler)
        => new("http://127.0.0.1:10089", new HttpClient(handler));

    private static HttpResponseMessage WeChatRoute(HttpRequestMessage request, string body)
    {
        var path = request.RequestUri!.AbsolutePath;

        if (path == "/health")
        {
            return StubHandler.Json("""{"ok":true,"wcferryInstalled":true,"loggedIn":true,"wxid":"wxid_me","version":"1.0"}""");
        }

        if (path == "/me")
        {
            return StubHandler.Json("""{"ok":true,"userId":"wxid_me","displayName":"我自己","avatarUrl":"https://wx.qlogo.cn/me.png"}""");
        }

        if (path == "/sessions")
        {
            return StubHandler.Json("""
                {"ok":true,"sessions":[
                  {"id":"wxid_a","name":"张三","isGroup":false,"avatarUrl":""},
                  {"id":"1234@chatroom","name":"产品讨论组","isGroup":true,"avatarUrl":""}
                ]}
                """);
        }

        if (path == "/messages")
        {
            return StubHandler.Json("""
                {"ok":true,"messages":[
                  {"senderId":"wxid_a","senderName":"张三","avatarUrl":"","time":"2024-05-20T09:30:00+08:00",
                   "kind":"text","content":"大家下午三点开会","fileName":"","fileSize":0,"durationSec":0},
                  {"senderId":"wxid_b","senderName":"李四","avatarUrl":"","time":"2024-05-20T09:35:00+08:00",
                   "kind":"image","content":"[图片]","fileName":"","fileSize":0,"durationSec":0}
                ]}
                """);
        }

        if (path == "/send_forward")
        {
            return StubHandler.Json("""{"ok":true,"messageId":"","strategy":"appmsg"}""");
        }

        if (path == "/send_text")
        {
            return StubHandler.Json("""{"ok":true,"messageId":""}""");
        }

        return StubHandler.Json("""{"ok":false,"error":"not found"}""");
    }

    private static async Task WeChatProbe()
    {
        var online = await WeChatBridge(new StubHandler(WeChatRoute)).ProbeAsync().ConfigureAwait(false);
        Check.True(online.Online, "healthy shim with a logged-in client is online");
        Check.Contains(online.Detail, "wxid_me", "detail names the logged-in account");

        // wcferry missing must be distinguishable from a logged-out client.
        var missing = new StubHandler((_, _) =>
            StubHandler.Json("""{"ok":true,"wcferryInstalled":false,"loggedIn":false,"wxid":null,"version":"1.0"}"""));
        var missingStatus = await WeChatBridge(missing).ProbeAsync().ConfigureAwait(false);
        Check.False(missingStatus.Online, "no wcferry means offline");
        Check.Contains(missingStatus.Detail, "wcferry", "the reason mentions the missing package");

        var loggedOut = new StubHandler((_, _) =>
            StubHandler.Json("""{"ok":true,"wcferryInstalled":true,"loggedIn":false,"wxid":null,"version":"1.0"}"""));
        var loggedOutStatus = await WeChatBridge(loggedOut).ProbeAsync().ConfigureAwait(false);
        Check.False(loggedOutStatus.Online, "a logged-out client is offline");
        Check.Contains(loggedOutStatus.Detail, "未登录", "the reason says the client is logged out");
    }

    private static async Task WeChatRead()
    {
        var bridge = WeChatBridge(new StubHandler(WeChatRoute));

        var self = await bridge.GetSelfAsync().ConfigureAwait(false);
        Check.Equal("wxid_me", self.UserId, "self id");
        Check.Equal("我自己", self.DisplayName, "self name");
        Check.Equal(AppKind.WeChat, self.App, "app is WeChat");

        var sessions = await bridge.GetSessionsAsync().ConfigureAwait(false);
        Check.Equal(2, sessions.Count, "two sessions");
        Check.True(sessions[0].IsGroup, "the group is ordered first");
        Check.Equal("产品讨论组", sessions[0].Name, "group name");
        Check.Equal(AppKind.WeChat, sessions[0].App, "app is WeChat");

        var messages = await bridge.GetMessagesAsync(sessions[0], 100).ConfigureAwait(false);
        Check.Equal(2, messages.Count, "two messages");
        Check.Equal("张三", messages[0].SenderName, "sender name");
        Check.Equal(MessageKind.Image, messages[1].Kind, "kind token is mapped");
        Check.Equal(
            2024,
            messages[0].Time.ToLocalTime().Year,
            "an ISO-8601 time parses into a real timestamp");
        Check.True(messages[0].Time != default, "time is not the default value");
    }

    private static async Task WeChatSendCard()
    {
        var handler = new StubHandler(WeChatRoute);
        var bridge = WeChatBridge(handler);

        var options = new ForwardOptions { IdentityMode = ForwardIdentityMode.InheritSelf };
        var result = await bridge.SendPackedRecordAsync(SampleRecord(), GroupTarget(), options).ConfigureAwait(false);

        Check.True(result.Ok, $"send must succeed: {result.Error}");
        Check.Equal(SendStrategy.MergeForwardCard, result.Strategy, "appmsg maps to a real card");
        Check.Equal("", result.Note, "no degradation note when a card was delivered");

        var sent = handler.Requests.Last();
        Check.Equal("778899001", ReadJsonString(sent.Body, "session"), "the session is the target id");
        Check.True(sent.Body.Contains("\"inheritSelfIdentity\":true", StringComparison.Ordinal), "the identity flag is sent");
        Check.Contains(sent.Body, "我自己", "items carry the inherited display name");
        Check.Contains(sent.Body, "大家下午三点开会", "items carry the content");
    }

    private static async Task WeChatSendFallback()
    {
        // The shim reports which rung of its strategy chain it used.
        var handler = new StubHandler((_, _) =>
            StubHandler.Json("""{"ok":true,"messageId":"","strategy":"text-fallback"}"""));

        var bridge = WeChatBridge(handler);
        var result = await bridge.SendPackedRecordAsync(
            SampleRecord(),
            GroupTarget(),
            new ForwardOptions()).ConfigureAwait(false);

        Check.True(result.Ok, "the shim still delivered something");
        Check.Equal(SendStrategy.TextFallback, result.Strategy, "text-fallback maps to TextFallback");
        Check.True(result.Note.Length > 0, "the user must be told that no card was delivered");
        Check.Contains(result.Note, "合并转发", "the note explains what degraded");
    }

    // ------------------------------------------------------------------
    // Mock bridge
    // ------------------------------------------------------------------

    private static async Task MockEndToEnd()
    {
        var wechat = new MockBridge(AppKind.WeChat);
        var qq = new MockBridge(AppKind.QQ);

        var wechatStatus = await wechat.ProbeAsync().ConfigureAwait(false);
        Check.True(wechatStatus.Online, "the mock is always available");

        var wechatSessions = await wechat.GetSessionsAsync().ConfigureAwait(false);
        Check.True(wechatSessions.Count > 0, "the mock seeds sessions");

        var group = wechatSessions.First(s => s.IsGroup);
        var messages = await wechat.GetMessagesAsync(group, 100).ConfigureAwait(false);
        Check.True(messages.Count >= 3, "the mock seeds messages");

        // Pack a multi-selection the way the UI does.
        var packed = RecordPacker.Pack(messages.Take(3), AppKind.WeChat, await wechat.GetSelfAsync().ConfigureAwait(false), true);

        var qqSessions = await qq.GetSessionsAsync().ConfigureAwait(false);
        var target = qqSessions.First(s => s.IsGroup);

        var options = new ForwardOptions { IdentityMode = ForwardIdentityMode.InheritSelf };
        var result = await qq.SendPackedRecordAsync(packed, target, options).ConfigureAwait(false);

        Check.True(result.Ok, $"mock send must succeed: {result.Error}");
        Check.Equal(SendStrategy.Simulated, result.Strategy, "the mock never claims a real delivery");
        Check.Contains(result.Note, "未发送", "the note makes clear nothing left the app");
        Check.Contains(result.Note, target.DisplayName, "the note names the target");
    }

    // ------------------------------------------------------------------

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;

        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    private static string ReadJsonString(string json, string key)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json);
        return node?[key]?.GetValue<string>() ?? "";
    }
}
