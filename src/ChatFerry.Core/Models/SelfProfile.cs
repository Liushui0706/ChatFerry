namespace ChatFerry.Core.Models;

/// <summary>The logged-in account of one messenger: this is the identity a forwarded record inherits.</summary>
public sealed class SelfProfile
{
    /// <summary><c>wxid_*</c> for WeChat, the QQ number for QQ.</summary>
    public string UserId { get; set; } = "";

    /// <summary>Nickname shown on the forwarded record card.</summary>
    public string DisplayName { get; set; } = "";

    public string AvatarUrl { get; set; } = "";

    public AppKind App { get; set; }

    public string EffectiveName()
    {
        if (!string.IsNullOrWhiteSpace(DisplayName))
        {
            return DisplayName;
        }

        return string.IsNullOrWhiteSpace(UserId) ? "我" : UserId;
    }

    public SelfProfile Clone() => new()
    {
        UserId = UserId,
        DisplayName = DisplayName,
        AvatarUrl = AvatarUrl,
        App = App,
    };
}
