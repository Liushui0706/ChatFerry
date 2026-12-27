using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ChatFerry.Core.Models;
using ChatFerry.Core.Packing;

namespace ChatFerry.Core.WeChat;

/// <summary>
/// Reads and writes WeChat's "merged forward" record — the <c>&lt;appmsg&gt;</c> payload whose
/// <c>&lt;type&gt;</c> is 19. The item list lives in a <c>&lt;recorditem&gt;</c> CDATA block that
/// holds a second, nested XML document (<c>&lt;recordinfo&gt;</c>).
/// </summary>
/// <remarks>
/// What is faithful and what is not:
/// <list type="bullet">
/// <item>Item text, sender name and send time round-trip losslessly.</item>
/// <item>Media items (image/voice/video/file) cannot be re-materialised: a card is a *reference*
/// list, and the CDN urls / aes keys of the source media are not reproducible. Those items
/// therefore become placeholder rows (<c>[图片]</c>, <c>[语音] 3秒</c>, …). This is inherent to the
/// format, not a bug — a merged record never carries the media bytes themselves.</item>
/// </list>
/// </remarks>
public static class WeChatMergeForwardXml
{
    /// <summary>Successor to <c>appmsg</c> <c>type</c> for a chat-record card.</summary>
    public const int AppMsgTypeRecord = 19;

    private const string RecordUrlTemplate =
        "https://support.weixin.qq.com/cgi-bin/mmsupport-bin/readtemplate?t=page/favorite_record__w_4&from=";

    private const string RecordLowUrlTemplate =
        "https://support.weixin.qq.com/cgi-bin/mmsupport-bin/readtemplate?t=page/favorite_record__w_4";

    private const string SourceTimeFormat = "yyyy-MM-dd HH:mm:ss";

    /// <summary>
    /// <c>dataitem/@datatype</c> values observed in the wild. The enumeration is a heuristic and
    /// every unmapped value degrades to <see cref="MessageKind.Text"/>.
    /// </summary>
    private static readonly Dictionary<int, MessageKind> DataTypeMap = new()
    {
        [1] = MessageKind.Text,
        [2] = MessageKind.Image,
        [3] = MessageKind.Video,
        [4] = MessageKind.Forward,
        [5] = MessageKind.File,
        [6] = MessageKind.Voice,
        [7] = MessageKind.Emoji,
        [8] = MessageKind.System,
    };

    private static readonly Dictionary<MessageKind, int> ReverseDataTypeMap = new()
    {
        [MessageKind.Text] = 1,
        [MessageKind.Image] = 2,
        [MessageKind.Video] = 3,
        [MessageKind.Forward] = 4,
        [MessageKind.File] = 5,
        [MessageKind.Voice] = 6,
        [MessageKind.Emoji] = 7,
        [MessageKind.System] = 8,
    };

    // ---------------------------------------------------------------------
    // Build
    // ---------------------------------------------------------------------

