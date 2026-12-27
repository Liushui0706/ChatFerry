using System;
using System.IO;
using System.Threading.Tasks;
using ChatFerry.Core.Runtime;

namespace ChatFerry.Tests;

/// <summary>
/// Integration checks that actually launch bundled processes. Registered only with <c>--runtime</c>,
/// because they start real programs and touch real ports.
/// </summary>
/// <remarks>
/// These never launch QQNT: <c>StartNapCatAsync</c> is exercised only through its pure planning
/// path, since booting QQ on a developer's machine is not something a test may do.
/// </remarks>
internal static class RuntimeLiveTests
{
    private static string ShippedRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "runtime");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "manifest.json")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return Path.Combine(AppContext.BaseDirectory, "runtime");
    }

    public static void Register(TestRunner runner)
    {
        runner.Add("RUNTIME: the bundled bridge starts and serves HTTP", BridgeStartsAndServes);
        runner.Add("RUNTIME: the wcferry injector reports a clear outcome either way", WcferryReportsOutcome);
    }

    /// <summary>
    /// The shim is a plain Python process, so it must come up on any machine with Python + the
    /// bundled runtime. This is the one component whose start can be asserted unconditionally.
    /// </summary>
    private static async Task BridgeStartsAndServes()
    {
        var paths = new RuntimePaths(ShippedRoot());
        Check.True(paths.HasBridge, $"bridge script must be bundled at {paths.BridgeScriptPath}");

        var supervisor = new RuntimeSupervisor(paths, qqResolver: _ => null);

        // A port unlikely to be taken, so this does not fight the app's own default.
        const int bridgePort = 10097;
        const int wcfPort = 10098;

        try
        {
            var status = await supervisor.StartBridgeAsync(bridgePort, wcfPort).ConfigureAwait(false);

            if (status.State == RuntimeState.Failed && status.Detail.Contains("Python", StringComparison.Ordinal))
            {
                // No interpreter on this machine — nothing to assert about the bridge itself.
                Console.WriteLine("        (skipped: no Python interpreter on PATH)");
                return;
            }

            Check.Equal(RuntimeState.Running, status.State, $"bridge must start: {status.Detail}");

            var listening = await TcpProbe
                .IsListeningAsync("127.0.0.1", bridgePort, TimeSpan.FromSeconds(3))
                .ConfigureAwait(false);

            Check.True(listening, $"bridge must be listening on 127.0.0.1:{bridgePort}");

            // Reuse the real bridge to prove the running shim answers our contract.
            var bridge = new ChatFerry.Bridges.WeChatHttpBridge($"http://127.0.0.1:{bridgePort}");
            var probe = await bridge.ProbeAsync().ConfigureAwait(false);

            Check.Equal($"http://127.0.0.1:{bridgePort}", probe.Endpoint, "the shim is reachable");
            Check.NotContains(probe.Detail, "无法连接", "the shim answered over HTTP");
        }
        finally
        {
            supervisor.StopBridge();
            supervisor.Dispose();
        }
    }

    /// <summary>
    /// wcferry only comes up when WeChat 3.9.12.51 is installed and logged in, so the outcome is
    /// allowed to be either Running or Failed — what is asserted is that the supervisor produced a
    /// clear, specific verdict rather than hanging or throwing.
    /// </summary>
    private static async Task WcferryReportsOutcome()
    {
        var paths = new RuntimePaths(ShippedRoot());
        Check.True(paths.HasWcferry, $"wcf.exe must be bundled at {paths.WcfExecutablePath}");

        var supervisor = new RuntimeSupervisor(paths, qqResolver: _ => null);

        try
        {
            const int rpcPort = 10096;
            var status = await supervisor.StartWcferryAsync(rpcPort).ConfigureAwait(false);

            Console.WriteLine($"        wcferry -> {status.State}: {status.Detail}");

            Check.True(
                status.State is RuntimeState.Running or RuntimeState.Failed,
                $"must be a definite verdict, got {status.State}");
            Check.True(status.Detail.Length > 0, "the verdict carries an explanation");

            if (status.State == RuntimeState.Failed)
            {
                // A failure must tell the user something actionable.
                var actionable = status.Detail.Contains("微信", StringComparison.Ordinal) ||
                                 status.Detail.Contains("3.9.12", StringComparison.Ordinal) ||
                                 status.Detail.Contains("退出码", StringComparison.Ordinal) ||
                                 status.Detail.Contains("监听", StringComparison.Ordinal);
                Check.True(actionable, $"the failure must be actionable, got: {status.Detail}");
            }
        }
        finally
        {
            supervisor.Dispose();
        }
    }
}
