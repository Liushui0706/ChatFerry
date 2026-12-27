using Microsoft.Win32;

namespace ChatFerry.Core.Autostart;

/// <summary>
/// Manages "start with Windows" through the per-user <c>Run</c> registry key.
/// </summary>
/// <remarks>
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> is deliberately used instead of a
/// scheduled task or the <c>HKLM</c> key: it needs no elevation, and removing the single value
/// fully undoes it.
/// </remarks>
public static class AutoStartManager
{
    /// <summary>Per-user Run key that Windows launches at logon.</summary>
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Value name registered under the Run key.</summary>
    public const string ValueName = "ChatFerry";

    /// <summary>Argument appended so the app boots into the tray instead of a visible window.</summary>
    public const string MinimizedArgument = "--minimized";

    /// <summary>
    /// The command line Windows will execute: <c>"&lt;exe&gt;" --minimized</c>, or
    /// <c>"&lt;dotnet.exe&gt;" "&lt;ChatFerry.dll&gt;" --minimized</c> when the app was started
    /// through <c>dotnet</c> (framework-dependent run, which is what <c>dotnet run</c> produces).
    /// </summary>
    public static string BuildCommandLine(string? executablePath = null, string arguments = MinimizedArgument)
    {
        var (fileName, prefixArguments) = ResolveLauncher(executablePath);

        var parts = new List<string>();

        if (!string.IsNullOrEmpty(prefixArguments))
        {
            parts.Add(prefixArguments);
        }

        parts.Add($"\"{fileName}\"");

        if (!string.IsNullOrWhiteSpace(arguments))
        {
            parts.Add(arguments.Trim());
        }

        return string.Join(" ", parts);
    }

    /// <summary>
    /// Works out how to relaunch this process. Returns the launcher path plus any arguments that
    /// must precede the quoted entry point.
    /// </summary>
    public static (string FileName, string PrefixArguments) ResolveLauncher(string? executablePath = null)
    {
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            return (executablePath!.Trim().Trim('"'), "");
        }

        var processPath = Environment.ProcessPath;

        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var leaf = Path.GetFileNameWithoutExtension(processPath);
            if (!string.Equals(leaf, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                // A normal, self-contained launch: point the Run value straight at our exe.
                return (processPath!, "");
            }

            // Launched as "dotnet ChatFerry.dll": we must register the same shape or Windows would
            // start the .NET host with no entry point.
            //
            // The entry assembly's Location is empty inside a single-file bundle, so the path is
            // derived from the base directory instead — that is correct both for a normal
            // framework-dependent build and for `dotnet run`, and it needs no reflection.
            var entry = Path.Combine(AppContext.BaseDirectory, "ChatFerry.dll");
            if (File.Exists(entry))
            {
                return (processPath!, $"\"{entry}\"");
            }

            return (processPath!, "");
        }

        // Last resort: sibling of the executing assembly.
        var fallback = Path.Combine(AppContext.BaseDirectory, "ChatFerry.exe");
        return (fallback, "");
    }

    /// <summary>True when the Run value is present.</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var value = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return false;
        }
    }

    /// <summary>The registered command line, or <c>null</c> when autostart is off.</summary>
    public static string? CurrentCommand()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    /// <summary>Adds or updates the Run value so the app starts at logon.</summary>
    public static AutoStartResult Enable(string? executablePath = null, bool minimized = true)
    {
        try
        {
            var command = BuildCommandLine(executablePath, minimized ? MinimizedArgument : "");
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return AutoStartResult.Fail($"could not open HKCU\\{RunKeyPath} for writing");
            }

            key.SetValue(ValueName, command, RegistryValueKind.String);

            // Read back rather than trusting the write: a policy-restricted profile can silently
            // ignore the SetValue call, and the UI must not claim success in that case.
            return IsEnabled() ? AutoStartResult.Success : AutoStartResult.Fail("registry value did not stick");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return AutoStartResult.Fail(ex.Message);
        }
    }

    /// <summary>Removes the Run value.</summary>
    public static AutoStartResult Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                // No key at all means nothing is registered — that is success, not failure.
                return AutoStartResult.Success;
            }

            if (key.GetValue(ValueName) is not null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return IsEnabled() ? AutoStartResult.Fail("registry value could not be removed") : AutoStartResult.Success;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return AutoStartResult.Fail(ex.Message);
        }
    }

    /// <summary>Applies the requested state and reports what actually happened.</summary>
    public static AutoStartResult Set(bool enabled, bool minimized = true, string? executablePath = null)
    {
        return enabled
            ? Enable(executablePath, minimized)
            : Disable();
    }
}

/// <summary>Outcome of an autostart registry operation.</summary>
public readonly record struct AutoStartResult(bool Ok, string Error)
{
    public static AutoStartResult Success => new(true, "");

    public static AutoStartResult Fail(string error) => new(false, error);
}