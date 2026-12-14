using System.Collections.ObjectModel;
using FileSync.Ipc;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Formatting;
using FileSync.Ui.Core.Mvvm;
using FileSync.Ui.Core.State;
using FileSync.Ui.Core.ViewModels;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 概览页：3 秒内判断"是否正常"。
/// 所有数字都来自 daemon 快照，页面不做任何业务计算（P2）。
/// </summary>
public sealed class OverviewViewModel(SyncClient client) : PageViewModel(client)
{
    public override string Key => "overview";
    public override string Title => "概览";

    public ObservableCollection<FolderItemViewModel> Folders { get; } = [];
    public ObservableCollection<EventItemViewModel> RecentEvents { get; } = [];

    /// <summary>请求外壳切换页面（"查看全部"）。</summary>
    public event Action<string>? NavigateRequested;

    private RelayCommand? _showActivityCommand;
    private RelayCommand? _showFoldersCommand;

    /// <summary>懒建命令：字段初始值设定项里不能引用事件。</summary>
    public RelayCommand ShowActivityCommand => _showActivityCommand ??= new(() => NavigateRequested?.Invoke("activity"));

    /// <summary>空态里的"去添加文件夹"：导航意图由外壳实现，页面不知道页面结构。</summary>
    public RelayCommand ShowFoldersCommand => _showFoldersCommand ??= new(() => NavigateRequested?.Invoke("folders"));

    /// <summary>上一轮内容，用来避免每秒推送都重建集合（重建会把滚动条弹回顶部）。</summary>
    private FolderDto[] _lastFolders = [];
    private long[] _lastEvents = [];

    private string _pendingText = "—";
    private string _rateText = "—";
    private string _conflictsText = "—";
    private string _todayText = "—";
    private string _stateText = "正在连接";
    private string _uptimeText = "—";
    private string _lastConnectedText = "—";
    private bool _isLoading = true;
    private int _conflictCount;

    /// <summary>冲突数大于 0 时，冲突卡片的提示语变成危险色（P3：失败必须可见）。</summary>
    public bool HasConflicts => _conflictCount > 0;

    public string PendingText { get => _pendingText; private set => SetProperty(ref _pendingText, value); }
    public string RateText { get => _rateText; private set => SetProperty(ref _rateText, value); }
    public string ConflictsText { get => _conflictsText; private set => SetProperty(ref _conflictsText, value); }
    public string TodayText { get => _todayText; private set => SetProperty(ref _todayText, value); }
    public string StateText { get => _stateText; private set => SetProperty(ref _stateText, value); }
    public string UptimeText { get => _uptimeText; private set => SetProperty(ref _uptimeText, value); }
    public string LastConnectedText { get => _lastConnectedText; private set => SetProperty(ref _lastConnectedText, value); }

    /// <summary>骨架屏：还没有拿到首个快照，且不是断线态。</summary>
    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }

    /// <summary>没有文件夹时的空态。</summary>
    public bool IsEmpty => !IsLoading && Folders.Count == 0;

    /// <summary>标题旁的文件夹数量徽标。</summary>
    public string FolderCountText => Folders.Count.ToString();

    public override void Refresh()
    {
        var snapshot = Client.Snapshot();
        var status = snapshot.Status;

        IsLoading = status is null && Client.State != PageState.DaemonDown;
        PendingText = status is null ? "—" : status.PendingFiles.ToString();
        RateText = status is null ? "—" : Formatters.Rate(status.BytesPerSec);
        ConflictsText = status is null ? "—" : status.Conflicts.ToString();
        _conflictCount = status?.Conflicts ?? 0;
        OnPropertyChanged(nameof(HasConflicts));
        TodayText = status is null ? "—" : Formatters.Bytes(status.TransferredToday);
        UptimeText = status is null ? "—" : Formatters.Uptime(status.UptimeSeconds);
        StateText = status?.State switch
        {
            "paused" => "已暂停",
            "indexing" => "正在建立索引",
            "error" => "有错误",
            null => "正在连接",
            _ => "运行中",
        };
        LastConnectedText = snapshot.LastConnectedAt is { } at
            ? $"上次连接：{Formatters.Relative(at, DateTimeOffset.Now)}"
            : "尚未连接";

        // 内容（值相等）没变就不重建集合，避免滚动位置每秒跳回顶部。
        var folders = snapshot.Folders;
        if (!folders.SequenceEqual(_lastFolders))
        {
            _lastFolders = [.. folders];
            Replace(Folders, folders.Select(f => new FolderItemViewModel(f)));
            OnPropertyChanged(nameof(FolderCountText));
        }

        var recent = snapshot.Events.Take(8).ToArray();
        var recentSeqs = recent.Select(e => e.Seq).ToArray();
        if (!recentSeqs.SequenceEqual(_lastEvents))
        {
            _lastEvents = recentSeqs;
            Replace(RecentEvents, recent.Select(e => new EventItemViewModel(e)));
        }

        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>用最小差异替换集合内容。数据量小，直接重建比做 keyed diff 更可靠。</summary>
    internal static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }
}
