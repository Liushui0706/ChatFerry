using System.Security.Principal;

namespace ChatFerry.Core.Runtime;

/// <summary>Whether the current process is running elevated.</summary>
public static class Elevation
{
    /// <summary>
    /// True when the process has administrator rights. NapCat's booter injects into QQNT, which the
    /// official launcher only allows from an elevated shell — so this is worth telling the user
    /// about *before* they wonder why QQ did not pick NapCat up.
    /// </summary>
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
