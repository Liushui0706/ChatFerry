namespace ChatFerry.Core.Models;

/// <summary>Who the forwarded card is attributed to once it lands in the target app.</summary>
public enum ForwardIdentityMode
{
    /// <summary>
    /// The record inherits the *target* app's logged-in account: the card shows my QQ
    /// nickname + QQ avatar (or my WeChat nickname + avatar), not the original sender.
    /// </summary>
    InheritSelf = 0,

    /// <summary>Every item keeps the original sender name / avatar from the source app.</summary>
    PreserveOriginal = 1,
}

/// <summary>Per-send knobs handed to a bridge.</summary>
public sealed class ForwardOptions
{
    public ForwardIdentityMode IdentityMode { get; set; } = ForwardIdentityMode.InheritSelf;

    /// <summary>Card heading override; <c>null</c> keeps <see cref="PackedRecord.Title"/>.</summary>
    public string? TitleOverride { get; set; }

    public bool InheritSelfIdentity => IdentityMode == ForwardIdentityMode.InheritSelf;

    public ForwardOptions Clone() => new()
    {
        IdentityMode = IdentityMode,
        TitleOverride = TitleOverride,
    };
}

/// <summary>How a bridge actually delivered the record — decided by its capabilities.</summary>
public enum SendStrategy
{
    /// <summary>A real merged-forward card (WeChat appmsg type 19 / QQ multimsg).</summary>
    MergeForwardCard,

    /// <summary>Formatted plain text, used when the bridge cannot emit a card.</summary>
    TextFallback,

    /// <summary>Written to a file and sent as an attachment.</summary>
    FileFallback,

    /// <summary>Nothing left the app (dry run / mock).</summary>
    Simulated,
}

public sealed class SendResult
{
    public bool Ok { get; set; }

    public SendStrategy Strategy { get; set; } = SendStrategy.Simulated;

    /// <summary>Bridge-side message id, empty when the bridge does not return one.</summary>
    public string MessageId { get; set; } = "";

    public string Error { get; set; } = "";

    /// <summary>Human-readable note explaining any degradation, shown in the UI.</summary>
    public string Note { get; set; } = "";

    public static SendResult Success(SendStrategy strategy, string messageId = "", string note = "") => new()
    {
        Ok = true,
        Strategy = strategy,
        MessageId = messageId,
        Note = note,
    };

    public static SendResult Failure(string error) => new() { Ok = false, Error = error };
}
