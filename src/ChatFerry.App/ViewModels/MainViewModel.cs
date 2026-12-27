using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ChatFerry.App.Infrastructure;
using ChatFerry.Bridges;
using ChatFerry.Core.Models;
using ChatFerry.Core.Packing;
using ChatFerry.Core.Settings;

namespace ChatFerry.App.ViewModels;

/// <summary>
/// Drives the whole window: pick a source app and conversation, multi-select messages, pack them
/// into a merged record, then forward that record into the *other* app.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    private readonly SettingsStore _store;
    private readonly Dictionary<AppKind, IClientBridge> _bridges;
    private readonly Dictionary<AppKind, SelfProfile> _self = new();

    private AppSettings _settings;

    private AppOptionVm? _selectedSourceApp;
    private AppOptionVm? _selectedTargetApp;
    private SessionItemVm? _selectedSession;
    private SessionItemVm? _targetSession;
    private PackedRecord? _packed;
    private string _statusMessage = "就绪";
    private bool _isBusy;
    private bool _inheritSelfIdentity;
    private string _weChatStatus = "未检测";
    private string _qqStatus = "未检测";

    public MainViewModel(SettingsStore store, AppSettings settings)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        // Offer QQ first so the most common direction (WeChat -> QQ) is one click away.
        AppOptions = new ObservableCollection<AppOptionVm>
        {
            new(AppKind.QQ, "QQ"),
            new(AppKind.WeChat, "微信"),
        };

        _bridges = BridgeFactory.CreateAll(_settings).ToDictionary(kv => kv.Key, kv => kv.Value);

        _inheritSelfIdentity = _settings.InheritSelfIdentity;
        _selectedSourceApp = AppOptions.First(o => o.Kind == AppKind.WeChat);
        _selectedTargetApp = AppOptions.First(o => o.Kind == _settings.DefaultTargetApp);

        Sessions = new ObservableCollection<SessionItemVm>();
        TargetSessions = new ObservableCollection<SessionItemVm>();
        Messages = new ObservableCollection<MessageItemVm>();
        PackedPreview = new ObservableCollection<PackedPreviewItemVm>();

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        PackCommand = new AsyncRelayCommand(PackAsync, () => SelectedCount > 0);
        SendCommand = new AsyncRelayCommand(SendAsync, () => HasPacked && TargetSession is not null && !IsBusy);
        SelectAllCommand = new RelayCommand(() => SetSelection(true), () => Messages.Count > 0);
        ClearSelectionCommand = new RelayCommand(() => SetSelection(false), () => SelectedCount > 0);
    }

    /// <summary>Supplied by the window so the view model can ask before sending.</summary>
    public Func<string, bool>? ConfirmHandler { get; set; }

    // ---------------------------------------------------------------------
    // Bindable state
    // ---------------------------------------------------------------------

    public ObservableCollection<AppOptionVm> AppOptions { get; }

    public ObservableCollection<SessionItemVm> Sessions { get; }

    public ObservableCollection<SessionItemVm> TargetSessions { get; }

    public ObservableCollection<MessageItemVm> Messages { get; }

    public ObservableCollection<PackedPreviewItemVm> PackedPreview { get; }

    public AsyncRelayCommand RefreshCommand { get; }

    public AsyncRelayCommand PackCommand { get; }

    public AsyncRelayCommand SendCommand { get; }

    public RelayCommand SelectAllCommand { get; }

    public RelayCommand ClearSelectionCommand { get; }

    public AppSettings Settings => _settings;

    public AppOptionVm? SelectedSourceApp
    {
        get => _selectedSourceApp;
        set
        {
            if (SetField(ref _selectedSourceApp, value))
            {
                // Switching the source invalidates the current message list and pack.
                ClearPack();
                Messages.Clear();
                OnPropertyChanged(nameof(SelectedCount));
                RaiseCommandStates();
                FireAndForget(LoadSessionsAsync, "加载会话失败");
            }
        }
    }

    public AppOptionVm? SelectedTargetApp
    {
        get => _selectedTargetApp;
        set
        {
            if (SetField(ref _selectedTargetApp, value))
            {
                TargetSession = null;
                OnPropertyChanged(nameof(TargetIdentityText));
                OnPropertyChanged(nameof(SendButtonText));
                RaiseCommandStates();
                FireAndForget(LoadTargetSessionsAsync, "加载目标会话失败");
            }
        }
    }

    public SessionItemVm? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (SetField(ref _selectedSession, value))
            {
                ClearPack();
                RaiseCommandStates();
                FireAndForget(LoadMessagesAsync, "加载消息失败");
            }
        }
    }

    public SessionItemVm? TargetSession
    {
        get => _targetSession;
        set
        {
            if (SetField(ref _targetSession, value))
            {
                RaiseCommandStates();
                OnPropertyChanged(nameof(SendButtonText));
            }
        }
    }

    /// <summary>
    /// The identity option the user picked. Changing it re-labels the preview and is applied when
    /// the record is converted for the target app.
    /// </summary>
    public bool InheritSelfIdentity
    {
        get => _inheritSelfIdentity;
        set
        {
            if (SetField(ref _inheritSelfIdentity, value))
            {
                OnPropertyChanged(nameof(TargetIdentityText));
                RaiseCommandStates();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string WeChatStatus
    {
        get => _weChatStatus;
        private set => SetField(ref _weChatStatus, value);
    }

    public string QQStatus
    {
        get => _qqStatus;
        private set => SetField(ref _qqStatus, value);
    }

    public int SelectedCount => Messages.Count(m => m.IsSelected);

    public bool HasPacked => _packed is not null;

    /// <summary>Inverse of <see cref="HasPacked"/>, used to toggle the empty-state hint.</summary>
    public bool HasNoPacked => _packed is null;

    public string PackedTitle => _packed?.Title ?? "";

    public string PackedCountText => _packed is null ? "" : $"共 {_packed.Count} 条";

    public string PackedSummary => _packed?.Summary ?? "";

    /// <summary>Explains, in plain words, whose name and avatar the forwarded card will carry.</summary>
    public string TargetIdentityText
    {
        get
        {
            var target = SelectedTargetApp?.Kind ?? AppKind.QQ;

            if (!InheritSelfIdentity)
            {
                return "转发身份：保留原发送人的昵称";
            }

            _self.TryGetValue(target, out var profile);
            var name = profile is null ? "当前账号" : profile.EffectiveName();
            return $"转发身份：{name}（继承{LabelOf(target)}的昵称和头像）";
        }
    }

    public string SendButtonText
    {
        get
        {
            var target = SelectedTargetApp?.Kind ?? AppKind.QQ;
            var crossApp = _packed is not null && _packed.SourceApp != target;
            var verb = crossApp ? "跨应用转发到" : "转发到";
            return $"{verb} {LabelOf(target)}";
        }
    }

    // ---------------------------------------------------------------------
    // Loading
    // ---------------------------------------------------------------------

    public async Task InitializeAsync()
    {
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Re-probes both bridges and reloads every list.</summary>
    public async Task RefreshAsync()
    {
        IsBusy = true;
        StatusMessage = "正在连接…";

        try
        {
            await ProbeAllAsync().ConfigureAwait(true);
            await LoadIdentitiesAsync().ConfigureAwait(true);
            await LoadSessionsAsync().ConfigureAwait(true);
            await LoadTargetSessionsAsync().ConfigureAwait(true);

            StatusMessage = BuildRefreshSummary();
        }
        catch (Exception ex)
        {
            StatusMessage = $"刷新失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ProbeAllAsync()
    {
        var wechat = await _bridges[AppKind.WeChat].ProbeAsync().ConfigureAwait(true);
        WeChatStatus = wechat.Online ? "在线" : $"离线：{wechat.Detail}";

        var qq = await _bridges[AppKind.QQ].ProbeAsync().ConfigureAwait(true);
        QQStatus = qq.Online ? "在线" : $"离线：{qq.Detail}";
    }

    private async Task LoadIdentitiesAsync()
    {
        foreach (var app in new[] { AppKind.WeChat, AppKind.QQ })
        {
            try
            {
                _self[app] = await _bridges[app].GetSelfAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                StatusMessage = $"读取 {LabelOf(app)} 账号信息失败：{ex.Message}";
            }
        }

        OnPropertyChanged(nameof(TargetIdentityText));
    }

    private async Task LoadSessionsAsync()
    {
        var app = SelectedSourceApp?.Kind ?? AppKind.WeChat;
        var bridge = _bridges[app];

        var sessions = await bridge.GetSessionsAsync().ConfigureAwait(true);

        Sessions.Clear();
        foreach (var session in sessions)
        {
            Sessions.Add(new SessionItemVm(session));
        }

        if (Sessions.Count == 0 && bridge.LastError.Length > 0)
        {
            StatusMessage = $"{LabelOf(app)} 会话读取失败：{bridge.LastError}";
        }

        SelectedSession = Sessions.FirstOrDefault();
    }

    private async Task LoadTargetSessionsAsync()
    {
        var app = SelectedTargetApp?.Kind ?? AppKind.QQ;
        var bridge = _bridges[app];

        var sessions = await bridge.GetSessionsAsync().ConfigureAwait(true);

        TargetSessions.Clear();
        foreach (var session in sessions)
        {
            TargetSessions.Add(new SessionItemVm(session));
        }

        TargetSession = TargetSessions.FirstOrDefault();
        OnPropertyChanged(nameof(TargetIdentityText));
        OnPropertyChanged(nameof(SendButtonText));
    }

    private async Task LoadMessagesAsync()
    {
        var session = SelectedSession;
        if (session is null)
        {
            Messages.Clear();
            OnPropertyChanged(nameof(SelectedCount));
            RaiseCommandStates();
            return;
        }

        var bridge = _bridges[session.Session.App];

        IsBusy = true;
        try
        {
            var messages = await bridge
                .GetMessagesAsync(session.Session, _settings.MessageFetchLimit)
                .ConfigureAwait(true);

            foreach (var existing in Messages)
            {
                existing.PropertyChanged -= OnMessageItemChanged;
            }

            Messages.Clear();
            foreach (var message in messages)
            {
                var item = new MessageItemVm(message);
                item.PropertyChanged += OnMessageItemChanged;
                Messages.Add(item);
            }

            if (Messages.Count == 0 && bridge.LastError.Length > 0)
            {
                StatusMessage = $"消息读取失败：{bridge.LastError}";
            }
            else if (Messages.Count == 0)
            {
                StatusMessage = "该会话暂无可用消息（桥接只保留最近收到的记录）";
            }
            else
            {
                StatusMessage = $"已加载 {Messages.Count} 条消息，勾选后打包转发";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"消息读取失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(SelectedCount));
            RaiseCommandStates();
        }
    }

    // ---------------------------------------------------------------------
    // Selection
    // ---------------------------------------------------------------------

    private void OnMessageItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MessageItemVm.IsSelected))
        {
            OnPropertyChanged(nameof(SelectedCount));
            RaiseCommandStates();
        }
    }

    private void SetSelection(bool selected)
    {
        foreach (var item in Messages)
        {
            item.IsSelected = selected;
        }
    }

    // ---------------------------------------------------------------------
    // Pack
    // ---------------------------------------------------------------------

    private Task PackAsync()
    {
        var selected = Messages.Where(m => m.IsSelected).Select(m => m.Message).ToList();

        if (selected.Count == 0)
        {
            StatusMessage = "请先勾选要打包的消息";
            return Task.CompletedTask;
        }

        var app = SelectedSourceApp?.Kind ?? AppKind.WeChat;
        _self.TryGetValue(app, out var self);

        var isGroup = SelectedSession?.Session.IsGroup ?? false;
        var title = _settings.ForwardTitle.Length > 0 ? _settings.ForwardTitle : null;

        _packed = RecordPacker.Pack(
            selected,
            app,
            self ?? new SelfProfile { App = app },
            isGroup,
            title);

        PackedPreview.Clear();
        foreach (var item in _packed.Items)
        {
            PackedPreview.Add(new PackedPreviewItemVm(item));
        }

        OnPropertyChanged(nameof(HasPacked));
        OnPropertyChanged(nameof(HasNoPacked));
        OnPropertyChanged(nameof(PackedTitle));
        OnPropertyChanged(nameof(PackedCountText));
        OnPropertyChanged(nameof(PackedSummary));
        OnPropertyChanged(nameof(SendButtonText));

        RaiseCommandStates();

        StatusMessage = $"已打包 {_packed.Count} 条，选择目标应用后转发";
        return Task.CompletedTask;
    }

    private void ClearPack()
    {
        if (_packed is null)
        {
            return;
        }

        _packed = null;
        PackedPreview.Clear();

        OnPropertyChanged(nameof(HasPacked));
        OnPropertyChanged(nameof(HasNoPacked));
        OnPropertyChanged(nameof(PackedTitle));
        OnPropertyChanged(nameof(PackedCountText));
        OnPropertyChanged(nameof(PackedSummary));
        OnPropertyChanged(nameof(SendButtonText));
        RaiseCommandStates();
    }

    // ---------------------------------------------------------------------
    // Send
    // ---------------------------------------------------------------------

    private async Task SendAsync()
    {
        var packed = _packed;
        var target = TargetSession;

        if (packed is null || target is null)
        {
            StatusMessage = "请先打包并选择目标会话";
            return;
        }

        var targetApp = target.Session.App;
        var bridge = _bridges[targetApp];

        var prompt = new StringBuilder()
            .AppendLine($"确认把 {packed.Count} 条记录转发到 {LabelOf(targetApp)} 的「{target.DisplayName}」吗？")
            .AppendLine()
            .AppendLine(InheritSelfIdentity
                ? "身份：继承当前软件的昵称和头像"
                : "身份：保留原发送人昵称")
            .ToString();

        if (_settings.ConfirmBeforeSend && ConfirmHandler is { } confirm && !confirm(prompt))
        {
            StatusMessage = "已取消发送";
            return;
        }

        IsBusy = true;
        StatusMessage = "正在发送…";

        try
        {
            var options = new ForwardOptions
            {
                IdentityMode = InheritSelfIdentity
                    ? ForwardIdentityMode.InheritSelf
                    : ForwardIdentityMode.PreserveOriginal,
            };

            var result = await bridge
                .SendPackedRecordAsync(packed, target.Session, options)
                .ConfigureAwait(true);

            if (!result.Ok)
            {
                StatusMessage = $"发送失败：{result.Error}";
                return;
            }

            var where = $"{LabelOf(targetApp)} · {target.DisplayName}";
            var what = DescribeStrategy(result.Strategy, packed.Count);
            var note = string.IsNullOrWhiteSpace(result.Note) ? "" : $" {result.Note}";

            StatusMessage = $"已发送到 {where}：{what}。{note}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"发送失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
            RaiseCommandStates();
        }
    }

    private static string DescribeStrategy(SendStrategy strategy, int count) => strategy switch
    {
        SendStrategy.MergeForwardCard => $"{count} 条合并转发记录",
        SendStrategy.TextFallback => "文本消息（合并转发不可用）",
        SendStrategy.FileFallback => "文件（合并转发不可用）",
        _ => "模拟发送（未真正发出）",
    };

    // ---------------------------------------------------------------------
    // Settings changes
    // ---------------------------------------------------------------------

    /// <summary>
    /// Applies settings that changed in the settings window. Bridges are rebuilt only when an
    /// endpoint or the mock flag actually changed, so a plain autostart toggle costs no reconnect.
    /// </summary>
    public async Task ApplySettingsAsync(AppSettings updated)
    {
        ArgumentNullException.ThrowIfNull(updated);

        var needsRebuild =
            updated.UseMockBridge != _settings.UseMockBridge ||
            !string.Equals(updated.QQOneBotBaseUrl, _settings.QQOneBotBaseUrl, StringComparison.Ordinal) ||
            !string.Equals(updated.QQOneBotAccessToken, _settings.QQOneBotAccessToken, StringComparison.Ordinal) ||
            !string.Equals(updated.WeChatBridgeBaseUrl, _settings.WeChatBridgeBaseUrl, StringComparison.Ordinal);

        _settings = updated;
        _inheritSelfIdentity = updated.InheritSelfIdentity;
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(InheritSelfIdentity));
        OnPropertyChanged(nameof(TargetIdentityText));

        if (needsRebuild)
        {
            var rebuilt = BridgeFactory.CreateAll(_settings);
            foreach (var kv in rebuilt)
            {
                _bridges[kv.Key] = kv.Value;
            }

            StatusMessage = "已切换桥接配置，正在重新连接…";
            await RefreshAsync().ConfigureAwait(true);
        }
        else
        {
            RaiseCommandStates();
        }
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private string BuildRefreshSummary()
    {
        var parts = new List<string>();

        if (Sessions.Count > 0)
        {
            parts.Add($"来源会话 {Sessions.Count} 个");
        }

        if (Messages.Count > 0)
        {
            parts.Add($"消息 {Messages.Count} 条");
        }

        if (TargetSessions.Count > 0)
        {
            parts.Add($"目标会话 {TargetSessions.Count} 个");
        }

        return parts.Count > 0 ? $"就绪 · {string.Join(" · ", parts)}" : "就绪 · 未读取到会话，请检查桥接状态";
    }

    private static string LabelOf(AppKind app) => app == AppKind.WeChat ? "微信" : "QQ";

    private void RaiseCommandStates()
    {
        RefreshCommand.RaiseCanExecuteChanged();
        PackCommand.RaiseCanExecuteChanged();
        SendCommand.RaiseCanExecuteChanged();
        SelectAllCommand.RaiseCanExecuteChanged();
        ClearSelectionCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Runs UI-triggered work without letting an exception escape an event handler.</summary>
    private void FireAndForget(Func<Task> work, string failurePrefix)
    {
        _ = RunGuardedAsync(work, failurePrefix);
    }

    private async Task RunGuardedAsync(Func<Task> work, string failurePrefix)
    {
        try
        {
            await work().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusMessage = $"{failurePrefix}：{ex.Message}";
        }
    }
}
