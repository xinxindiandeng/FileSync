using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Formatting;
using FileSync.Ui.Core.Mvvm;
using FileSync.Ui.Core.State;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 外壳：负责导航、全局状态摘要、以及把"服务事件"翻译成页面刷新。
/// 页面自己的数据逻辑留在各自 ViewModel，外壳不越界（§20.8）。
/// </summary>
public sealed class ShellViewModel : ObservableObject, IAsyncDisposable
{
    private readonly Dictionary<string, PageViewModel> _pages;
    private readonly CancellationTokenSource _cts = new();
    private PageViewModel _currentPage;
    private PageState _state = PageState.Connecting;
    private string _bannerText = string.Empty;
    private string _daemonVersion = string.Empty;
    private string _lastConnectedText = "尚未连接";
    private int _conflictCount;

    public ShellViewModel() : this(new SyncClient())
    {
    }

    /// <summary>测试/渲染接缝：注入一个已预置快照的门面（见 SyncClient 的同名重载）。</summary>
    internal ShellViewModel(SyncClient client)
    {
        Client = client;

        Overview = new OverviewViewModel(Client);
        Files = new FilesViewModel(Client);
        SyncPlan = new SyncPlanViewModel(Client);
        Conflicts = new ConflictsViewModel(Client);
        Peers = new PeersViewModel(Client);
        Permissions = new PermissionsViewModel(Client);
        Activity = new ActivityViewModel(Client);
        Settings = new SettingsViewModel(Client);

        _pages = new[]
        {
            (PageViewModel)Overview,
            Files,
            SyncPlan,
            Conflicts,
            Peers,
            Permissions,
            Activity,
            Settings,
        }.ToDictionary(p => p.Key, p => p);

        _currentPage = Overview;

        NavigateCommand = new RelayCommand<string>(Navigate);
        StartServiceCommand = new AsyncRelayCommand(StartServiceAsync);
        RetryCommand = new RelayCommand(() =>
        {
            BannerText = "正在重新连接…";
            Client.Reconnect();
        });

        // 概览页"查看全部"只是导航，页面不需要知道外壳结构。
        Overview.NavigateRequested += Navigate;

        Client.Changed += OnSnapshotChanged;
        Client.StateChanged += OnStateChanged;
    }

    /// <summary>服务门面，视图层仅用于窗口关闭时释放。</summary>
    public SyncClient Client { get; }

    public OverviewViewModel Overview { get; }
    public FilesViewModel Files { get; }
    public SyncPlanViewModel SyncPlan { get; }
    public ConflictsViewModel Conflicts { get; }
    public PeersViewModel Peers { get; }
    public PermissionsViewModel Permissions { get; }
    public ActivityViewModel Activity { get; }
    public SettingsViewModel Settings { get; }

    public RelayCommand<string> NavigateCommand { get; }
    public AsyncRelayCommand StartServiceCommand { get; }
    public RelayCommand RetryCommand { get; }

    /// <summary>当前页。视图用 DataTemplate 自动选择对应 View。</summary>
    public PageViewModel CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (!SetProperty(ref _currentPage, value))
            {
                return;
            }

