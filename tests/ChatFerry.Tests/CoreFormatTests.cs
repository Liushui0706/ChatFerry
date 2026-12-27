using System;
using System.Linq;
using ChatFerry.Core.Conversion;
using ChatFerry.Core.Models;
using ChatFerry.Core.Packing;
using ChatFerry.Core.QQ;
using ChatFerry.Core.WeChat;

namespace ChatFerry.Tests;

/// <summary>Tests for the two packed-record formats and the conversion between them.</summary>
internal static class CoreFormatTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("WeChat XML: build → parse round-trips text, names and times", WeChatRoundTrip);
        runner.Add("WeChat XML: CDATA terminator inside content survives", WeChatCdataTerminator);
        runner.Add("WeChat XML: parses a realistic payload with nested recordinfo", WeChatParseRealistic);
        runner.Add("WeChat XML: rejects a non-record appmsg", WeChatRejectsNonRecord);
        runner.Add("WeChat XML: falls back to the <content> block when recorditem is absent", WeChatLegacyContent);
        runner.Add("QQ nodes: build → parse round-trips", QQRoundTrip);
        runner.Add("QQ nodes: inherit-self uses my uin and nickname", QQInheritSelf);
        runner.Add("QQ nodes: preserve-original maps a wxid to a stable synthetic uin", QQPreserveOriginal);
        runner.Add("Convert: WeChat XML → QQ nodes keeps every message", WeChatToQQ);
        runner.Add("Convert: QQ nodes → WeChat XML keeps every message", QQToWeChat);
        runner.Add("Convert: ApplyIdentity rewrites every sender", ApplyIdentity);
        runner.Add("Convert: ToPlainText has header, lines and count", PlainText);
        runner.Add("Packer: orders chronologically and picks the right heading", PackerOrdering);
        runner.Add("Packer: summary is bounded", SummaryBound);
        runner.Add("ParseAny: dispatches on the payload's first character", ParseAnyDispatch);
        runner.Add("NormalizeUin: numeric ids pass through", NormalizeUinNumeric);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute)
        => new(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Local));

    private static SelfProfile WeChatSelf() => new()
    {
        App = AppKind.WeChat,
        UserId = "wxid_me",
        DisplayName = "我自己",
        AvatarUrl = "https://wx.qlogo.cn/me.png",
    };

    private static SelfProfile QQSelf() => new()
    {
        App = AppKind.QQ,
        UserId = "10086",
        DisplayName = "我的QQ",
        AvatarUrl = "https://q1.qlogo.cn/g?b=qq&nk=10086&s=640",
    };

    private static PackedRecord SampleRecord(AppKind source = AppKind.WeChat) => new()
    {
        Title = "产品讨论组",
        SourceApp = source,
        SourceSelf = source == AppKind.WeChat ? WeChatSelf() : QQSelf(),
        Items =
        {
            new ChatMessage
            {
                SenderId = "wxid_a",
                SenderName = "张三",
                Time = Local(2024, 5, 20, 9, 30),
                Kind = MessageKind.Text,
                Content = "大家下午三点开会",
            },
            new ChatMessage
            {
                SenderId = "wxid_b",
                SenderName = "李四",
                Time = Local(2024, 5, 20, 9, 35),
                Kind = MessageKind.Image,
                Content = "[图片]",
            },
            new ChatMessage
            {
                SenderId = "wxid_c",
                SenderName = "王五",
                Time = Local(2024, 5, 20, 9, 40),
                Kind = MessageKind.Text,
                Content = "收到",
            },
        },
    };

    private static PackedRecord WithSummary(PackedRecord record)
    {
        record.Summary = RecordSummary.Build(record.Items);
        return record;
    }

    // ------------------------------------------------------------------
    // WeChat
    // ------------------------------------------------------------------

    private static void WeChatRoundTrip()
    {
        var xml = WeChatMergeForwardXml.Build(WithSummary(SampleRecord()), "wxid_me");

        Check.Contains(xml, "<type>19</type>", "appmsg type must be 19");
        Check.Contains(xml, "<fromusername>wxid_me</fromusername>", "sender id must be the target account");
        Check.True(WeChatMergeForwardXml.TryParse(xml, out var parsed, out var error), $"must parse (error: {error})");

        Check.Equal("产品讨论组", parsed.Title, "title");
        Check.Equal(3, parsed.Items.Count, "item count");
        Check.Equal(AppKind.WeChat, parsed.SourceApp, "source app");

        Check.Equal("张三", parsed.Items[0].SenderName, "first sender");
        Check.Equal("大家下午三点开会", parsed.Items[0].Content, "first content");
        Check.Equal(MessageKind.Text, parsed.Items[0].Kind, "first kind");

        Check.Equal("李四", parsed.Items[1].SenderName, "second sender");
        Check.Equal(MessageKind.Image, parsed.Items[1].Kind, "second kind is image");
        Check.Equal("[图片]", parsed.Items[1].Content, "second content is the placeholder");

        Check.Equal(
            "2024-05-20 09:30:00",
            parsed.Items[0].Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            "send time round-trips as wall clock");
    }

    private static void WeChatCdataTerminator()
    {
        // "]]>" is the CDATA terminator and appears in real payloads wrapped inside <recorditem>.
        var record = new PackedRecord
        {
            Title = "CDATA 测试",
            Items =
            {
                new ChatMessage { SenderName = "张三", Content = "前]]>后", Kind = MessageKind.Text },
            },
        };

        var xml = WeChatMergeForwardXml.Build(WithSummary(record), "wxid_me");

        Check.True(WeChatMergeForwardXml.TryParse(xml, out var parsed, out var error), $"must parse (error: {error})");
        Check.Equal("前]]>后", parsed.Items[0].Content, "content containing ]]> must survive the round trip");
    }

    private static void WeChatParseRealistic()
    {
        // Shape as produced by WeChat itself, including the empty media slots of an image row.
        var xml = """
            <?xml version="1.0"?>
            <msg>
                <appmsg appid="" sdkver="0">
                    <title>群聊的聊天记录</title>
                    <des>张三: 你好\n李四: [图片]</des>
                    <action>viewapp</action>
                    <type>19</type>
                    <showtype>1</showtype>
                    <content>张三:\n你好\n李四:\n[图片]</content>
                    <url>https://support.weixin.qq.com/cgi-bin/mmsupport-bin/readtemplate?t=page/favorite_record__w_4&amp;from=</url>
                    <recorditem><![CDATA[<?xml version="1.0"?><recordinfo><info><title>群聊的聊天记录</title></info><datalist><dataitem datatype="1" dataid="" sourcename="张三" sourcetime="2024-05-20 09:30:00"><desc><![CDATA[你好]]></desc></dataitem><dataitem datatype="2" dataid="" sourcename="李四" sourcetime="2024-05-20 09:31:00"><fullmd5></fullmd5><aeskey></aeskey><desc><![CDATA[[图片]]]></desc></dataitem></datalist></recordinfo>]]></recorditem>
                </appmsg>
                <fromusername>wxid_sender</fromusername>
                <appinfo><version>1</version></appinfo>
            </msg>
            """;

        Check.True(WeChatMergeForwardXml.TryParse(xml, out var parsed, out var error), $"must parse (error: {error})");
        Check.Equal(2, parsed.Items.Count, "item count");
        Check.Equal("群聊的聊天记录", parsed.Title, "title from nested recordinfo");
        Check.Equal("wxid_sender", parsed.SourceSelf.UserId, "fromusername is captured");

        Check.Equal("张三", parsed.Items[0].SenderName, "item 0 sender");
        Check.Equal("你好", parsed.Items[0].Content, "item 0 content");
        Check.Equal(MessageKind.Text, parsed.Items[0].Kind, "item 0 kind");

        Check.Equal("李四", parsed.Items[1].SenderName, "item 1 sender");
        Check.Equal(MessageKind.Image, parsed.Items[1].Kind, "datatype 2 is an image");
        Check.Equal("[图片]", parsed.Items[1].Content, "item 1 content");
    }

    private static void WeChatRejectsNonRecord()
    {
        var xml = "<msg><appmsg><title>分享</title><type>5</type><url>https://example.com</url></appmsg></msg>";

        Check.False(WeChatMergeForwardXml.IsMergeForward(xml), "an appmsg type 5 link is not a chat record");
        Check.False(WeChatMergeForwardXml.TryParse(xml, out _, out var error), "must be rejected");
        Check.Contains(error, "5", "error should mention the actual type");
    }

    private static void WeChatLegacyContent()
    {
        var xml = """
            <msg><appmsg><title>聊天记录</title><type>19</type>
            <content>张三:
            第一条消息
            李四:
            第二条消息
            </content></appmsg></msg>
            """;

        Check.True(WeChatMergeForwardXml.TryParse(xml, out var parsed, out var error), $"must parse (error: {error})");
        Check.Equal(2, parsed.Items.Count, "two items recovered from the content block");
        Check.Equal("张三", parsed.Items[0].SenderName, "first sender");
        Check.Equal("第一条消息", parsed.Items[0].Content, "first content");
        Check.Equal("李四", parsed.Items[1].SenderName, "second sender");
    }

    // ------------------------------------------------------------------
    // QQ
    // ------------------------------------------------------------------

    private static void QQRoundTrip()
    {
        var record = WithSummary(SampleRecord(AppKind.QQ));
        var nodes = QQForwardNodes.Build(record, QQSelf(), inheritSelfIdentity: false);
        var json = QQForwardNodes.Serialize(nodes);

        Check.Contains(json, "\"type\":\"node\"", "nodes are OneBot node segments");

        Check.True(QQForwardNodes.TryParse(json, out var parsed, out var error), $"must parse (error: {error})");
        Check.Equal(3, parsed.Items.Count, "item count");
        Check.Equal("张三", parsed.Items[0].SenderName, "first sender name is preserved");
        Check.Equal("大家下午三点开会", parsed.Items[0].Content, "first content");
    }

    private static void QQInheritSelf()
    {
        var nodes = QQForwardNodes.Build(WithSummary(SampleRecord()), QQSelf(), inheritSelfIdentity: true);

        foreach (var node in nodes)
        {
            var data = node["data"]!;
            Check.Equal("我的QQ", data["name"]!.GetValue<string>(), "node name must be my QQ nickname");
            Check.Equal("10086", data["uin"]!.GetValue<string>(), "node uin must be my QQ number");

            // NapCat also reads the longer spellings; both must agree.
            Check.Equal("我的QQ", data["nickname"]!.GetValue<string>(), "nickname alias");
            Check.Equal("10086", data["user_id"]!.GetValue<string>(), "user_id alias");
        }
    }

    private static void QQPreserveOriginal()
    {
        var nodes = QQForwardNodes.Build(WithSummary(SampleRecord()), QQSelf(), inheritSelfIdentity: false);
        var uin = nodes[0]["data"]!["uin"]!.GetValue<string>();

        Check.Equal("张三", nodes[0]["data"]!["name"]!.GetValue<string>(), "original name stays");
        Check.True(uin.All(char.IsAsciiDigit), $"synthetic uin must be numeric, got {uin}");
        Check.NotEqual("10086", uin, "must not collide with my own uin");

        // Stability matters: the same wxid must map to the same uin on every run.
        var again = QQForwardNodes.Build(WithSummary(SampleRecord()), QQSelf(), inheritSelfIdentity: false);
        Check.Equal(uin, again[0]["data"]!["uin"]!.GetValue<string>(), "synthetic uin must be deterministic");
    }

    // ------------------------------------------------------------------
    // Cross-app conversion
    // ------------------------------------------------------------------

    private static void WeChatToQQ()
    {
        var xml = WeChatMergeForwardXml.Build(WithSummary(SampleRecord()), "wxid_me");
        Check.True(WeChatMergeForwardXml.TryParse(xml, out var wechatRecord, out var error), $"parse (error: {error})");

        // Cross-app hop: a WeChat record rendered as QQ nodes, inheriting my QQ identity.
        var options = new ForwardOptions { IdentityMode = ForwardIdentityMode.InheritSelf };
        var json = RecordConverter.SerializeNodes(RecordConverter.ToQQNodes(wechatRecord, QQSelf(), options));

        Check.True(QQForwardNodes.TryParse(json, out var asQQ, out var qqError), $"re-parse (error: {qqError})");
        Check.Equal(3, asQQ.Items.Count, "all three messages survive the hop");
        Check.Equal("大家下午三点开会", asQQ.Items[0].Content, "text survives");
        Check.Equal("[图片]", asQQ.Items[1].Content, "image placeholder survives");
        Check.Equal("收到", asQQ.Items[2].Content, "last text survives");

        // Because identity is inherited, every node is attributed to my QQ account.
        foreach (var item in asQQ.Items)
        {
            Check.Equal("我的QQ", item.SenderName, "sender must be rewritten to my QQ nickname");
            Check.Equal("10086", item.SenderId, "sender id must be my QQ number");
        }
    }

    private static void QQToWeChat()
    {
        var nodes = QQForwardNodes.Build(WithSummary(SampleRecord(AppKind.QQ)), QQSelf(), inheritSelfIdentity: false);
        var json = QQForwardNodes.Serialize(nodes);

        Check.True(QQForwardNodes.TryParse(json, out var qqRecord, out var error), $"parse (error: {error})");

        var options = new ForwardOptions { IdentityMode = ForwardIdentityMode.InheritSelf };
        var xml = RecordConverter.ToWeChatXml(qqRecord, WeChatSelf(), options);

        // Inheriting my WeChat identity must show up as the message-level sender.
        Check.Contains(xml, "<fromusername>wxid_me</fromusername>", "sender is my WeChat account");
        Check.True(WeChatMergeForwardXml.TryParse(xml, out var asWeChat, out var wxError), $"re-parse (error: {wxError})");

        Check.Equal(3, asWeChat.Items.Count, "all three messages survive the hop");
        Check.Equal("大家下午三点开会", asWeChat.Items[0].Content, "text survives");

        foreach (var item in asWeChat.Items)
        {
            Check.Equal("我自己", item.SenderName, "sender must be rewritten to my WeChat nickname");
        }
    }

    private static void ApplyIdentity()
    {
        var record = WithSummary(SampleRecord());
        var applied = RecordConverter.ApplyIdentity(record, QQSelf());

        Check.Equal("我的QQ", applied.SourceSelf.DisplayName, "record-level identity is the target account");
        Check.True(applied.Items.All(i => i.SenderId == "10086"), "every item id rewritten");
        Check.True(applied.Items.All(i => i.SenderName == "我的QQ"), "every item name rewritten");
        Check.True(applied.Items.All(i => i.AvatarUrl == QQSelf().AvatarUrl), "every item avatar rewritten");
        Check.Equal("张三", record.Items[0].SenderName, "the source record is not mutated");
    }

    private static void PlainText()
    {
        var text = RecordConverter.ToPlainText(WithSummary(SampleRecord()));

        Check.Contains(text, "[合并转发] 产品讨论组", "header carries the title");
        Check.Contains(text, "张三 (2024-05-20 09:30:00): 大家下午三点开会", "an item line");
        Check.Contains(text, "共 3 条", "footer carries the count");
    }

    // ------------------------------------------------------------------
    // Packer
    // ------------------------------------------------------------------

    private static void PackerOrdering()
    {
        // Deliberately out of order to prove the packer sorts.
        var items = new[]
        {
            new ChatMessage { SenderName = "B", Time = Local(2024, 5, 20, 10, 0), Content = "second" },
            new ChatMessage { SenderName = "A", Time = Local(2024, 5, 20, 9, 0), Content = "first" },
        };

        var groupRecord = RecordPacker.Pack(items, AppKind.WeChat, WeChatSelf(), isGroupChat: true);
        Check.Equal("first", groupRecord.Items[0].Content, "earliest message comes first");
        Check.Equal("second", groupRecord.Items[1].Content, "latest message comes last");
        Check.Equal(RecordPacker.DefaultGroupTitle, groupRecord.Title, "group heading");

        var privateRecord = RecordPacker.Pack(items, AppKind.WeChat, WeChatSelf(), isGroupChat: false);
        Check.Equal(RecordPacker.DefaultPrivateTitle, privateRecord.Title, "private heading");

        var custom = RecordPacker.Pack(items, AppKind.WeChat, WeChatSelf(), isGroupChat: true, title: "  自定义标题 ");
        Check.Equal("自定义标题", custom.Title, "explicit title wins and is trimmed");
    }

    private static void SummaryBound()
    {
        var items = Enumerable.Range(0, 20)
            .Select(i => new ChatMessage
            {
                SenderName = "张三",
                Content = new string('字', 40) + i,
                Time = Local(2024, 5, 20, 9, i),
            })
            .ToList();

        var summary = RecordSummary.Build(items);

        Check.True(summary.Length <= RecordSummary.MaxLength, $"summary must be bounded, was {summary.Length}");
        Check.Contains(summary, "共 20 条", "the overflow marker reports the true total");
        Check.False(summary.Contains("字字字字字字字字字字字字字字字字字字字字字字字字字字字字字字字字字字字字字字字字", StringComparison.Ordinal) &&
                    summary.Length > RecordSummary.MaxLength, "no unbounded growth");
    }

    private static void ParseAnyDispatch()
    {
        var xml = WeChatMergeForwardXml.Build(WithSummary(SampleRecord()), "wxid_me");
        Check.True(RecordConverter.TryParseAny(xml, out var fromXml, out var xmlError), $"XML branch (error: {xmlError})");
        Check.Equal(3, fromXml.Items.Count, "XML payload parsed");

        var json = QQForwardNodes.Serialize(QQForwardNodes.Build(WithSummary(SampleRecord()), QQSelf(), true));
        Check.True(RecordConverter.TryParseAny(json, out var fromJson, out var jsonError), $"JSON branch (error: {jsonError})");
        Check.Equal(3, fromJson.Items.Count, "JSON payload parsed");

        Check.False(RecordConverter.TryParseAny("plain text", out _, out _), "neither shape is rejected");
        Check.False(RecordConverter.TryParseAny(null, out _, out _), "null is rejected");
    }

    private static void NormalizeUinNumeric()
    {
        Check.Equal("123456", QQForwardNodes.NormalizeUin("123456"), "a QQ number passes through unchanged");
        Check.Equal("10086", QQForwardNodes.NormalizeUin(10086.ToString()), "numeric string");

        var synthetic = QQForwardNodes.NormalizeUin("wxid_zhangsan");
        Check.True(synthetic.All(char.IsAsciiDigit), $"synthetic id must be numeric, got {synthetic}");
        Check.True(synthetic.Length == 10, $"synthetic id should be 10 digits, got {synthetic}");
        Check.Equal(synthetic, QQForwardNodes.NormalizeUin("wxid_zhangsan"), "deterministic");
    }
}
