namespace ChatFerry.Core.Runtime;

/// <summary>Lifecycle state of one bundled framework.</summary>
public enum RuntimeState
{
    /// <summary>The runtime payload is not present next to the app.</summary>
    NotBundled,

    Stopped,

    Running,

    /// <summary>Start was attempted and failed; <c>Detail</c> explains why.</summary>
    Failed,
}

/// <summary>What the UI shows for one framework.</summary>
public sealed record RuntimeStatus(string Id, string DisplayName, RuntimeState State, string Detail, string Location)
{
    public bool IsRunning => State == RuntimeState.Running;

    public bool IsUsable => State is RuntimeState.Running or RuntimeState.Stopped;

    public static RuntimeStatus NotBundled(string id, string name, string location) =>
        new(id, name, RuntimeState.NotBundled, "未随应用提供", location);

    public static RuntimeStatus Stopped(string id, string name, string location) =>
        new(id, name, RuntimeState.Stopped, "未启动", location);

    public static RuntimeStatus Running(string id, string name, string detail, string location) =>
        new(id, name, RuntimeState.Running, detail, location);

    public static RuntimeStatus Failed(string id, string name, string detail, string location) =>
        new(id, name, RuntimeState.Failed, detail, location);
}

/// <summary>Knobs for one "start everything" pass.</summary>
public sealed class RuntimeStartOptions
{
    /// <summary>Port the wcferry RPC host listens on. wcferry also binds <c>port + 1</c>.</summary>
    public int WcfRpcPort { get; set; } = 10090;

    /// <summary>Port our own HTTP shim listens on.</summary>
    public int BridgePort { get; set; } = 10089;

    /// <summary>Launch the WeChat side (wcferry + shim).</summary>
    public bool StartWeChat { get; set; } = true;

    /// <summary>Launch NapCat so the QQ side is reachable.</summary>
    public bool StartNapCat { get; set; } = true;

    /// <summary>Override for QQ.exe; <c>null</c> means look it up in the registry.</summary>
    public string? QqExecutablePath { get; set; }

    /// <summary>Optional QQ number for NapCat quick login; empty means QR-code login.</summary>
    public string QuickLoginUin { get; set; } = "";

    /// <summary>Override for the Python interpreter used to run the bridge.</summary>
    public string? PythonExecutablePath { get; set; }

    /// <summary>Builds the options described by the current settings.</summary>
    public static RuntimeStartOptions FromSettings(Settings.AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return new RuntimeStartOptions
        {
            WcfRpcPort = settings.WcfRpcPort,
            BridgePort = settings.ResolveBridgePort(),
            StartWeChat = settings.StartWeChatRuntime,
            StartNapCat = settings.StartNapCatRuntime,
            QqExecutablePath = string.IsNullOrWhiteSpace(settings.QqExecutablePath) ? null : settings.QqExecutablePath,
            QuickLoginUin = settings.NapCatQuickLoginUin,
            PythonExecutablePath = string.IsNullOrWhiteSpace(settings.PythonExecutablePath) ? null : settings.PythonExecutablePath,
        };
    }

    /// <summary>A copy with every component enabled, for the settings window's "start" button.</summary>
    public RuntimeStartOptions WithAllEnabled()
    {
        var copy = (RuntimeStartOptions)MemberwiseClone();
        copy.StartWeChat = true;
        copy.StartNapCat = true;
        return copy;
    }
}

/// <summary>Identifiers used for the three managed components.</summary>
public static class RuntimeIds
{
    public const string Wcferry = "wcferry";
    public const string Bridge = "bridge";
    public const string NapCat = "napcat";
}