            OnPropertyChanged(nameof(CurrentPageKey));
            OnPropertyChanged(nameof(CurrentTitle));
            OnPropertyChanged(nameof(IsOverviewActive));
            OnPropertyChanged(nameof(IsFilesActive));
            OnPropertyChanged(nameof(IsSyncPlanActive));
            OnPropertyChanged(nameof(IsConflictsActive));
            OnPropertyChanged(nameof(IsPeersActive));
            OnPropertyChanged(nameof(IsPermissionsActive));
            OnPropertyChanged(nameof(IsActivityActive));
            OnPropertyChanged(nameof(IsSettingsActive));
        }
    }

    public string CurrentPageKey => CurrentPage.Key;
    public string CurrentTitle => CurrentPage.Title;

    // 侧栏高亮。用布尔值换掉 XAML 里的比较转换器：
    // 属性名本身就能表达意图，编译绑定也能在构建期检查。
    public bool IsOverviewActive => CurrentPageKey == "overview";
    public bool IsFilesActive => CurrentPageKey == "files";
    public bool IsSyncPlanActive => CurrentPageKey == "plan";
    public bool IsConflictsActive => CurrentPageKey == "conflicts";
    public bool IsPeersActive => CurrentPageKey == "peers";
    public bool IsPermissionsActive => CurrentPageKey == "permissions";
    public bool IsActivityActive => CurrentPageKey == "activity";
    public bool IsSettingsActive => CurrentPageKey == "settings";

    /// <summary>全局五态。视图据此决定显示内容、骨架还是降级页。</summary>
    public PageState State
    {
        get => _state;
        private set
        {
            if (!SetProperty(ref _state, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ShowContent));
            OnPropertyChanged(nameof(ShowConnecting));
            OnPropertyChanged(nameof(ShowDaemonDown));
            OnPropertyChanged(nameof(ShowIncompatible));
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(IsServiceOnline));
            OnPropertyChanged(nameof(IsServiceOffline));
        }
    }

    public bool ShowContent => State is PageState.Ready or PageState.Empty or PageState.Error;
    public bool ShowConnecting => State == PageState.Connecting;
    public bool ShowDaemonDown => State == PageState.DaemonDown;
    public bool ShowIncompatible => State == PageState.Incompatible;

    /// <summary>侧栏绿点：只有真正有数据时才显示"在线"。</summary>
    public bool IsServiceOnline => ShowContent;
    public bool IsServiceOffline => !IsServiceOnline;

    public string StateText => PageStateMachine.Explain(State);
    public string BannerText
    {
        get => _bannerText;
        private set
        {
            if (SetProperty(ref _bannerText, value))
            {
                OnPropertyChanged(nameof(HasBanner));
            }
        }
    }
    public bool HasBanner => !string.IsNullOrEmpty(BannerText);
    /// <summary>侧栏版本号。拿不到时就留空，不画"占位破折号"（见设备卡的同一条规则）。</summary>
    public string DaemonVersion
    {
        get => _daemonVersion;
        private set
        {
            if (SetProperty(ref _daemonVersion, value))
            {
                OnPropertyChanged(nameof(HasDaemonVersion));
            }
        }
    }

    public bool HasDaemonVersion => !string.IsNullOrEmpty(_daemonVersion);
    public string LastConnectedText { get => _lastConnectedText; private set => SetProperty(ref _lastConnectedText, value); }

    /// <summary>daemon 未运行时的底层原因（握手失败、管道错误等）；为空表示没有可展示的细节。</summary>
    public string LastErrorText => Client.LastError ?? string.Empty;
    public bool HasLastError => LastErrorText.Length > 0;

    /// <summary>冲突角标数字。</summary>
    public int ConflictCount
    {
        get => _conflictCount;
        private set
        {
            if (!SetProperty(ref _conflictCount, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ConflictBadge));
            OnPropertyChanged(nameof(HasConflicts));
        }
    }

    public string ConflictBadge => ConflictCount > 99 ? "99+" : ConflictCount.ToString();
    public bool HasConflicts => ConflictCount > 0;

    /// <summary>启动连接循环并做首次刷新。</summary>
    public void Start()
    {
        Client.Start(_cts.Token);
        RefreshAll();
    }

    /// <summary>返回 true 表示已尝试拉起服务进程。</summary>
    public bool TryStartDaemon()
    {
        var started = DaemonLauncher.TryStart(out var message);
        BannerText = message;
        return started;
    }

    /// <summary>刷新当前页与全局摘要。</summary>
    public void RefreshAll()
    {
        var snapshot = Client.Snapshot();
        ConflictCount = snapshot.Conflicts.Count;
        DaemonVersion = snapshot.Status?.DaemonVersion ?? string.Empty;
        LastConnectedText = snapshot.LastConnectedAt is { } at
            ? $"上次连接：{Formatters.Relative(at, DateTimeOffset.Now)}"
            : "尚未连接";
        CurrentPage.Refresh();
    }

    /// <summary>
    /// 关闭按钮是否只隐藏窗口。直接读快照而不是读设置页 VM：
    /// 用户可能一次都没打开过设置页，默认值不能决定窗口行为。
    /// </summary>
    public bool CloseToTray => Client.Snapshot().Settings?.CloseToTray ?? true;

    /// <summary>托盘"停止服务"：只停 daemon，界面留在托盘里等它重启。</summary>
    public async Task StopDaemonAsync()
    {
        try
        {
            await Client.ShutdownDaemonAsync(_cts.Token);
        }
        catch
        {
            // 服务已经退出时管道会先断，这里不必打扰用户。
        }
    }

    public async ValueTask DisposeAsync()
    {
        Client.Changed -= OnSnapshotChanged;
        Client.StateChanged -= OnStateChanged;
        _cts.Cancel();
        _cts.Dispose();
        await Client.DisposeAsync();
    }

    private void Navigate(string key)
    {
        if (!_pages.TryGetValue(key, out var page))
        {
            return;
        }

        CurrentPage = page;
        BannerText = string.Empty;
        page.Refresh();
        _ = page.LoadAsync(_cts.Token);
    }

    private void OnSnapshotChanged()
    {
        var snapshot = Client.Snapshot();
        ConflictCount = snapshot.Conflicts.Count;
        DaemonVersion = snapshot.Status?.DaemonVersion ?? string.Empty;
        LastConnectedText = snapshot.LastConnectedAt is { } at
            ? $"上次连接：{Formatters.Relative(at, DateTimeOffset.Now)}"
            : "尚未连接";

        CurrentPage.Refresh();
    }

    private void OnStateChanged(PageState state)
    {
        State = state;

        // 断连原因随状态切换才变（连接成功后由 SyncClient 清空），在这里统一通知即可。
        OnPropertyChanged(nameof(LastErrorText));
        OnPropertyChanged(nameof(HasLastError));

        if (state is PageState.Ready or PageState.Empty)
        {
            BannerText = string.Empty;
            RefreshAll();
        }
    }

    private async Task StartServiceAsync()
    {
        if (TryStartDaemon())
        {
            // 给服务一点启动时间，失败的连接会被 IpcClient 的退避循环自动接上。
            await Task.Delay(400);
            Client.Start(_cts.Token);
        }
    }
}
