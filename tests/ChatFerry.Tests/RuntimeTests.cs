using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using ChatFerry.Core.Models;
using ChatFerry.Core.Runtime;
using ChatFerry.Core.Settings;

namespace ChatFerry.Tests;

/// <summary>Tests for the bundled-framework supervisor: path resolution, launch plans, probing.</summary>
internal static class RuntimeTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("Runtime paths: an empty folder bundles nothing", PathsEmpty);
        runner.Add("Runtime paths: the shipped runtime/ folder bundles all three components", PathsBundled);
        runner.Add("Runtime paths: every component path sits under the runtime root", PathsNested);
        runner.Add("NapCat plan: builds the environment the hook reads", NapCatPlanEnvironment);
        runner.Add("NapCat plan: arguments quote QQ.exe and the hook, and pass -q when asked", NapCatPlanArguments);
        runner.Add("NapCat plan: the loader imports napcat.mjs as a forward-slash file URL", NapCatPlanLoader);
        runner.Add("NapCat plan: refuses to build without QQ.exe or without bundled files", NapCatPlanRefuses);
        runner.Add("NapCat plan: WriteLoadScript writes UTF-8 with no BOM", NapCatPlanWritesLoader);
        runner.Add("Supervisor: initial state reflects what is bundled", SupervisorInitialState);
        runner.Add("Supervisor: nothing is running when the runtime is absent", SupervisorNotBundledStartsFail);
        runner.Add("Supervisor: a missing QQNT fails with a helpful message", SupervisorNapCatWithoutQq);
        runner.Add("TcpProbe: a closed port reads as not listening", TcpProbeClosed);
        runner.Add("TcpProbe: a real listener reads as listening", TcpProbeOpen);
        runner.Add("TcpProbe: WaitForListening gives up instead of hanging", TcpProbeWaitTimesOut);
        runner.Add("Settings: runtime options map from settings", OptionsFromSettings);
        runner.Add("Settings: bridge port is derived from the bridge URL", BridgePortDerivation);
        runner.Add("Elevation: the check returns without throwing", ElevationDoesNotThrow);
    }

    private static string TempDir()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "tmp-rt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>The runtime/ folder assembled by tools/fetch_runtimes.py, in the repo.</summary>
    private static string ShippedRuntimeRoot()
    {
        // Walk up from the test binary: tests/…/bin/Debug/tfm -> repo root.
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

    // ------------------------------------------------------------------

    private static void PathsEmpty()
    {
        var dir = TempDir();
        try
        {
            var paths = new RuntimePaths(dir);

            Check.False(paths.HasNapCat, "no napcat");
            Check.False(paths.HasWcferry, "no wcferry");
            Check.False(paths.HasBridge, "no bridge");
            Check.False(paths.HasAny, "nothing bundled");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void PathsBundled()
    {
        var paths = new RuntimePaths(ShippedRuntimeRoot());

        Check.True(paths.HasNapCat, $"NapCat must be bundled at {paths.NapCatDirectory}");
        Check.True(paths.HasNapCat && File.Exists(paths.NapCatLauncherPath), "NapCatWinBootMain.exe present");
        Check.True(File.Exists(paths.NapCatHookPath), "NapCatWinBootHook.dll present");
        Check.True(paths.HasWcferry, $"wcf.exe must be bundled at {paths.WcfExecutablePath}");
        Check.True(paths.HasBridge, $"bridge script must be bundled at {paths.BridgeScriptPath}");
    }

    private static void PathsNested()
    {
        var paths = new RuntimePaths(@"C:\apps\ChatFerry\runtime");

        Check.Equal(@"C:\apps\ChatFerry\runtime", paths.Root, "root");
        Check.Equal(@"C:\apps\ChatFerry\runtime\napcat", paths.NapCatDirectory, "napcat dir");
        Check.Equal(@"C:\apps\ChatFerry\runtime\napcat\NapCatWinBootMain.exe", paths.NapCatLauncherPath, "launcher");
        Check.Equal(@"C:\apps\ChatFerry\runtime\wcferry\wcf.exe", paths.WcfExecutablePath, "wcf");
        Check.Equal(@"C:\apps\ChatFerry\runtime\bridge\wcferry_http_bridge.py", paths.BridgeScriptPath, "bridge");
    }

    // ------------------------------------------------------------------

    private static RuntimePaths ShippedPaths() => new(ShippedRuntimeRoot());

    private static void NapCatPlanEnvironment()
    {
        var paths = ShippedPaths();
        var plan = NapCatLaunchPlan.TryCreate(paths, @"C:\Program Files\Tencent\QQNT\QQ.exe");

        Check.True(plan is not null, "plan must be built for the shipped runtime");

        var env = plan!.Environment;

        Check.Equal(paths.NapCatPackagePath, env["NAPCAT_PATCH_PACKAGE"], "patch package");
        Check.Equal(paths.NapCatLoadScriptPath, env["NAPCAT_LOAD_PATH"], "load path");
        Check.Equal(paths.NapCatHookPath, env["NAPCAT_INJECT_PATH"], "inject path");
        Check.Equal(paths.NapCatLauncherPath, env["NAPCAT_LAUNCHER_PATH"], "launcher path");

        // The main path becomes a file:/// URL, so it must not contain backslashes.
        Check.NotContains(env["NAPCAT_MAIN_PATH"], "\\", "main path is forward-slashed");
        Check.True(env["NAPCAT_MAIN_PATH"].EndsWith("napcat.mjs", StringComparison.Ordinal), "main path points at napcat.mjs");
    }

    private static void NapCatPlanArguments()
    {
        var paths = ShippedPaths();
        var qq = @"C:\Program Files\Tencent\QQNT\QQ.exe";

        var plan = NapCatLaunchPlan.TryCreate(paths, qq)!;
        Check.Equal($"\"{qq}\" \"{paths.NapCatHookPath}\"", plan.Arguments, "arguments quote both paths");
        Check.False(plan.Arguments.Contains("-q", StringComparison.Ordinal), "no quick-login switch by default");

        var withUin = NapCatLaunchPlan.TryCreate(paths, qq, " 123456 ") !;
        Check.True(withUin.Arguments.EndsWith("-q 123456", StringComparison.Ordinal), $"quick-login switch, got: {withUin.Arguments}");
    }

    private static void NapCatPlanLoader()
    {
        var paths = ShippedPaths();
        var plan = NapCatLaunchPlan.TryCreate(paths, @"C:\QQ\QQ.exe")!;

        Check.Contains(plan.LoadScriptContent, "await import(\"file:///", "loader imports a file URL");
        Check.NotContains(plan.LoadScriptContent, "\\", "no backslashes in the loader");
        Check.True(
            plan.LoadScriptContent.Trim().EndsWith(")()", StringComparison.Ordinal),
            $"loader is an invoked async IIFE, got: {plan.LoadScriptContent.Trim()}");
    }

    private static void NapCatPlanRefuses()
    {
        var paths = ShippedPaths();

        Check.True(NapCatLaunchPlan.TryCreate(paths, null) is null, "no QQ path -> no plan");
        Check.True(NapCatLaunchPlan.TryCreate(paths, "") is null, "empty QQ path -> no plan");

        var empty = new RuntimePaths(Path.Combine(AppContext.BaseDirectory, "does-not-exist-" + Guid.NewGuid().ToString("N")[..6]));
        Check.True(NapCatLaunchPlan.TryCreate(empty, @"C:\QQ\QQ.exe") is null, "no bundled napcat -> no plan");
    }

    private static void NapCatPlanWritesLoader()
    {
        var dir = TempDir();

        try
        {
            // Fake the minimum napcat files so TryCreate succeeds against a throwaway folder.
            var napcat = Path.Combine(dir, "napcat");
            Directory.CreateDirectory(napcat);
            File.WriteAllText(Path.Combine(napcat, "NapCatWinBootMain.exe"), "");
            File.WriteAllText(Path.Combine(napcat, "NapCatWinBootHook.dll"), "");
            File.WriteAllText(Path.Combine(napcat, "napcat.mjs"), "");
            File.WriteAllText(Path.Combine(napcat, "qqnt.json"), "{}");

            var paths = new RuntimePaths(dir);
            var plan = NapCatLaunchPlan.TryCreate(paths, @"C:\QQ\QQ.exe")!;

            plan.WriteLoadScript();

            Check.True(File.Exists(plan.LoadScriptPath), "loader written");
            var bytes = File.ReadAllBytes(plan.LoadScriptPath);

            // A BOM would break the ES module import, so the first byte must be '('.
            Check.Equal((byte)'(', bytes[0], "no UTF-8 BOM");
            Check.Contains(File.ReadAllText(plan.LoadScriptPath), "file:///", "content written");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ------------------------------------------------------------------

    private static void SupervisorInitialState()
    {
        var bundled = new RuntimeSupervisor(ShippedPaths());
        Check.Equal(RuntimeState.Stopped, bundled.WcferryStatus.State, "wcferry is bundled and idle");
        Check.Equal(RuntimeState.Stopped, bundled.BridgeStatus.State, "bridge is bundled and idle");
        Check.Equal(RuntimeState.Stopped, bundled.NapCatStatus.State, "napcat is bundled and idle");
        Check.Equal(3, bundled.AllStatuses.Count, "three components");
        bundled.Dispose();

        var dir = TempDir();
        try
        {
            var absent = new RuntimeSupervisor(new RuntimePaths(dir));
            Check.Equal(RuntimeState.NotBundled, absent.WcferryStatus.State, "wcferry absent");
            Check.Equal(RuntimeState.NotBundled, absent.NapCatStatus.State, "napcat absent");
            absent.Dispose();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task SupervisorNotBundledStartsFail()
    {
        var dir = TempDir();

        try
        {
            var supervisor = new RuntimeSupervisor(new RuntimePaths(dir));

            var wcf = await supervisor.StartWcferryAsync(10090).ConfigureAwait(false);
            Check.Equal(RuntimeState.NotBundled, wcf.State, "wcferry reports not bundled rather than failing");

            var bridge = await supervisor.StartBridgeAsync(10089, 10090).ConfigureAwait(false);
            Check.Equal(RuntimeState.NotBundled, bridge.State, "bridge reports not bundled");

            var napcat = await supervisor.StartNapCatAsync().ConfigureAwait(false);
            Check.Equal(RuntimeState.NotBundled, napcat.State, "napcat reports not bundled");

            supervisor.Dispose();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task SupervisorNapCatWithoutQq()
    {
        // The resolver is stubbed to null on purpose: a test must never launch a real QQNT.
        var supervisor = new RuntimeSupervisor(ShippedPaths(), qqResolver: _ => null);

        try
        {
            var status = await supervisor.StartNapCatAsync(@"C:\definitely\not\here\QQ.exe").ConfigureAwait(false);

            Check.Equal(RuntimeState.Failed, status.State, "no QQNT must be reported as a failure, not a start");
            Check.Contains(status.Detail, "QQ", "the failure explains what is missing");
            Check.Contains(status.Detail, "QQ.exe", "it names the executable to provide");

            // NapCat must still report as bundled, so the UI can distinguish "missing files" from
            // "files present but QQ not installed".
            Check.Equal(RuntimeState.Stopped, new RuntimeSupervisor(ShippedPaths(), _ => null).NapCatStatus.State,
                "napcat itself is bundled and idle");
        }
        finally
        {
            supervisor.Dispose();
        }
    }

    // ------------------------------------------------------------------

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task TcpProbeClosed()
    {
        var port = FreePort();

        var listening = await TcpProbe
            .IsListeningAsync("127.0.0.1", port, TimeSpan.FromMilliseconds(400))
            .ConfigureAwait(false);

        Check.False(listening, $"nothing is listening on {port}");
    }

    private static async Task TcpProbeOpen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var listening = await TcpProbe
                .IsListeningAsync("127.0.0.1", port, TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);

            Check.True(listening, $"a real listener on {port} must read as listening");

            var waited = await TcpProbe
                .WaitForListeningAsync("127.0.0.1", port, TimeSpan.FromSeconds(3))
                .ConfigureAwait(false);

            Check.True(waited, "WaitForListening returns immediately for an open port");
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task TcpProbeWaitTimesOut()
    {
        var port = FreePort();

        var started = DateTime.UtcNow;
        var waited = await TcpProbe
            .WaitForListeningAsync("127.0.0.1", port, TimeSpan.FromMilliseconds(900))
            .ConfigureAwait(false);

        var elapsed = DateTime.UtcNow - started;

        Check.False(waited, "a closed port never becomes ready");
        Check.True(elapsed < TimeSpan.FromSeconds(6), $"must give up promptly, took {elapsed.TotalSeconds:N1}s");
    }

    // ------------------------------------------------------------------

    private static void OptionsFromSettings()
    {
        var settings = new AppSettings
        {
            WcfRpcPort = 10095,
            WeChatBridgeBaseUrl = "http://127.0.0.1:10099",
            StartWeChatRuntime = false,
            StartNapCatRuntime = true,
            QqExecutablePath = @"C:\QQ\QQ.exe",
            NapCatQuickLoginUin = "123456",
            PythonExecutablePath = @"C:\py\python.exe",
        };

        var options = RuntimeStartOptions.FromSettings(settings);

        Check.Equal(10095, options.WcfRpcPort, "wcf port");
        Check.Equal(10099, options.BridgePort, "bridge port comes from the URL");
        Check.Equal(false, options.StartWeChat, "wechat toggle");
        Check.Equal(true, options.StartNapCat, "napcat toggle");
        Check.Equal(@"C:\QQ\QQ.exe", options.QqExecutablePath, "qq path");
        Check.Equal("123456", options.QuickLoginUin, "uin");
        Check.Equal(@"C:\py\python.exe", options.PythonExecutablePath, "python path");

        // A blank path must become null so the registry lookup is used.
        var blank = RuntimeStartOptions.FromSettings(new AppSettings { QqExecutablePath = "   " });
        Check.True(blank.QqExecutablePath is null, "blank QQ path is normalised to null");
        Check.True(blank.PythonExecutablePath is null, "blank python path is normalised to null");

        Check.True(options.WithAllEnabled().StartWeChat, "WithAllEnabled forces both on");
    }

    private static void BridgePortDerivation()
    {
        Check.Equal(10089, new AppSettings().ResolveBridgePort(), "default bridge port");
        Check.Equal(12345, new AppSettings { WeChatBridgeBaseUrl = "http://127.0.0.1:12345" }.ResolveBridgePort(), "explicit port");

        // An unparseable URL must fall back rather than throw.
        Check.Equal(10089, new AppSettings { WeChatBridgeBaseUrl = "not a url" }.ResolveBridgePort(), "fallback");
    }

    private static void ElevationDoesNotThrow()
    {
        var elevated = Elevation.IsElevated();
        Check.True(elevated || !elevated, "the check returns a value without throwing");
    }
}
