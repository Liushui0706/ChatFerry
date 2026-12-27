using System.IO;
using System.Net.Sockets;

namespace ChatFerry.Core.Runtime;

/// <summary>Loopback port checks — the honest way to tell "started" from "actually serving".</summary>
public static class TcpProbe
{
    /// <summary>True when something accepts a TCP connection on <paramref name="host"/>:<paramref name="port"/>.</summary>
    public static async Task<bool> IsListeningAsync(
        string host,
        int port,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        if (port <= 0 || port > 65535)
        {
            return false;
        }

        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Polls until the port is listening or the overall deadline passes.</summary>
    public static async Task<bool> WaitForListeningAsync(
        string host,
        int port,
        TimeSpan overallTimeout,
        CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + overallTimeout;

        while (DateTime.UtcNow < deadline)
        {
            if (ct.IsCancellationRequested)
            {
                return false;
            }

            if (await IsListeningAsync(host, port, TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false))
            {
                return true;
            }

            await Task.Delay(350, ct).ConfigureAwait(false);
        }

        return false;
    }
}

/// <summary>Locates executables on <c>PATH</c> without shelling out to <c>where.exe</c>.</summary>
public static class ExecutableLocator
{
    /// <summary>
    /// Finds <paramref name="fileName"/> (with or without <c>.exe</c>) on <c>PATH</c>.
    /// Returns the first match, or <c>null</c>.
    /// </summary>
    public static string? FindOnPath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var candidates = fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? new[] { fileName }
            : new[] { fileName + ".exe", fileName };

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = directory.Trim().Trim('"');
            if (trimmed.Length == 0)
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                try
                {
                    var full = Path.Combine(trimmed, candidate);
                    if (File.Exists(full))
                    {
                        return full;
                    }
                }
                catch (ArgumentException)
                {
                    // A PATH entry with invalid characters — skip it.
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the Python interpreter: an explicit setting wins, then <c>python.exe</c>, then the
    /// <c>py.exe</c> launcher.
    /// </summary>
    public static string? FindPython(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured!.Trim().Trim('"')))
        {
            return configured!.Trim().Trim('"');
        }

        return FindOnPath("python") ?? FindOnPath("py");
    }
}
