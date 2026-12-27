using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using ChatFerry.App.Infrastructure;
using ChatFerry.Bridges;
using ChatFerry.Core.Autostart;
using ChatFerry.Core.Models;
using ChatFerry.Core.Settings;

namespace ChatFerry.App.ViewModels;

/// <summary>
/// Backs the settings dialog. It edits a *clone* of the settings, so cancelling leaves the live
/// configuration untouched; <see cref="BuildResult"/> produces the object to persist on OK.
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _draft;
    private readonly HttpClient _probeHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    private string _qqProbeResult = "未测试";
    private string _weChatProbeResult = "未测试";

    public SettingsViewModel(AppSettings current)
    {
        ArgumentNullException.ThrowIfNull(current);

        _draft = current.Clone();
        _draft.Normalize();

        TestQQCommand = new AsyncRelayCommand(TestQQAsync);
        TestWeChatCommand = new AsyncRelayCommand(TestWeChatAsync);

        TargetAppOptions = new[]
        {
            new AppOptionVm(AppKind.QQ, "QQ"),
            new AppOptionVm(AppKind.WeChat, "微信"),
        };

        SelectedTargetApp = TargetAppOptions.FirstOrDefault(o => o.Kind == _draft.DefaultTargetApp)
                            ?? TargetAppOptions[0];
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
