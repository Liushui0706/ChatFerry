using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatFerry.Core.Models;
using ChatFerry.Core.Packing;
using ChatFerry.Core.Serialization;

namespace ChatFerry.Core.QQ;

/// <summary>
/// Reads and writes QQ's merged-forward record in its OneBot 11 representation: an array of
/// <c>node</c> segments, as accepted by NapCat / LLOneBot's <c>send_group_forward_msg</c> and
/// <c>send_private_forward_msg</c> actions.
/// </summary>
/// <remarks>
/// Two identity modes are meaningful here. QQ resolves a node's avatar from its <c>uin</c>, so a
/// sender coming from WeChat (a <c>wxid_*</c> string) has no real QQ number. In
/// <see cref="ForwardIdentityMode.InheritSelf"/> mode every node is attributed to the logged-in QQ
/// account, so the whole card shows *my* QQ nickname and avatar. In
/// <see cref="ForwardIdentityMode.PreserveOriginal"/> mode the original names are kept and
/// non-numeric ids are mapped to a stable synthetic uin, which is stable across forwards but
/// visually anonymous — QQ has no avatar for it.
/// </remarks>
public static class QQForwardNodes
{
    /// <summary>Node segment <c>type</c> used by the OneBot 11 forward-message extensions.</summary>
    public const string NodeType = "node";

    // ---------------------------------------------------------------------
    // Build
    // ---------------------------------------------------------------------

    /// <summary>
    /// Builds the <c>messages</c> array for a OneBot forward-message action.
    /// </summary>
    /// <param name="record">The packed record.</param>
    /// <param name="self">The logged-in QQ account, used when inheriting identity.</param>
    /// <param name="inheritSelfIdentity">
    /// When true every node is attributed to <paramref name="self"/>; otherwise each node keeps its
    /// original sender.
    /// </param>
    public static List<JsonObject> Build(
        PackedRecord record,
        SelfProfile self,
        bool inheritSelfIdentity)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(self);

        var nodes = new List<JsonObject>(record.Items.Count);

        foreach (var item in record.Items)
        {
            string uin;
            string name;

            if (inheritSelfIdentity)
            {
                uin = NormalizeUin(self.UserId);
                name = self.EffectiveName();
            }
            else
            {
                uin = NormalizeUin(item.SenderId);
                name = item.DisplayName();
            }

            var data = new JsonObject
            {
                ["name"] = name,
                ["uin"] = uin,
                ["content"] = BuildContent(item),
            };

            // NapCat's newer schema also reads nickname/user_id. Emitting both spellings keeps the
            // node working on older and newer OneBot implementations at once.
            data["nickname"] = name;
            data["user_id"] = uin;

            nodes.Add(new JsonObject
            {
                ["type"] = NodeType,
                ["data"] = data,
            });
        }

