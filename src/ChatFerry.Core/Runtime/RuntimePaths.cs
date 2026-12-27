using System.IO;

namespace ChatFerry.Core.Runtime;

/// <summary>
/// Where the bundled frameworks live. The <c>runtime</c> folder ships next to the executable, so
/// the app is relocatable: move the folder and everything still resolves.
/// </summary>
public sealed class RuntimePaths
{
    /// <summary>Folder name of the bundled payload, relative to the app directory.</summary>
    public const string RuntimeFolderName = "runtime";

    public RuntimePaths(string rootDirectory)
    {
        Root = Path.GetFullPath(
            string.IsNullOrWhiteSpace(rootDirectory) ? DefaultRoot() : rootDirectory);
    }

    /// <summary>The <c>runtime</c> folder.</summary>
    public string Root { get; }

    // --- NapCat ---------------------------------------------------------

    public string NapCatDirectory => Path.Combine(Root, "napcat");

    public string NapCatLauncherPath => Path.Combine(NapCatDirectory, "NapCatWinBootMain.exe");

    public string NapCatHookPath => Path.Combine(NapCatDirectory, "NapCatWinBootHook.dll");

    /// <summary>The <c>qqnt.json</c> that patches QQ's package metadata.</summary>
    public string NapCatPackagePath => Path.Combine(NapCatDirectory, "qqnt.json");

    /// <summary>The tiny ESM entry loader NapCat writes and QQ's Electron imports.</summary>
    public string NapCatLoadScriptPath => Path.Combine(NapCatDirectory, "loadNapCat.js");

    public string NapCatMainScriptPath => Path.Combine(NapCatDirectory, "napcat.mjs");

    // --- wcferry --------------------------------------------------------

    public string WcferryDirectory => Path.Combine(Root, "wcferry");

    /// <summary>The injector / RPC host (<c>wcf.exe start &lt;port&gt;</c>).</summary>
    public string WcfExecutablePath => Path.Combine(WcferryDirectory, "wcf.exe");

    // --- our bridge -----------------------------------------------------

    public string BridgeDirectory => Path.Combine(Root, "bridge");

    public string BridgeScriptPath => Path.Combine(BridgeDirectory, "wcferry_http_bridge.py");

    // --- presence checks ------------------------------------------------

    public bool HasNapCat =>
        File.Exists(NapCatLauncherPath) &&
        File.Exists(NapCatHookPath) &&
        File.Exists(NapCatMainScriptPath) &&
        File.Exists(NapCatPackagePath);

    public bool HasWcferry => File.Exists(WcfExecutablePath);

    public bool HasBridge => File.Exists(BridgeScriptPath);

    /// <summary>True when at least one bundled framework is present.</summary>
    public bool HasAny => HasNapCat || HasWcferry || HasBridge;

    /// <summary>The default location: <c>runtime</c> beside the executable.</summary>
    public static string DefaultRoot() => Path.Combine(AppContext.BaseDirectory, RuntimeFolderName);

    public static RuntimePaths Default() => new(DefaultRoot());

    /// <summary>
    /// Resolves the runtime folder for a published app, which may be a single-file build where
    /// <see cref="AppContext.BaseDirectory"/> is an extraction directory rather than the .exe's
    /// own folder. Checks the directory of the running executable first, then the base directory.
    /// </summary>
    public static RuntimePaths Resolve()
    {
        var processDir = Environment.ProcessPath is { Length: > 0 } exe
            ? Path.GetDirectoryName(exe)
            : null;

        if (!string.IsNullOrEmpty(processDir))
        {
            var besideExe = Path.Combine(processDir!, RuntimeFolderName);
            if (Directory.Exists(besideExe))
            {
                return new RuntimePaths(besideExe);
            }
        }

        return Default();
    }
}
