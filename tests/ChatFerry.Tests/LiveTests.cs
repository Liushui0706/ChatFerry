using System;
using System.Threading.Tasks;
using ChatFerry.Bridges;

namespace ChatFerry.Tests;

/// <summary>
/// Integration checks that need a real service listening. They are registered only when the test
/// runner is started with <c>--live</c>, so an ordinary run stays hermetic.
/// </summary>
internal static class LiveTests
{
    /// <summary>Default shim address; override with CHATFERRY_LIVE_URL.</summary>
    private static string BaseUrl =>
        Environment.GetEnvironmentVariable("CHATFERRY_LIVE_URL") ?? "http://127.0.0.1:10089";

    public static void Register(TestRunner runner)
    {
        runner.Add("LIVE: the WeChat shim answers /health in the shape the bridge parses", ShimplHealth);
        runner.Add("LIVE: the shim's error envelope is understood, not treated as a transport failure", ShimErrorEnvelope);
    }

    /// <summary>
    /// A healthy shim always answers with <c>ok</c>. Whether wcferry is installed on this machine is
    /// irrelevant here — what matters is that the bridge parsed the response instead of failing to
    /// reach it, which is what proves the two sides agree on the contract.
    /// </summary>
    private static async Task ShimplHealth()
    {
        var bridge = new WeChatHttpBridge(BaseUrl);

        var status = await bridge.ProbeAsync().ConfigureAwait(false);

        Check.Equal(BaseUrl, status.Endpoint, "the bridge reports the endpoint it probed");
        Check.True(status.Detail.Length > 0, "a detail message always comes back");

        // A transport failure would produce one of these; their absence means we really talked to it.
        Check.NotContains(status.Detail, "无法连接", $"must reach the shim at {BaseUrl}");
        Check.NotContains(status.Detail, "请求超时", $"the shim must answer in time at {BaseUrl}");
        Check.NotContains(status.Detail, "返回内容不是 JSON", "the shim's response must be valid JSON");

        // The parsed outcome must be one of the two documented states.
        var looksInstalled = status.Online || status.Detail.Contains("未登录", StringComparison.Ordinal);
        var looksMissing = status.Detail.Contains("wcferry", StringComparison.Ordinal);

        Check.True(
            looksInstalled || looksMissing,
            $"unexpected probe detail (contract drift?): {status.Detail}");
    }

    /// <summary>
    /// With wcferry absent the shim answers HTTP 200 with <c>ok:false</c>. The bridge must surface
    /// that as an ordinary failure with the shim's own message, not as a connection problem.
    /// </summary>
    private static async Task ShimErrorEnvelope()
    {
        var bridge = new WeChatHttpBridge(BaseUrl);

        var sessions = await bridge.GetSessionsAsync().ConfigureAwait(false);

        // Either wcferry is missing (ok:false + error) or it is present and we got real sessions.
        // Both are valid; what must never happen is a transport-level error.
        Check.NotContains(bridge.LastError, "无法连接", $"must reach the shim at {BaseUrl}");
        Check.NotContains(bridge.LastError, "HTTP ", "the shim answers 200 with an ok flag, not an HTTP error");

        if (sessions.Count == 0)
        {
            Check.True(
                bridge.LastError.Length > 0,
                "an empty result must carry the reason it was empty");
        }
    }
}
