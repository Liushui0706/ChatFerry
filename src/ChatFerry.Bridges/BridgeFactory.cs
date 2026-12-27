using ChatFerry.Core.Models;
using ChatFerry.Core.Settings;

namespace ChatFerry.Bridges;

/// <summary>Creates the right bridge for each messenger from the current settings.</summary>
public static class BridgeFactory
{
    /// <summary>Builds the bridge for <paramref name="app"/>.</summary>
    /// <param name="app">Which messenger.</param>
    /// <param name="settings">Current settings (endpoints, token, mock flag).</param>
    /// <param name="httpClient">Optional shared client, used by tests.</param>
    public static IClientBridge Create(AppKind app, AppSettings settings, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.UseMockBridge)
        {
            return new MockBridge(app);
        }

        return app switch
        {
            AppKind.QQ => new OneBot11Bridge(settings.QQOneBotBaseUrl, settings.QQOneBotAccessToken, httpClient),
            AppKind.WeChat => new WeChatHttpBridge(settings.WeChatBridgeBaseUrl, httpClient),
            _ => new MockBridge(app),
        };
    }

    /// <summary>Builds both bridges, keyed by app.</summary>
    public static IReadOnlyDictionary<AppKind, IClientBridge> CreateAll(
        AppSettings settings,
        HttpClient? httpClient = null)
    {
        return new Dictionary<AppKind, IClientBridge>
        {
            [AppKind.WeChat] = Create(AppKind.WeChat, settings, httpClient),
            [AppKind.QQ] = Create(AppKind.QQ, settings, httpClient),
        };
    }
}