    /// <summary>
    /// Renders <paramref name="record"/> into a complete <c>&lt;msg&gt;</c> document ready to be
    /// handed to a bridge. <paramref name="fromUsername"/> is the *target* account's own id, which
    /// is what makes the card inherit my nickname and avatar.
    /// </summary>
    public static string Build(PackedRecord record, string fromUsername)
    {
        ArgumentNullException.ThrowIfNull(record);

        var title = string.IsNullOrWhiteSpace(record.Title) ? "聊天记录" : record.Title;
        var summary = string.IsNullOrWhiteSpace(record.Summary)
            ? RecordSummary.Build(record.Items)
            : record.Summary;

        var contentText = BuildContentText(record.Items);

        var appmsg = new XElement("appmsg",
            new XAttribute("appid", ""),
            new XAttribute("sdkver", "0"),
            new XElement("title", title),
            new XElement("des", summary),
            new XElement("action", "viewapp"),
            new XElement("type", AppMsgTypeRecord),
            new XElement("showtype", 1),
            new XElement("content", contentText),
            new XElement("contentattr", 0),
            new XElement("url", RecordUrlTemplate),
            new XElement("lowurl", RecordLowUrlTemplate),
            new XElement("dataurl", ""),
            new XElement("lowdataurl", ""),
            // The nested record document. XCData emits <![CDATA[ … ]]> and, crucially,
            // splits the terminator if the payload itself contains "]]>".
            new XElement("recorditem", new XCData(BuildRecordInfo(record))),
            new XElement("extinfo", ""),
            new XElement("sourceusername", ""),
            new XElement("sourcedisplayname", ""),
            new XElement("thumburl", ""),
            new XElement("md5", ""),
            new XElement("statextstr", ""));

        var msg = new XElement("msg",
            appmsg,
            new XElement("fromusername", fromUsername ?? ""),
            new XElement("appinfo", new XElement("version", 1)));

        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), msg);
        return SerializeDocument(doc);
    }

    /// <summary>Renders only the nested <c>&lt;recordinfo&gt;</c> document that goes inside the CDATA.</summary>
    public static string BuildRecordInfo(PackedRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var title = string.IsNullOrWhiteSpace(record.Title) ? "聊天记录" : record.Title;

        var datalist = new XElement("datalist");
        foreach (var item in record.Items)
        {
            datalist.Add(BuildDataItem(item));
        }

        var recordinfo = new XElement("recordinfo",
            new XElement("info", new XElement("title", title)),
            datalist);

        var doc = new XDocument(new XDeclaration("1.0", null, null), recordinfo);
        return SerializeDocument(doc);
    }

    private static XElement BuildDataItem(ChatMessage item)
    {
        var dataType = ReverseDataTypeMap.TryGetValue(item.Kind, out var mapped) ? mapped : 1;

        var dataitem = new XElement("dataitem",
            new XAttribute("datatype", dataType),
            new XAttribute("dataid", ""),
            new XAttribute("sourcename", item.DisplayName()),
            new XAttribute("sourcetime", FormatSourceTime(item.Time)));

        // A card item only ever carries a *description*; media references cannot be invented,
        // so image/emoji rows keep the shape the client expects but with empty media ids.
        if (item.Kind is MessageKind.Image or MessageKind.Emoji)
        {
            dataitem.Add(
                new XElement("fullmd5", ""),
                new XElement("thumbfullmd5", ""),
                new XElement("srcmsgid", ""),
                new XElement("cdndataurl", ""),
                new XElement("cdndatakey", ""),
                new XElement("cdnthumburl", ""),
                new XElement("cdnthumbkey", ""),
                new XElement("aeskey", ""),
                new XElement("cdnbigimgsize", 0));
        }

        dataitem.Add(new XElement("desc", new XCData(item.DisplayText())));
        return dataitem;
    }

    /// <summary>The flattened <c>&lt;content&gt;</c> body: <c>name:\n&lt;text&gt;\n</c> per item.</summary>
    private static string BuildContentText(IReadOnlyList<ChatMessage> items)
    {
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            sb.Append(item.DisplayName()).Append(":\n").Append(item.DisplayText()).Append('\n');
        }

        return sb.ToString();
    }

    private static string FormatSourceTime(DateTimeOffset time)
    {
        var local = time == default ? DateTimeOffset.Now : time.ToLocalTime();
        return local.ToString(SourceTimeFormat, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Serialises with a *pure* XML declaration. <see cref="XDocument.ToString()"/> would append an
    /// encoding attribute (or drop it) depending on the writer, and WeChat is picky about this header.
    /// </summary>
    private static string SerializeDocument(XDocument doc)
    {
        var sb = new StringBuilder();
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = doc.Declaration is null,
            Indent = false,
            NewLineHandling = NewLineHandling.None,
            ConformanceLevel = ConformanceLevel.Document,
        };

        using (var writer = XmlWriter.Create(sb, settings))
        {
            doc.Save(writer);
        }

        return sb.ToString();
    }

    // ---------------------------------------------------------------------
    // Parse
    // ---------------------------------------------------------------------

    /// <summary>True when the payload looks like a merged-forward record card.</summary>
    public static bool IsMergeForward(string? xml)
    {
        return TryParse(xml, out _, out _);
    }

    /// <summary>
    /// Parses a <c>&lt;msg&gt;</c> / <c>&lt;appmsg&gt;</c> merge-forward payload, or a bare
    /// <c>&lt;recordinfo&gt;</c> document. Never throws.
    /// </summary>
    public static bool TryParse(string? xml, out PackedRecord record, out string error)
    {
        record = new PackedRecord();
        error = "";

        if (string.IsNullOrWhiteSpace(xml))
        {
            error = "payload is empty";
            return false;
        }

        // Some bridges hand back the payload with a trailing NUL or control characters.
        var payload = SanitizePayload(xml);

        if (TryParseStrict(payload, out record, out var strictError))
        {
            return true;
        }

        // Real WeChat payloads wrap <recordinfo> in <recorditem>'s CDATA section, and that inner
        // document contains CDATA sections of its own. The inner "]]>" therefore closes the *outer*
        // section early, which makes the payload not well-formed XML. Fall back to pulling the
        // pieces out textually rather than rejecting a payload the client itself produced.
        if (TryParseLenient(payload, out record, out var lenientError))
        {
            return true;
        }

        error = string.IsNullOrEmpty(lenientError) ? strictError : $"{strictError}；{lenientError}";
        record = new PackedRecord();
        return false;
    }

    /// <summary>Parses a well-formed payload through the XML DOM.</summary>
    private static bool TryParseStrict(string payload, out PackedRecord record, out string error)
    {
        record = new PackedRecord();
        error = "";

        XDocument doc;
        try
        {
            doc = XDocument.Parse(payload, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            error = $"not valid XML: {ex.Message}";
            return false;
        }

        var root = doc.Root;
        if (root is null)
        {
            error = "XML has no root element";
            return false;
        }

        var appmsg = root.Name.LocalName switch
        {
            "appmsg" => root,
            "msg" => root.Element("appmsg"),
            _ => null,
        };

        // A bare <recordinfo> document is also accepted.
        var recordinfoElement = root.Name.LocalName == "recordinfo"
            ? root
            : ExtractRecordInfoElement(appmsg);

        if (recordinfoElement is null && appmsg is null)
        {
            error = "no <appmsg> or <recordinfo> element found";
            return false;
        }

        var result = new PackedRecord
        {
            SourceApp = AppKind.WeChat,
        };

        if (appmsg is not null)
        {
            // <type>19</type> is the canonical marker; a missing type is tolerated when a
            // recorditem is present, because some relayed payloads drop the field.
            var typeText = appmsg.Element("type")?.Value?.Trim();
            if (int.TryParse(typeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var type) &&
                type != AppMsgTypeRecord &&
                recordinfoElement is null)
            {
                error = $"appmsg type is {type}, not a chat-record card ({AppMsgTypeRecord})";
                return false;
            }

            var fromUser = root.Name.LocalName == "msg" ? root.Element("fromusername")?.Value : null;
            if (!string.IsNullOrWhiteSpace(fromUser))
            {
                result.SourceSelf = new SelfProfile { UserId = fromUser.Trim(), App = AppKind.WeChat };
            }

            result.Title = appmsg.Element("title")?.Value?.Trim() ?? "";
            result.Summary = appmsg.Element("des")?.Value?.Trim() ?? "";
        }

        if (recordinfoElement is not null)
        {
            var title = recordinfoElement.Element("info")?.Element("title")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(title))
            {
                result.Title = title;
            }

            var datalist = recordinfoElement.Element("datalist");
            if (datalist is not null)
            {
                foreach (var dataitem in datalist.Elements("dataitem"))
                {
                    result.Items.Add(ParseDataItem(dataitem));
                }
            }
        }

        // Fallback: an old-style payload may only carry the <content> text block.
        if (result.Items.Count == 0 && appmsg is not null)
        {
            var contentText = appmsg.Element("content")?.Value ?? "";
            result.Items.AddRange(ParseContentBlock(contentText));
        }

        if (result.Items.Count == 0)
        {
            error = "no record items could be extracted";
            return false;
        }

        if (string.IsNullOrWhiteSpace(result.Title))
        {
            result.Title = "聊天记录";
        }

        if (string.IsNullOrWhiteSpace(result.Summary))
        {
            result.Summary = RecordSummary.Build(result.Items);
        }

        record = result;
        return true;
    }

    /// <summary>
    /// Parses the shape WeChat actually emits, where the nested <c>&lt;recordinfo&gt;</c> CDATA
    /// breaks the outer CDATA section and the document is not valid XML.
    /// </summary>
    private static bool TryParseLenient(string payload, out PackedRecord record, out string error)
    {
        record = new PackedRecord();
        error = "";

        var recordItemInner = ExtractElementText(payload, "recorditem");
        if (recordItemInner is null)
        {
            error = "no <recorditem> element found";
            return false;
        }

        var innerXml = StripCdataMarkers(recordItemInner);

        XElement? recordinfo;
        try
        {
            recordinfo = XDocument.Parse(innerXml, LoadOptions.None).Root;
        }
        catch (XmlException ex)
        {
            error = $"recorditem is still unparseable after unwrapping CDATA: {ex.Message}";
            return false;
        }

        if (recordinfo is null)
        {
            error = "recorditem has no root element";
            return false;
        }

        var result = new PackedRecord
        {
            SourceApp = AppKind.WeChat,
            Title = ExtractElementText(payload, "title")?.Trim() ?? "",
            Summary = ExtractElementText(payload, "des")?.Trim() ?? "",
        };

        var fromUser = ExtractElementText(payload, "fromusername")?.Trim();
        if (!string.IsNullOrWhiteSpace(fromUser))
        {
            result.SourceSelf = new SelfProfile { UserId = fromUser!, App = AppKind.WeChat };
        }

        var title = recordinfo.Element("info")?.Element("title")?.Value?.Trim();
        if (!string.IsNullOrWhiteSpace(title))
        {
            result.Title = title;
        }

        var datalist = recordinfo.Element("datalist");
        if (datalist is not null)
        {
            foreach (var dataitem in datalist.Elements("dataitem"))
            {
                result.Items.Add(ParseDataItem(dataitem));
            }
        }

        if (result.Items.Count == 0)
        {
            var contentText = ExtractElementText(payload, "content") ?? "";
            result.Items.AddRange(ParseContentBlock(contentText));
        }

        if (result.Items.Count == 0)
        {
            error = "no record items could be extracted";
            return false;
        }

        if (string.IsNullOrWhiteSpace(result.Title))
        {
            result.Title = "聊天记录";
        }

        if (string.IsNullOrWhiteSpace(result.Summary))
        {
            result.Summary = RecordSummary.Build(result.Items);
        }

        record = result;
        return true;
    }

    /// <summary>
    /// Returns the raw text between <c>&lt;name&gt;</c> and <c>&lt;/name&gt;</c>, tolerating
    /// attributes on the opening tag. Returns <c>null</c> when the element is absent.
    /// </summary>
    private static string? ExtractElementText(string xml, string elementName)
    {
        var open = "<" + elementName + ">";
        var start = xml.IndexOf(open, StringComparison.Ordinal);

        if (start >= 0)
        {
            var bodyStart = start + open.Length;
            var end = xml.IndexOf("</" + elementName + ">", bodyStart, StringComparison.Ordinal);
            return end < 0 ? null : xml[bodyStart..end];
        }

        // <name attr="...">
        var openPrefix = "<" + elementName + " ";
        var attributed = xml.IndexOf(openPrefix, StringComparison.Ordinal);
        if (attributed < 0)
        {
            return null;
        }

        var gt = xml.IndexOf('>', attributed);
        if (gt < 0)
        {
            return null;
        }

        var close = xml.IndexOf("</" + elementName + ">", gt, StringComparison.Ordinal);
        return close < 0 ? null : xml[(gt + 1)..close];
    }

    /// <summary>
    /// Strips CDATA section markers so enclosed XML can be parsed normally. Best-effort by nature:
    /// the lenient path only runs on payloads that are already not well-formed.
    /// </summary>
    private static string StripCdataMarkers(string text)
    {
        return text.Replace("<![CDATA[", "", StringComparison.Ordinal)
                   .Replace("]]>", "", StringComparison.Ordinal);
    }

    private static string SanitizePayload(string xml)
    {
        var trimmed = xml.Trim();
        var nul = trimmed.IndexOf('\0');
        if (nul >= 0)
        {
            trimmed = trimmed[..nul];
        }

        return trimmed;
    }

    /// <summary>
    /// Pulls the nested <c>&lt;recordinfo&gt;</c> out of a <c>&lt;recorditem&gt;</c>. The nested
    /// document is normally wrapped in one CDATA section but real payloads sometimes split it
    /// across several, so every text/CDATA child is concatenated.
    /// </summary>
    private static XElement? ExtractRecordInfoElement(XElement? appmsg)
    {
        var recorditem = appmsg?.Element("recorditem");
        if (recorditem is null)
        {
            return null;
        }

        if (recorditem.HasElements)
        {
            var inline = recorditem.Element("recordinfo");
            if (inline is not null)
            {
                return inline;
            }
        }

        var inner = string.Concat(recorditem.Nodes().OfType<XText>().Select(t => t.Value)).Trim();
        if (inner.Length == 0)
        {
            return null;
        }

        try
        {
            return XDocument.Parse(inner, LoadOptions.None).Root;
        }
        catch (XmlException)
        {
            // A truncated or double-escaped recorditem is not fatal: the caller still has <des>
            // and <content> to fall back on.
            return null;
        }
    }

    private static ChatMessage ParseDataItem(XElement dataitem)
    {
        var dataTypeText = dataitem.Attribute("datatype")?.Value?.Trim();
        var kind = MessageKind.Text;
        if (int.TryParse(dataTypeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dataType) &&
            DataTypeMap.TryGetValue(dataType, out var mapped))
        {
            kind = mapped;
        }

        var sourceName = dataitem.Attribute("sourcename")?.Value ?? "";
        var sourceTime = dataitem.Attribute("sourcetime")?.Value ?? "";

        var desc = dataitem.Element("desc")?.Value ?? "";

        // A media row's <desc> may itself be a nested <msg> document; keep the raw form but show
        // the placeholder so the UI has something readable.
        var content = desc;

        if (kind is MessageKind.Image or MessageKind.Emoji && LooksLikeXml(desc))
        {
            content = "";
        }

        return new ChatMessage
        {
            SenderId = dataitem.Attribute("dataid")?.Value ?? "",
            SenderName = sourceName.Trim(),
            Time = ParseSourceTime(sourceTime),
            Kind = kind,
            Content = content,
            RawPayload = dataitem.ToString(SaveOptions.DisableFormatting),
        };
    }

    private static bool LooksLikeXml(string text)
    {
        var t = text.TrimStart();
        return t.StartsWith('<') && t.EndsWith('>');
    }

    public static DateTimeOffset ParseSourceTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return default;
        }

        var t = text.Trim();

        if (DateTimeOffset.TryParseExact(
                t,
                new[] { SourceTimeFormat, "yyyy-MM-dd HH:mm", "yyyy/MM/dd HH:mm:ss" },
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out var exact))
        {
            return exact;
        }

        if (DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var loose))
        {
            return loose;
        }

        return default;
    }

    /// <summary>
    /// Splits a legacy <c>&lt;content&gt;</c> block ("张三:\ntext\n李四:\ntext") into items. Lines that
    /// end with ':' open a new item; everything else appends to the current item's body.
    /// </summary>
    private static IEnumerable<ChatMessage> ParseContentBlock(string contentText)
    {
        if (string.IsNullOrWhiteSpace(contentText))
        {
            yield break;
        }

        string? currentName = null;
        var body = new StringBuilder();

        foreach (var rawLine in contentText.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine;
            if (line.EndsWith(':') || line.EndsWith('：'))
            {
                if (currentName is not null || body.Length > 0)
                {
                    yield return new ChatMessage
                    {
                        SenderName = currentName ?? "",
                        Content = body.ToString().TrimEnd('\n'),
                        Kind = MessageKind.Text,
                    };
                }

                currentName = line[..^1].Trim();
                body.Clear();
                continue;
            }

            if (line.Length == 0 && currentName is null)
            {
                continue;
            }

            body.Append(line).Append('\n');
        }

        if (currentName is not null || body.Length > 0)
        {
            yield return new ChatMessage
            {
                SenderName = currentName ?? "",
                Content = body.ToString().TrimEnd('\n'),
                Kind = MessageKind.Text,
            };
        }
    }
}
