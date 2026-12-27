using System.IO;
using Microsoft.Win32;

namespace ChatFerry.Core.Runtime;

/// <summary>
/// Finds the QQNT installation. NapCat's booter needs the path to <c>QQ.exe</c>, and the official
/// launcher script discovers it from the uninstall registry entry — this does the same, plus a
/// couple of conventional paths as a fallback.
/// </summary>
public static class QqInstallLocator
{
    private static readonly (RegistryHive Hive, string SubKey)[] Probes =
    {
        // 32-bit-view uninstall key, which is where the official launcher reads it.
        (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\QQ"),
        (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\QQ"),
        (RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\QQ"),
        (RegistryHive.CurrentUser, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\QQ"),
    };

    private static readonly string[] ConventionalPaths =
    {
        @"C:\Program Files\Tencent\QQNT\QQ.exe",
        @"C:\Program Files (x86)\Tencent\QQNT\QQ.exe",
        @"D:\Program Files\Tencent\QQNT\QQ.exe",
    };

    /// <summary>Returns the path to <c>QQ.exe</c>, or <c>null</c> when QQNT is not installed.</summary>
    public static string? FindQqExecutable()
    {
        var fromRegistry = FindFromRegistry();
        if (fromRegistry is not null)
        {
            return fromRegistry;
        }

        foreach (var candidate in ConventionalPaths)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Returns the QQNT install directory, or <c>null</c>.</summary>
    public static string? FindInstallDirectory()
    {
        var exe = FindQqExecutable();
        return exe is null ? null : Path.GetDirectoryName(exe);
    }

    private static string? FindFromRegistry()
    {
        foreach (var (hive, subKey) in Probes)
        {
            var uninstall = ReadUninstallString(hive, subKey);
            if (string.IsNullOrWhiteSpace(uninstall))
            {
                continue;
            }

            // UninstallString is typically: "C:\Program Files\Tencent\QQNT\Uninstall.exe"
            var trimmed = uninstall!.Trim().Trim('"');
            var directory = Path.GetDirectoryName(trimmed);

            if (string.IsNullOrEmpty(directory))
            {
                continue;
            }

            var qqExe = Path.Combine(directory!, "QQ.exe");
            if (File.Exists(qqExe))
            {
                return qqExe;
            }
        }

        return null;
    }

    private static string? ReadUninstallString(RegistryHive hive, string subKey)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKey, writable: false);
            return key?.GetValue("UninstallString") as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }
}
