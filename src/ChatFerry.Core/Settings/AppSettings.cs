using ChatFerry.Core.Models;

namespace ChatFerry.Core.Settings;

/// <summary>Everything the user can configure, persisted as one JSON file.</summary>
public sealed class AppSettings
{
    // --- Startup -------------------------------------------------------

    /// <summary>Register the app in HKCU\...\Run so it starts with Windows.</summary>
    public bool AutoStart { get; set; }

    /// <summary>Launch straight to the tray instead of showing the window.</summary>
    public bool StartMinimized { get; set; } = true;

    /// <summary>Closing the window hides it to the tray rather than exiting.</summary>
    public bool MinimizeToTrayOnClose { get; set; } = true;

    // --- Bridges -------------------------------------------------------

    /// <summary>Base URL of the QQ OneBot 11 HTTP API (NapCat / LLOneBot).</summary>
    public string QQOneBotBaseUrl { get; set; } = "http://127.0.0.1:3000";

    /// <summary>OneBot access token; sent as <c>Authorization: Bearer &lt;token&gt;</c>.</summary>
    public string QQOneBotAccessToken { get; set; } = "";

    /// <summary>
    /// Base URL of the local WeChat HTTP shim (see <c>tools/wcferry_http_bridge.py</c>).
    /// 10089 rather than 10086 (the wcferry daemon) or 10087 (frequently taken locally).
    /// </summary>
    public string WeChatBridgeBaseUrl { get; set; } = "http://127.0.0.1:10089";

    /// <summary>Use the offline mock bridge instead of real clients (for trying the UI out).</summary>
    public bool UseMockBridge { get; set; }

    // --- Forwarding ----------------------------------------------------

    /// <summary>
    /// Default identity mode: <c>true</c> = the converted card inherits my target-app nickname and
    /// avatar, <c>false</c> = keep the original senders.
    /// </summary>
    public bool InheritSelfIdentity { get; set; } = true;

    /// <summary>Heading used when packing, empty means derive from the session type.</summary>
    public string ForwardTitle { get; set; } = "";

    /// <summary>How many messages to pull per session.</summary>
    public int MessageFetchLimit { get; set; } = 200;

    /// <summary>Ask for confirmation before sending to another app.</summary>
    public bool ConfirmBeforeSend { get; set; } = true;

    /// <summary>Bridge-side hint for the default target app.</summary>
    public AppKind DefaultTargetApp { get; set; } = AppKind.QQ;

    /// <summary>Clamps out-of-range values read from a hand-edited settings file.</summary>
    public void Normalize()
    {
        MessageFetchLimit = Math.Clamp(MessageFetchLimit, 10, 2000);

        if (string.IsNullOrWhiteSpace(QQOneBotBaseUrl))
        {
            QQOneBotBaseUrl = "http://127.0.0.1:3000";
        }

        if (string.IsNullOrWhiteSpace(WeChatBridgeBaseUrl))
        {
            WeChatBridgeBaseUrl = "http://127.0.0.1:10089";
        }

        QQOneBotBaseUrl = QQOneBotBaseUrl.Trim().TrimEnd('/');
        WeChatBridgeBaseUrl = WeChatBridgeBaseUrl.Trim().TrimEnd('/');
        QQOneBotAccessToken = QQOneBotAccessToken.Trim();
        ForwardTitle = (ForwardTitle ?? "").Trim();
    }

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}
