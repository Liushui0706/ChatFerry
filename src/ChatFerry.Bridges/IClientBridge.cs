using ChatFerry.Core.Models;

namespace ChatFerry.Bridges;

/// <summary>What a bridge can actually do — drives the strategy the app picks.</summary>
/// <param name="CanListSessions">Can enumerate conversations.</param>
/// <param name="CanReadMessages">Can return a conversation's message history.</param>
/// <param name="CanSendText">Can deliver a plain text message.</param>
/// <param name="CanSendMergeForward">Can deliver a real merged-forward card.</param>
/// <param name="CanSendFile">Can deliver a file attachment.</param>
public sealed record BridgeCapabilities(
    bool CanListSessions,
    bool CanReadMessages,
    bool CanSendText,
    bool CanSendMergeForward,
    bool CanSendFile)
{
    public static BridgeCapabilities None { get; } = new(false, false, false, false, false);

    public static BridgeCapabilities Full { get; } = new(true, true, true, true, true);
}

/// <summary>Result of a connectivity probe, shown in the UI.</summary>
public sealed record BridgeStatus(bool Online, string Detail, string Endpoint)
{
    public static BridgeStatus Ready(string endpoint, string detail) => new(true, detail, endpoint);

    public static BridgeStatus Offline(string endpoint, string detail) => new(false, detail, endpoint);
}

/// <summary>
/// One messenger client, adapted to the app's needs. Every implementation is
/// <see cref="AppKind"/>-specific and never throws for a recoverable failure — it returns a
/// <see cref="SendResult"/> or an empty list and records the reason in <see cref="LastError"/>.
/// </summary>
public interface IClientBridge
{
    /// <summary>Which messenger this bridge drives.</summary>
    AppKind App { get; }

    /// <summary>Short label for the UI, e.g. "QQ (OneBot 11)".</summary>
    string DisplayName { get; }

    /// <summary>Where the bridge is pointed, for display and troubleshooting.</summary>
    string Endpoint { get; }

    BridgeCapabilities Capabilities { get; }

    /// <summary>The last recoverable error, empty when the last call succeeded.</summary>
    string LastError { get; }

    /// <summary>Checks whether the client is reachable and logged in.</summary>
    Task<BridgeStatus> ProbeAsync(CancellationToken ct = default);

    /// <summary>The logged-in account — the identity a forwarded record inherits.</summary>
    Task<SelfProfile> GetSelfAsync(CancellationToken ct = default);

    /// <summary>Enumerates conversations, groups first.</summary>
    Task<IReadOnlyList<ChatSession>> GetSessionsAsync(CancellationToken ct = default);

    /// <summary>Reads recent messages of one conversation, oldest first.</summary>
    Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(ChatSession session, int limit, CancellationToken ct = default);

    /// <summary>
    /// Sends a packed record into <paramref name="target"/>, converting it to this app's format and
    /// applying <paramref name="options"/> (identity inheritance, title override).
    /// </summary>
    Task<SendResult> SendPackedRecordAsync(
        PackedRecord record,
        ChatSession target,
        ForwardOptions options,
        CancellationToken ct = default);

    /// <summary>Sends plain text, used by the fallback path and for quick replies.</summary>
    Task<SendResult> SendTextAsync(ChatSession target, string text, CancellationToken ct = default);
}
