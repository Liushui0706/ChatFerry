using System.Diagnostics;
using System.IO;

namespace ChatFerry.Core.Runtime;

/// <summary>
/// Starts, tracks and stops the bundled frameworks.
/// </summary>
/// <remarks>
/// Two of the three "components" are not long-running processes, which is why this class tracks
/// <em>state</em> rather than process handles alone:
/// <list type="bullet">
/// <item><c>wcf.exe start &lt;port&gt;</c> injects into WeChat, hands off the RPC listener, and
/// exits. "Running" therefore means "the RPC port answers", not "a child process is alive".</item>
/// <item>The HTTP shim is an ordinary child process.</item>
/// <item>NapCat's booter launches QQNT with the hook injected and may exit; "running" is judged by
/// the OneBot port, and stopping it really means closing QQNT — which this class will not do
/// behind the user's back.</item>
/// </list>
/// </remarks>
public sealed class RuntimeSupervisor : IDisposable
{
    /// <summary>The port wcferry pairs with its RPC port for message delivery.</summary>
    public const int WcferryMessagePortOffset = 1;

    /// <summary>NapCat's conventional OneBot 11 HTTP port.</summary>
    public const int OneBotHttpPort = 3000;

    private readonly RuntimePaths _paths;
    private readonly Func<string?, string?> _qqResolver;
    private readonly Dictionary<string, RuntimeStatus> _statuses = new();
    private readonly Dictionary<string, Process> _background = new();
    private readonly object _gate = new();

    private bool _disposed;

