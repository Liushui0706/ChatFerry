namespace ChatFerry.Core.Models;

/// <summary>A conversation (private chat or group) that a bridge can read from / send to.</summary>
public sealed class ChatSession
{
    /// <summary>
    /// The id the owning bridge understands: a <c>wxid_*</c> / <c>…@chatroom</c> for WeChat,
    /// or a QQ number / group number for QQ.
    /// </summary>
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public bool IsGroup { get; set; }

    public string AvatarUrl { get; set; } = "";

    /// <summary>Which messenger owns this session.</summary>
    public AppKind App { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    public string KindLabel => IsGroup ? "群聊" : "好友";

    public ChatSession Clone() => new()
    {
        Id = Id,
        Name = Name,
        IsGroup = IsGroup,
        AvatarUrl = AvatarUrl,
        App = App,
    };
}