        return nodes;
    }

    private static JsonArray BuildContent(ChatMessage item)
    {
        // A forwarded card carries text only for anything we synthesise: we have no QQ media id
        // for source-app media, so those become the same placeholder text the platforms print.
        var text = item.DisplayText();
        if (string.IsNullOrEmpty(text))
        {
            text = "[消息]";
        }

        return new JsonArray(new JsonObject
        {
            ["type"] = "text",
            ["data"] = new JsonObject { ["text"] = text },
        });
    }

    /// <summary>
    /// A QQ number for a node's <c>uin</c>. Numeric ids pass through; anything else (a WeChat
    /// <c>wxid_*</c>) is mapped to a deterministic 10-digit id so repeated forwards stay consistent.
    /// </summary>
    public static string NormalizeUin(string? senderId)
    {
        var id = (senderId ?? "").Trim();

        if (id.Length > 0 && id.All(char.IsAsciiDigit))
        {
            return id;
        }

        if (id.Length == 0)
        {
            id = "unknown";
        }

        // FNV-1a, 32-bit — stable across runs and processes, unlike string.GetHashCode().
        const uint offset = 2166136261;
        const uint prime = 16777619;
        var hash = offset;
        foreach (var b in Encoding.UTF8.GetBytes(id))
        {
            hash ^= b;
            hash *= prime;
        }

        var uin = 1_000_000_000L + (hash % 2_000_000_000L);
        return uin.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Serialises built nodes into a JSON array string.</summary>
    public static string Serialize(IReadOnlyList<JsonObject> nodes)
    {
        var array = new JsonArray();
        foreach (var node in nodes)
        {
            array.Add(node.DeepClone());
        }

        return array.ToJsonString(JsonDefaults.Compact);
    }

    // ---------------------------------------------------------------------
    // Parse
    // ---------------------------------------------------------------------

    /// <summary>
    /// Parses a JSON node array — or an object wrapping one under <c>messages</c> / <c>nodes</c> /
    /// <c>data</c> — back into a <see cref="PackedRecord"/>. Never throws.
    /// </summary>
    public static bool TryParse(string? json, out PackedRecord record, out string error)
    {
        record = new PackedRecord();
        error = "";

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "payload is empty";
            return false;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            error = $"not valid JSON: {ex.Message}";
            return false;
        }

        var array = FindNodeArray(node);
        if (array is null)
        {
            error = "no node array found";
            return false;
        }

        var result = new PackedRecord
        {
            SourceApp = AppKind.QQ,
            Title = "聊天记录",
        };

        foreach (var element in array)
        {
            if (element is not JsonObject obj)
            {
                continue;
            }

            var item = ParseNode(obj);
            if (item is not null)
            {
                result.Items.Add(item);
            }
        }

        if (result.Items.Count == 0)
        {
            error = "no forward nodes could be extracted";
            return false;
        }

        result.Summary = RecordSummary.Build(result.Items);
        record = result;
        return true;
    }

    private static JsonArray? FindNodeArray(JsonNode? node)
    {
        switch (node)
        {
            case JsonArray array:
                return array;

            case JsonObject obj:
                // Tolerate the common envelope shapes: a OneBot action response
                // ({ status, retcode, data: [...] }) or a hand-built { messages: [...] }.
                foreach (var key in new[] { "messages", "nodes", "data", "message" })
                {
                    if (obj.TryGetPropertyValue(key, out var child))
                    {
                        var found = FindNodeArray(child);
                        if (found is not null)
                        {
                            return found;
                        }
                    }
                }

                return null;

            default:
                return null;
        }
    }

    private static ChatMessage? ParseNode(JsonObject obj)
    {
        var type = obj["type"]?.GetValue<string>() ?? NodeType;
        if (!string.IsNullOrEmpty(type) && type != NodeType)
        {
            // A bare message segment rather than a node; treat it as one item anyway.
            return ParseSegmentAsMessage(obj);
        }

        var data = obj["data"] as JsonObject ?? obj;

        var name = (OneBotSegments.ReadString(data, "name") ?? OneBotSegments.ReadString(data, "nickname") ?? "");
        var uin = (OneBotSegments.ReadString(data, "uin") ?? OneBotSegments.ReadString(data, "user_id") ?? "");
        var time = OneBotSegments.ReadString(data, "time") ?? "";

        var contentNode = data["content"];
        var (kind, text) = OneBotSegments.ReadContent(contentNode);

        return new ChatMessage
        {
            SenderId = uin,
            SenderName = name,
            Time = OneBotSegments.ReadUnixTime(time),
            Kind = kind,
            Content = text,
            RawPayload = obj.ToJsonString(JsonDefaults.Compact),
        };
    }

    private static ChatMessage ParseSegmentAsMessage(JsonObject obj)
    {
        var (kind, text) = OneBotSegments.ReadContent(obj);
        return new ChatMessage
        {
            Kind = kind,
            Content = text,
            RawPayload = obj.ToJsonString(JsonDefaults.Compact),
        };
    }
}
