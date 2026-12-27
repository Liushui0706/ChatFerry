using System.IO;
using System.Text;

namespace ChatFerry.Core.Runtime;

/// <summary>
/// Everything needed to boot QQNT with NapCat injected.
/// </summary>
/// <remarks>
/// This mirrors what NapCat's own <c>launcher.bat</c> does, minus the elevation prompt and the
/// console window:
/// <code>
/// set NAPCAT_PATCH_PACKAGE=&lt;dir&gt;\qqnt.json
/// set NAPCAT_LOAD_PATH=&lt;dir&gt;\loadNapCat.js
/// set NAPCAT_INJECT_PATH=&lt;dir&gt;\NapCatWinBootHook.dll
/// set NAPCAT_LAUNCHER_PATH=&lt;dir&gt;\NapCatWinBootMain.exe
/// set NAPCAT_MAIN_PATH=&lt;dir&gt;/napcat.mjs
/// (async () =&gt; {await import("file:///&lt;NAPCAST_MAIN_PATH&gt;")})() &gt; loadNapCat.js
/// NapCatWinBootMain.exe "&lt;QQ.exe&gt;" "&lt;hook.dll&gt;"
/// </code>
/// Note the main path is converted to forward slashes because it becomes a <c>file:///</c> URL.
/// </remarks>
public sealed class NapCatLaunchPlan
{
    private NapCatLaunchPlan(
        string launcherPath,
        string qqExecutablePath,
        string hookPath,
        string workingDirectory,
        string loadScriptPath,
        string loadScriptContent,
        string mainScriptPath,
        string packagePath,
        string quickLoginUin)
    {
        LauncherPath = launcherPath;
        QqExecutablePath = qqExecutablePath;
        HookPath = hookPath;
        WorkingDirectory = workingDirectory;
        LoadScriptPath = loadScriptPath;
        LoadScriptContent = loadScriptContent;
        MainScriptPath = mainScriptPath;
        PackagePath = packagePath;
        QuickLoginUin = quickLoginUin;
    }

    public string LauncherPath { get; }

    public string QqExecutablePath { get; }

    public string HookPath { get; }

    public string WorkingDirectory { get; }

    public string LoadScriptPath { get; }

    /// <summary>Contents to write to <see cref="LoadScriptPath"/> before launching.</summary>
    public string LoadScriptContent { get; }

    public string MainScriptPath { get; }

    public string PackagePath { get; }

    public string QuickLoginUin { get; }

    /// <summary>The environment variables the hook reads.</summary>
    public IReadOnlyDictionary<string, string> Environment => new Dictionary<string, string>
    {
        ["NAPCAT_PATCH_PACKAGE"] = PackagePath,
        ["NAPCAT_LOAD_PATH"] = LoadScriptPath,
        ["NAPCAT_INJECT_PATH"] = HookPath,
        ["NAPCAT_LAUNCHER_PATH"] = LauncherPath,
        ["NAPCAT_MAIN_PATH"] = ToForwardSlashes(MainScriptPath),
    };

    /// <summary>Argument string for <see cref="LauncherPath"/>.</summary>
    public string Arguments
    {
        get
        {
            var args = $"\"{QqExecutablePath}\" \"{HookPath}\"";

            if (!string.IsNullOrWhiteSpace(QuickLoginUin))
            {
                // "-q <uin>" is NapCat's quick-login switch; without it QQ shows a QR code.
                args += $" -q {QuickLoginUin.Trim()}";
            }

            return args;
        }
    }

    /// <summary>
    /// Builds a plan, or returns <c>null</c> when the bundled NapCat files are missing.
    /// </summary>
    public static NapCatLaunchPlan? TryCreate(
        RuntimePaths paths,
        string? qqExecutablePath,
        string quickLoginUin = "")
    {
        ArgumentNullException.ThrowIfNull(paths);

        if (!paths.HasNapCat || string.IsNullOrWhiteSpace(qqExecutablePath))
        {
            return null;
        }

        var mainForward = ToForwardSlashes(paths.NapCatMainScriptPath);

        // The generated loader is what QQ's Electron entry point imports.
        var loadScript =
            "(async () => {await import(\"file:///" + mainForward + "\")})()" + "\n";

        return new NapCatLaunchPlan(
            paths.NapCatLauncherPath,
            qqExecutablePath!,
            paths.NapCatHookPath,
            paths.NapCatDirectory,
            paths.NapCatLoadScriptPath,
            loadScript,
            paths.NapCatMainScriptPath,
            paths.NapCatPackagePath,
            (quickLoginUin ?? "").Trim());
    }

    /// <summary>Writes the generated loader that <c>loadNapCat.js</c> should contain.</summary>
    public void WriteLoadScript()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LoadScriptPath)!);

        // UTF-8 without BOM: the file is imported as an ES module, and a BOM would be a syntax error.
        File.WriteAllText(LoadScriptPath, LoadScriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string ToForwardSlashes(string path) => path.Replace('\\', '/');
}
