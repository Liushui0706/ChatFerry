using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using ChatFerry.App.Infrastructure;
using ChatFerry.Bridges;
using ChatFerry.Core.Autostart;
using ChatFerry.Core.Models;
using ChatFerry.Core.Runtime;
using ChatFerry.Core.Settings;

namespace ChatFerry.App.ViewModels;

/// <summary>
/// Backs the settings dialog. It edits a *clone* of the settings, so cancelling leaves the live
/// configuration untouched; <see cref="BuildResult"/> produces the object to persist on OK.
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _draft;
    private readonly RuntimeSupervisor _runtime;
    private readonly HttpClient _probeHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    private string _qqProbeResult = "未测试";
    private string _weChatProbeResult = "未测试";
    private string _runtimeSummary = "";

    public SettingsViewModel(AppSettings current, RuntimeSupervisor runtime)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(runtime);

        _draft = current.Clone();
        _draft.Normalize();
        _runtime = runtime;

        TestQQCommand = new AsyncRelayCommand(TestQQAsync);
        TestWeChatCommand = new AsyncRelayCommand(TestWeChatAsync);
        StartRuntimesCommand = new AsyncRelayCommand(StartRuntimesAsync);
        StopRuntimesCommand = new RelayCommand(StopRuntimes);
        RefreshRuntimeCommand = new RelayCommand(RefreshRuntimeRows);

        RuntimeRows = new ObservableCollection<RuntimeRowVm>();
        RefreshRuntimeRows();

        TargetAppOptions = new[]
        {
            new AppOptionVm(AppKind.QQ, "QQ"),
            new AppOptionVm(AppKind.WeChat, "微信"),
        };

        SelectedTargetApp = TargetAppOptions.FirstOrDefault(o => o.Kind == _draft.DefaultTargetApp)
                            ?? TargetAppOptions[0];
    }

    // --- Bundled frameworks --------------------------------------------

    public ObservableCollection<RuntimeRowVm> RuntimeRows { get; }

    public AsyncRelayCommand StartRuntimesCommand { get; }

    public RelayCommand StopRuntimesCommand { get; }

    public RelayCommand RefreshRuntimeCommand { get; }

    public string RuntimeSummary
    {
        get => _runtimeSummary;
        private set => SetField(ref _runtimeSummary, value);
    }

    public string RuntimeRoot => _runtime.Paths.Root;

    public bool AutoStartRuntimes
    {
        get => _draft.AutoStartRuntimes;
        set
        {
            if (_draft.AutoStartRuntimes == value)
            {
                return;
            }

            _draft.AutoStartRuntimes = value;
            OnPropertyChanged();
        }
    }

    public bool StartWeChatRuntime
    {
        get => _draft.StartWeChatRuntime;
        set
        {
            if (_draft.StartWeChatRuntime == value)
            {
                return;
            }

            _draft.StartWeChatRuntime = value;
            OnPropertyChanged();
        }
    }

    public bool StartNapCatRuntime
    {
        get => _draft.StartNapCatRuntime;
        set
        {
            if (_draft.StartNapCatRuntime == value)
            {
                return;
            }

            _draft.StartNapCatRuntime = value;
            OnPropertyChanged();
        }
    }

    public int WcfRpcPort
    {
        get => _draft.WcfRpcPort;
        set
        {
            var clamped = Math.Clamp(value, 1024, 65534);
            if (_draft.WcfRpcPort == clamped)
            {
                return;
            }

            _draft.WcfRpcPort = clamped;
            OnPropertyChanged();
        }
    }

    public string QqExecutablePath
    {
        get => _draft.QqExecutablePath;
        set
        {
            if (_draft.QqExecutablePath == value)
            {
                return;
            }

            _draft.QqExecutablePath = value ?? "";
            OnPropertyChanged();
        }
    }

    public string NapCatQuickLoginUin
    {
        get => _draft.NapCatQuickLoginUin;
        set
        {
            if (_draft.NapCatQuickLoginUin == value)
            {
                return;
            }

            _draft.NapCatQuickLoginUin = value ?? "";
            OnPropertyChanged();
        }
    }

    public string PythonExecutablePath
    {
        get => _draft.PythonExecutablePath;
        set
        {
            if (_draft.PythonExecutablePath == value)
            {
                return;
            }

            _draft.PythonExecutablePath = value ?? "";
            OnPropertyChanged();
        }
    }

    /// <summary>Detected QQNT path, shown so the user can see what NapCat will be launched against.</summary>
    public string DetectedQqPath =>
        RuntimeSupervisor.ResolveQqExecutable(
            string.IsNullOrWhiteSpace(_draft.QqExecutablePath) ? null : _draft.QqExecutablePath) ?? "（未检测到 QQNT）";

    private async Task StartRuntimesAsync()
    {
        RuntimeSummary = "正在启动…";
        RefreshRuntimeRows();

        try
        {
            // Use the *draft* settings so the user can try a port or path change before saving.
            var options = RuntimeStartOptions.FromSettings(_draft).WithAllEnabled();
            await _runtime.StartAllAsync(options).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            RuntimeSummary = $"启动异常：{ex.Message}";
            RefreshRuntimeRows();
            return;
        }

        RefreshRuntimeRows();
    }

    private void StopRuntimes()
    {
        _runtime.StopAll();
        RefreshRuntimeRows();
    }

    /// <summary>Re-reads the supervisor's statuses into the bindable rows.</summary>
    private void RefreshRuntimeRows()
    {
        RuntimeRows.Clear();

        foreach (var status in _runtime.AllStatuses)
        {
            RuntimeRows.Add(new RuntimeRowVm(status));
        }

        var running = _runtime.AllStatuses.Count(s => s.IsRunning);
        var bundled = _runtime.AllStatuses.Count(s => s.State != RuntimeState.NotBundled);

        RuntimeSummary = bundled == 0
            ? "未检测到随应用提供的框架（runtime 目录缺失）"
            : $"{running}/{bundled} 个组件正在运行";

        OnPropertyChanged(nameof(DetectedQqPath));
    }

    public AsyncRelayCommand TestQQCommand { get; }

    public AsyncRelayCommand TestWeChatCommand { get; }

    public IReadOnlyList<AppOptionVm> TargetAppOptions { get; }

    // --- Startup -------------------------------------------------------

    public bool AutoStart
    {
        get => _draft.AutoStart;
        set
        {
            if (_draft.AutoStart == value)
            {
                return;
            }

            _draft.AutoStart = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoStartCommandPreview));
        }
    }

    public bool StartMinimized
    {
        get => _draft.StartMinimized;
        set
        {
            if (_draft.StartMinimized == value)
            {
                return;
            }

            _draft.StartMinimized = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoStartCommandPreview));
        }
    }

    public bool MinimizeToTrayOnClose
    {
        get => _draft.MinimizeToTrayOnClose;
        set
        {
            if (_draft.MinimizeToTrayOnClose == value)
            {
                return;
            }

            _draft.MinimizeToTrayOnClose = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Shows the exact registry command line, so the user can see what autostart will do.</summary>
    public string AutoStartCommandPreview => AutoStartManager.BuildCommandLine(
        null,
        StartMinimized ? AutoStartManager.MinimizedArgument : "");

    // --- Bridges -------------------------------------------------------

    public string QQOneBotBaseUrl
    {
        get => _draft.QQOneBotBaseUrl;
        set
        {
            if (_draft.QQOneBotBaseUrl == value)
            {
                return;
            }

            _draft.QQOneBotBaseUrl = value ?? "";
            OnPropertyChanged();
        }
    }

    public string QQOneBotAccessToken
    {
        get => _draft.QQOneBotAccessToken;
        set
        {
            if (_draft.QQOneBotAccessToken == value)
            {
                return;
            }

            _draft.QQOneBotAccessToken = value ?? "";
            OnPropertyChanged();
        }
    }

    public string WeChatBridgeBaseUrl
    {
        get => _draft.WeChatBridgeBaseUrl;
        set
        {
            if (_draft.WeChatBridgeBaseUrl == value)
            {
                return;
            }

            _draft.WeChatBridgeBaseUrl = value ?? "";
            OnPropertyChanged();
        }
    }

    public bool UseMockBridge
    {
        get => _draft.UseMockBridge;
        set
        {
            if (_draft.UseMockBridge == value)
            {
                return;
            }

            _draft.UseMockBridge = value;
            OnPropertyChanged();
        }
    }

    public string QQProbeResult
    {
        get => _qqProbeResult;
        private set => SetField(ref _qqProbeResult, value);
    }

    public string WeChatProbeResult
    {
        get => _weChatProbeResult;
        private set => SetField(ref _weChatProbeResult, value);
    }

    // --- Forwarding ----------------------------------------------------

    public bool InheritSelfIdentity
    {
        get => _draft.InheritSelfIdentity;
        set
        {
            if (_draft.InheritSelfIdentity == value)
            {
                return;
            }

            _draft.InheritSelfIdentity = value;
            OnPropertyChanged();
        }
    }

    public bool ConfirmBeforeSend
    {
        get => _draft.ConfirmBeforeSend;
        set
        {
            if (_draft.ConfirmBeforeSend == value)
            {
                return;
            }

            _draft.ConfirmBeforeSend = value;
            OnPropertyChanged();
        }
    }

    public string ForwardTitle
    {
        get => _draft.ForwardTitle;
        set
        {
            if (_draft.ForwardTitle == value)
            {
                return;
            }

            _draft.ForwardTitle = value ?? "";
            OnPropertyChanged();
        }
    }

    public int MessageFetchLimit
    {
        get => _draft.MessageFetchLimit;
        set
        {
            var clamped = Math.Clamp(value, 10, 2000);
            if (_draft.MessageFetchLimit == clamped)
            {
                return;
            }

            _draft.MessageFetchLimit = clamped;
            OnPropertyChanged();
        }
    }

    public AppOptionVm SelectedTargetApp
    {
        get => TargetAppOptions.FirstOrDefault(o => o.Kind == _draft.DefaultTargetApp) ?? TargetAppOptions[0];
        set
        {
            if (value is null || _draft.DefaultTargetApp == value.Kind)
            {
                return;
            }

            _draft.DefaultTargetApp = value.Kind;
            OnPropertyChanged();
        }
    }

    // --- Actions -------------------------------------------------------

    private async Task TestQQAsync()
    {
        QQProbeResult = "测试中…";
        QQProbeResult = await ProbeAsync(new OneBot11Bridge(_draft.QQOneBotBaseUrl, _draft.QQOneBotAccessToken, _probeHttp))
            .ConfigureAwait(true);
    }

    private async Task TestWeChatAsync()
    {
        WeChatProbeResult = "测试中…";
        WeChatProbeResult = await ProbeAsync(new WeChatHttpBridge(_draft.WeChatBridgeBaseUrl, _probeHttp))
            .ConfigureAwait(true);
    }

    private static async Task<string> ProbeAsync(IClientBridge bridge)
    {
        try
        {
            var status = await bridge.ProbeAsync().ConfigureAwait(true);
            return status.Online
                ? $"✅ {status.Detail}"
                : $"❌ {status.Detail}";
        }
        catch (Exception ex)
        {
            return $"❌ {ex.Message}";
        }
    }

    /// <summary>The settings to persist once the user confirms.</summary>
    public AppSettings BuildResult()
    {
        var result = _draft.Clone();
        result.Normalize();
        return result;
    }
}