    static RuntimeSupervisor()
    {
        // wcf.exe is a native Windows program that prints Chinese in the system code page (GBK),
        // not UTF-8. Registering the code-pages provider lets us decode its diagnostics instead of
        // showing a row of replacement characters.
        try
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            // Best effort: without it the output decodes as UTF-8.
        }
    }

    /// <param name="paths">Where the bundled frameworks live.</param>
    /// <param name="qqResolver">
    /// How to locate <c>QQ.exe</c>. Defaults to <see cref="ResolveQqExecutable"/>. Tests inject a
    /// resolver that returns <c>null</c> so a test run can never launch a real QQNT.
    /// </param>
    public RuntimeSupervisor(RuntimePaths paths, Func<string?, string?>? qqResolver = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _qqResolver = qqResolver ?? ResolveQqExecutable;

        // Seed every component so the UI can render "not bundled" before anything is tried.
        _statuses[RuntimeIds.Wcferry] = _paths.HasWcferry
            ? RuntimeStatus.Stopped(RuntimeIds.Wcferry, "wcferry 注入器", _paths.WcfExecutablePath)
            : RuntimeStatus.NotBundled(RuntimeIds.Wcferry, "wcferry 注入器", _paths.WcfExecutablePath);

        _statuses[RuntimeIds.Bridge] = _paths.HasBridge
            ? RuntimeStatus.Stopped(RuntimeIds.Bridge, "微信 HTTP 桥接", _paths.BridgeScriptPath)
            : RuntimeStatus.NotBundled(RuntimeIds.Bridge, "微信 HTTP 桥接", _paths.BridgeScriptPath);

        _statuses[RuntimeIds.NapCat] = _paths.HasNapCat
            ? RuntimeStatus.Stopped(RuntimeIds.NapCat, "NapCat (QQ)", _paths.NapCatDirectory)
            : RuntimeStatus.NotBundled(RuntimeIds.NapCat, "NapCat (QQ)", _paths.NapCatDirectory);
    }

    public RuntimePaths Paths => _paths;

    /// <summary>Raised whenever a component changes state.</summary>
    public event Action? Changed;

    public RuntimeStatus WcferryStatus => _statuses[RuntimeIds.Wcferry];

    public RuntimeStatus BridgeStatus => _statuses[RuntimeIds.Bridge];

    public RuntimeStatus NapCatStatus => _statuses[RuntimeIds.NapCat];

    /// <summary>Snapshot of all three components, in display order.</summary>
    public IReadOnlyList<RuntimeStatus> AllStatuses => new[]
    {
        _statuses[RuntimeIds.Wcferry],
        _statuses[RuntimeIds.Bridge],
        _statuses[RuntimeIds.NapCat],
    };

    // ---------------------------------------------------------------------
    // Start
    // ---------------------------------------------------------------------

    /// <summary>Starts every enabled component and returns their resulting states.</summary>
    public async Task<IReadOnlyList<RuntimeStatus>> StartAllAsync(
        RuntimeStartOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var results = new List<RuntimeStatus>();

        if (options.StartWeChat)
        {
            results.Add(await StartWcferryAsync(options.WcfRpcPort, ct).ConfigureAwait(false));
            results.Add(await StartBridgeAsync(options.BridgePort, options.WcfRpcPort, options.PythonExecutablePath, ct).ConfigureAwait(false));
        }

        if (options.StartNapCat)
        {
            results.Add(await StartNapCatAsync(options.QqExecutablePath, options.QuickLoginUin, ct).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>
    /// Runs <c>wcf.exe start &lt;port&gt;</c>, which injects into WeChat and then exits, so success
    /// is confirmed by probing the port rather than by watching a process.
    /// </summary>
    public async Task<RuntimeStatus> StartWcferryAsync(int rpcPort, CancellationToken ct = default)
    {
        const string id = RuntimeIds.Wcferry;
        const string name = "wcferry 注入器";

        if (!_paths.HasWcferry)
        {
            return Publish(RuntimeStatus.NotBundled(id, name, _paths.WcfExecutablePath));
        }

        // Already injected by a previous run — nothing to do.
        if (await TcpProbe.IsListeningAsync("127.0.0.1", rpcPort, TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false))
        {
            return Publish(RuntimeStatus.Running(id, name, $"RPC 已在 127.0.0.1:{rpcPort} 监听", _paths.WcferryDirectory));
        }

        // wcferry also binds rpcPort + 1; if some other program holds it the message stream breaks.
        var conflict = await DescribePortConflictAsync(rpcPort + WcferryMessagePortOffset, ct).ConfigureAwait(false);

        var run = await RunToCompletionAsync(
            _paths.WcfExecutablePath,
            $"start {rpcPort}",
            _paths.WcferryDirectory,
            environment: null,
            TimeSpan.FromSeconds(45),
            ct).ConfigureAwait(false);

        if (run.ExitCode != 0)
        {
            // wcf.exe prints its own diagnostics through the ANSI console code page, so when its
            // output is piped it can come back as literal '?' characters. Always add the likely
            // cause, so the message stays useful even when the tool's own text is unreadable.
            var output = FirstNonEmpty(run.StdErr, run.StdOut);
            var detail = $"wcf.exe start 退出码 {run.ExitCode}：{output}"
                         + "（常见原因：未安装/未登录微信 3.9.12.51，或版本不匹配）"
                         + (conflict.Length > 0 ? $"；{conflict}" : "");
            return Publish(RuntimeStatus.Failed(id, name, detail, _paths.WcferryDirectory));
        }

        var listening = await TcpProbe
            .WaitForListeningAsync("127.0.0.1", rpcPort, TimeSpan.FromSeconds(12), ct)
            .ConfigureAwait(false);

        if (!listening)
        {
            return Publish(RuntimeStatus.Failed(
                id,
                name,
                $"wcf.exe 返回成功，但 127.0.0.1:{rpcPort} 未监听；通常是微信未登录或版本不匹配（需 3.9.12.51）"
                + (conflict.Length > 0 ? $"（{conflict}）" : ""),
                _paths.WcferryDirectory));
        }

        var detailText = $"RPC 已在 127.0.0.1:{rpcPort} 监听";
        if (conflict.Length > 0)
        {
            detailText += $"；注意：{conflict}";
        }

        return Publish(RuntimeStatus.Running(id, name, detailText, _paths.WcferryDirectory));
    }

    /// <summary>Starts the Python HTTP shim that the app actually talks to.</summary>
    public async Task<RuntimeStatus> StartBridgeAsync(
        int bridgePort,
        int wcfPort,
        string? pythonExecutablePath = null,
        CancellationToken ct = default)
    {
        const string id = RuntimeIds.Bridge;
        const string name = "微信 HTTP 桥接";

        if (!_paths.HasBridge)
        {
            return Publish(RuntimeStatus.NotBundled(id, name, _paths.BridgeScriptPath));
        }

        if (await TcpProbe.IsListeningAsync("127.0.0.1", bridgePort, TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false))
        {
            return Publish(RuntimeStatus.Running(id, name, $"已在 127.0.0.1:{bridgePort} 监听", _paths.BridgeDirectory));
        }

        var python = ExecutableLocator.FindPython(pythonExecutablePath);
        if (python is null)
        {
            return Publish(RuntimeStatus.Failed(
                id,
                name,
                "未找到 Python 解释器（需要 Python 3.9+，并在 PATH 中）",
                _paths.BridgeDirectory));
        }

        var arguments = $"\"{_paths.BridgeScriptPath}\" --port {bridgePort} --wcf-port {wcfPort}";

        if (!TryStartBackground(id, python, arguments, _paths.BridgeDirectory, environment: null, out var error))
        {
            return Publish(RuntimeStatus.Failed(id, name, error, _paths.BridgeDirectory));
        }

        var listening = await TcpProbe
            .WaitForListeningAsync("127.0.0.1", bridgePort, TimeSpan.FromSeconds(15), ct)
            .ConfigureAwait(false);

        return listening
            ? Publish(RuntimeStatus.Running(id, name, $"已在 127.0.0.1:{bridgePort} 监听（上游 wcf 端口 {wcfPort}）", _paths.BridgeDirectory))
            : Publish(RuntimeStatus.Failed(id, name, $"桥接进程已启动，但 127.0.0.1:{bridgePort} 未监听", _paths.BridgeDirectory));
    }

    /// <summary>Boots QQNT with NapCat injected.</summary>
    public async Task<RuntimeStatus> StartNapCatAsync(
        string? qqExecutablePath = null,
        string quickLoginUin = "",
        CancellationToken ct = default)
    {
        const string id = RuntimeIds.NapCat;
        const string name = "NapCat (QQ)";

        if (!_paths.HasNapCat)
        {
            return Publish(RuntimeStatus.NotBundled(id, name, _paths.NapCatDirectory));
        }

        var qqExe = _qqResolver(qqExecutablePath);
        if (qqExe is null)
        {
            return Publish(RuntimeStatus.Failed(
                id,
                name,
                "找不到 QQNT（QQ.exe）。请安装 QQNT，或在设置里指定 QQ.exe 的完整路径。",
                _paths.NapCatDirectory));
        }

        var plan = NapCatLaunchPlan.TryCreate(_paths, qqExe, quickLoginUin);
        if (plan is null)
        {
            return Publish(RuntimeStatus.Failed(id, name, "无法生成 NapCat 启动方案", _paths.NapCatDirectory));
        }

        try
        {
            plan.WriteLoadScript();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Publish(RuntimeStatus.Failed(id, name, $"写入 loadNapCat.js 失败：{ex.Message}", _paths.NapCatDirectory));
        }

        if (!TryStartBackground(id, plan.LauncherPath, plan.Arguments, plan.WorkingDirectory, plan.Environment, out var error))
        {
            return Publish(RuntimeStatus.Failed(id, name, error, _paths.NapCatDirectory));
        }

        var oneBotReady = await TcpProbe
            .WaitForListeningAsync("127.0.0.1", OneBotHttpPort, TimeSpan.FromSeconds(25), ct)
            .ConfigureAwait(false);

        var elevationNote = Elevation.IsElevated()
            ? ""
            : "；当前未以管理员身份运行，注入 QQNT 可能失败";

        var detail = oneBotReady
            ? $"OneBot 11 已在 127.0.0.1:{OneBotHttpPort} 就绪{elevationNote}"
            : $"已拉起 QQ，但 OneBot 11 端口 {OneBotHttpPort} 未监听；请在 NapCat WebUI 启用 HTTP 服务{elevationNote}";

        return Publish(RuntimeStatus.Running(id, name, detail, _paths.NapCatDirectory));
    }

    // ---------------------------------------------------------------------
    // Stop
    // ---------------------------------------------------------------------

    /// <summary>Stops everything this supervisor started. QQNT is deliberately left running.</summary>
    public void StopAll()
    {
        StopBridge();

        // wcf.exe stop tears down the injected SDK inside WeChat.
        if (_paths.HasWcferry && WcferryStatus.IsRunning)
        {
            try
            {
                RunToCompletionAsync(
                    _paths.WcfExecutablePath,
                    "stop",
                    _paths.WcferryDirectory,
                    environment: null,
                    TimeSpan.FromSeconds(15),
                    CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                // Best effort — the state below reflects reality either way.
            }

            Publish(RuntimeStatus.Stopped(RuntimeIds.Wcferry, "wcferry 注入器", _paths.WcfExecutablePath));
        }

        StopNapCatBooter();
    }

    public void StopBridge()
    {
        KillBackground(RuntimeIds.Bridge);

        if (_paths.HasBridge)
        {
            Publish(RuntimeStatus.Stopped(RuntimeIds.Bridge, "微信 HTTP 桥接", _paths.BridgeScriptPath));
        }
    }

    /// <summary>
    /// Stops the NapCat booter if it is still alive. QQNT itself keeps running with the hook
    /// injected, so the component is reported as stopped only after the booter is gone.
    /// </summary>
    public void StopNapCatBooter()
    {
        KillBackground(RuntimeIds.NapCat);

        if (_paths.HasNapCat)
        {
            Publish(RuntimeStatus.Stopped(RuntimeIds.NapCat, "NapCat (QQ)", _paths.NapCatDirectory));
        }
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>An explicit setting wins, then QQ's registry entry, then conventional paths.</summary>
    public static string? ResolveQqExecutable(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var trimmed = configured!.Trim().Trim('"');
            if (File.Exists(trimmed))
            {
                return trimmed;
            }
        }

        return QqInstallLocator.FindQqExecutable();
    }

    private async Task<string> DescribePortConflictAsync(int port, CancellationToken ct)
    {
        if (port <= 0 || port > 65535)
        {
            return "";
        }

        var busy = await TcpProbe.IsListeningAsync("127.0.0.1", port, TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
        return busy ? $"端口 {port} 已被其它程序占用" : "";
    }

    private RuntimeStatus Publish(RuntimeStatus status)
    {
        lock (_gate)
        {
            _statuses[status.Id] = status;
        }

        Changed?.Invoke();
        return status;
    }

    private bool TryStartBackground(
        string id,
        string fileName,
        string arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        out string error)
    {
        error = "";

        try
        {
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            if (environment is not null)
            {
                foreach (var pair in environment)
                {
                    psi.Environment[pair.Key] = pair.Value;
                }
            }

            var process = Process.Start(psi);
            if (process is null)
            {
                error = $"无法启动 {Path.GetFileName(fileName)}";
                return false;
            }

            lock (_gate)
            {
                KillBackgroundLocked(id);
                _background[id] = process;
            }

            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            error = $"启动 {Path.GetFileName(fileName)} 失败：{ex.Message}";
            return false;
        }
    }

    private void KillBackground(string id)
    {
        lock (_gate)
        {
            KillBackgroundLocked(id);
        }
    }

    private void KillBackgroundLocked(string id)
    {
        if (!_background.TryGetValue(id, out var process))
        {
            return;
        }

        _background.Remove(id);

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Already gone, or killed by someone else.
        }
        finally
        {
            process.Dispose();
        }
    }

    /// <summary>
    /// GBK (code page 936) for native tool output, falling back to UTF-8 when the code-pages table
    /// is unavailable.
    /// </summary>
    private static System.Text.Encoding NativeOutputEncoding
    {
        get
        {
            try
            {
                return System.Text.Encoding.GetEncoding(936);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return System.Text.Encoding.UTF8;
            }
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunToCompletionAsync(
        string fileName,
        string arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        TimeSpan timeout,
        CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = NativeOutputEncoding,
                StandardErrorEncoding = NativeOutputEncoding,
            };

            if (environment is not null)
            {
                foreach (var pair in environment)
                {
                    psi.Environment[pair.Key] = pair.Value;
                }
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return (-1, "", $"无法启动 {Path.GetFileName(fileName)}");
            }

            // Read both pipes concurrently; awaiting one before the other can deadlock.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Nothing more we can do.
                }

                return (-2, await SafeReadAsync(stdoutTask).ConfigureAwait(false), $"等待超时（{timeout.TotalSeconds:N0} 秒）");
            }

            return (process.ExitCode, await SafeReadAsync(stdoutTask).ConfigureAwait(false), await SafeReadAsync(stderrTask).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (-1, "", ex.Message);
        }
    }

    private static async Task<string> SafeReadAsync(Task<string> read)
    {
        try
        {
            return await read.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return "";
        }
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (var value in values)
        {
            var trimmed = (value ?? "").Trim();
            if (trimmed.Length > 0)
            {
                // Collapse to one line: the detail is shown beside a status badge.
                var flat = trimmed.Replace("\r", " ").Replace("\n", " ").Trim();
                return flat.Length <= 180 ? flat : flat[..180] + "…";
            }
        }

        return "(无输出)";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        lock (_gate)
        {
            foreach (var id in _background.Keys.ToList())
            {
                KillBackgroundLocked(id);
            }
        }
    }
}
