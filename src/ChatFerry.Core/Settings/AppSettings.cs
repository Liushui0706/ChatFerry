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

    // --- Bundled frameworks --------------------------------------------

    /// <summary>Launch the bundled NapCat / wcferry frameworks when the app starts.</summary>
    public bool AutoStartRuntimes { get; set; } = true;

    /// <summary>Start the WeChat side (wcferry injector + HTTP shim).</summary>
    public bool StartWeChatRuntime { get; set; } = true;

    /// <summary>Start NapCat so the QQ side becomes reachable.</summary>
    public bool StartNapCatRuntime { get; set; } = true;

    /// <summary>
    /// wcferry RPC port. wcferry also binds <c>port + 1</c> for its message stream, so pick a pair
    /// of free ports — 10086/10087 collide on machines where 10087 is already taken.
    /// </summary>
    public int WcfRpcPort { get; set; } = 10090;

    /// <summary>Override for QQNT's <c>QQ.exe</c>; empty means look it up in the registry.</summary>
    public string QqExecutablePath { get; set; } = "";

    /// <summary>QQ number for NapCat quick login; empty means log in by QR code.</summary>
    public string NapCatQuickLoginUin { get; set; } = "";

    /// <summary>Override for the Python interpreter; empty means use the one on <c>PATH</c>.</summary>
    public string PythonExecutablePath { get; set; } = "";

    /// <summary>
    /// The port the HTTP shim listens on, derived from <see cref="WeChatBridgeBaseUrl"/> so there is
    /// only one place to change it.
    /// </summary>
    public int ResolveBridgePort()
    {
        if (Uri.TryCreate(WeChatBridgeBaseUrl, UriKind.Absolute, out var uri) && uri.Port > 0)
        {
            return uri.Port;
        }

        return 10089;
    }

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
        WcfRpcPort = Math.Clamp(WcfRpcPort, 1024, 65534);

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
        QqExecutablePath = (QqExecutablePath ?? "").Trim();
        NapCatQuickLoginUin = (NapCatQuickLoginUin ?? "").Trim();
        PythonExecutablePath = (PythonExecutablePath ?? "").Trim();
    }

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}
