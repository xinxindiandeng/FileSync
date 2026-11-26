using System.Collections.ObjectModel;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Mvvm;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 文件夹页：列表回答"哪个目录不健康"，详情回答"具体哪个文件、卡在哪一步"。
/// 详情失败项按需请求，不在首屏拉全量（§12.2 分页约束）。
/// </summary>
public sealed class FoldersViewModel : PageViewModel
{
    private FolderItemViewModel? _selected;
    private CancellationTokenSource? _selectionCts;
    private string _failureSummary = "选择一个文件夹查看失败项";
    private string _statusText = string.Empty;
    private string _detailStats = string.Empty;
    private bool _removePending;

    /// <summary>最近一次真正触发失败项加载的文件夹 id；区分"换了文件夹"与"每秒推送换了对象"。</summary>
    private string? _detailFolderId;

    /// <summary>刷新期间 ListBox 会先写回 null 再写回新对象；这不算用户切换文件夹。</summary>
    private bool _refreshing;

    public FoldersViewModel(SyncClient client) : base(client)
    {
        PauseCommand = new AsyncRelayCommand(() => RunAsync(f => Client.PauseAsync(f.Id, CancellationToken.None)), () => Selected is not null);
        ResumeCommand = new AsyncRelayCommand(() => RunAsync(f => Client.ResumeAsync(f.Id, CancellationToken.None)), () => Selected is not null);
        RescanCommand = new AsyncRelayCommand(() => RunAsync(f => Client.RescanAsync(f.Id, CancellationToken.None)), () => Selected is not null);
        RetryCommand = new AsyncRelayCommand(() => RunAsync(f => Client.RescanAsync(f.Id, CancellationToken.None)), () => Selected is not null);
        BackCommand = new RelayCommand(() => Selected = null);
        RemoveCommand = new RelayCommand(() => RemovePending = true);
        ConfirmRemoveCommand = new AsyncRelayCommand(ConfirmRemoveAsync);
        CancelRemoveCommand = new RelayCommand(() => RemovePending = false);
    }

    public override string Key => "folders";
    public override string Title => "文件夹";

    public ObservableCollection<FolderItemViewModel> Folders { get; } = [];
    public ObservableCollection<FailureItemViewModel> Failures { get; } = [];

    public AsyncRelayCommand PauseCommand { get; }
    public AsyncRelayCommand ResumeCommand { get; }
    public AsyncRelayCommand RescanCommand { get; }
    public AsyncRelayCommand RetryCommand { get; }
    public RelayCommand BackCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public AsyncRelayCommand ConfirmRemoveCommand { get; }
    public RelayCommand CancelRemoveCommand { get; }

    /// <summary>移除二次确认。与设备页同一交互：先亮出后果，再等用户点头。</summary>
    public bool RemovePending { get => _removePending; private set => SetProperty(ref _removePending, value); }
    public bool IsIdleActionsVisible => !RemovePending;

    /// <summary>确认移除。成功即回列表；磁盘文件由 daemon 保证不动。</summary>
    private async Task ConfirmRemoveAsync()
    {
        if (Selected is null)
        {
            return;
        }

        var folder = Selected;
        try
        {
            var result = await Client.RemoveFolderAsync(folder.Id, CancellationToken.None);
            StatusText = result.Message ?? (result.Ok ? "文件夹已移除" : "没有移除成功");
            if (result.Ok)
            {
                RemovePending = false;
                Selected = null;
            }
        }
        catch (Exception ex)
        {
            StatusText = $"移除失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 添加同步文件夹。调用方（选择器按钮 / 拖拽）已拿到真实路径；
    /// 服务端做存在性与重复校验，这里只负责转达结果。
    /// </summary>
    public async Task AddFolderAsync(string path)
    {
        try
        {
            var result = await Client.AddFolderAsync(path, CancellationToken.None);
            StatusText = result.Message ?? (result.Ok ? "文件夹已添加" : "没有添加成功");
        }
        catch (Exception ex)
        {
            StatusText = $"添加失败：{ex.Message}";
        }
    }

    /// <summary>选中文件夹。null 表示回到列表。</summary>
    public FolderItemViewModel? Selected
    {
        get => _selected;
        set
        {
            if (!SetProperty(ref _selected, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsDetailVisible));
            OnPropertyChanged(nameof(IsListPlaceholderVisible));
            OnPropertyChanged(nameof(DetailTitle));
            OnPropertyChanged(nameof(DetailPath));
            OnPropertyChanged(nameof(DetailMode));
            OnPropertyChanged(nameof(DetailState));
            OnPropertyChanged(nameof(DetailProgress));
            OnPropertyChanged(nameof(DetailRate));
            OnPropertyChanged(nameof(DetailFailures));
            OnPropertyChanged(nameof(DetailLastSync));
            OnPropertyChanged(nameof(DetailStats));
            RaiseCommands();

            // 刷新期间 ListBox 会因集合重建写回 null，再把同一文件夹选回来。
            // 若按"对象是否变化"判断，每秒都会取消并重发失败项请求，界面永远停在"正在加载…"。
            if (_refreshing)
            {
                return;
            }

            // 换了选中项就作废未确认的移除，避免把"确认"点到别的文件夹上。
            // 必须放在刷新早退之后：Refresh 每秒都会回写 Selected，提前放这里会把待确认状态清掉。
            RemovePending = false;

            if (value is null)
            {
                if (_detailFolderId is not null)
                {
                    _detailFolderId = null;
                    _ = LoadFailuresAsync(null);
                }

                return;
            }

            if (!string.Equals(_detailFolderId, value.Id, StringComparison.Ordinal))
            {
                _detailFolderId = value.Id;
                _ = LoadFailuresAsync(value);
            }
        }
    }

    public bool IsDetailVisible => Selected is not null;
    public bool IsListPlaceholderVisible => Selected is null;
    public string DetailTitle => Selected?.Name ?? string.Empty;
    public string DetailPath => Selected?.Path ?? string.Empty;
    public string DetailMode => Selected?.ModeText ?? string.Empty;
    public string DetailState => Selected?.StateText ?? string.Empty;
    public string DetailProgress => Selected?.ProgressText ?? string.Empty;
    public string DetailRate => Selected?.RateText ?? string.Empty;
    public string DetailFailures => Selected?.FailuresText ?? string.Empty;
    public string DetailLastSync => Selected?.LastSyncText ?? string.Empty;
    public string FailureSummary
    {
        get => _failureSummary;
        private set
        {
            if (SetProperty(ref _failureSummary, value))
            {
                // 空表提示的显隐跟着摘要走：有行时它就是多余的（数字已经在右上角了）。
                OnPropertyChanged(nameof(ShowFailureNote));
                OnPropertyChanged(nameof(HasFailures));
            }
        }
    }

    /// <summary>失败项表是否为空 —— 决定"正在加载/没有失败项"这句提示要不要盖在表格里。</summary>
    public bool ShowFailureNote => Failures.Count == 0;

    /// <summary>有失败项时右上角数量标红。</summary>
    public bool HasFailures => Failures.Count > 0;
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    /// <summary>服务端给出的待重试/已隔离/已跳过条数（folders.get）。</summary>
    public string DetailStats { get => _detailStats; private set => SetProperty(ref _detailStats, value); }

    public override void Refresh()
    {
        // 尽量保持当前选中项，避免每秒推送把详情页弹回列表。
        var selectedId = Selected?.Id;
        _refreshing = true;
        try
        {
            OverviewViewModel.Replace(Folders, Client.Snapshot().Folders.Select(f => new FolderItemViewModel(f)));
            if (selectedId is not null)
            {
                Selected = Folders.FirstOrDefault(f => f.Id == selectedId);
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>拉取失败项。切换文件夹会取消上一次请求。</summary>
    private async Task LoadFailuresAsync(FolderItemViewModel? folder)
    {
        _selectionCts?.Cancel();
        _selectionCts?.Dispose();

        if (folder is null)
        {
            _selectionCts = null;
            Failures.Clear();
            FailureSummary = "选择一个文件夹查看失败项";
            DetailStats = string.Empty;
            return;
        }

        var cts = new CancellationTokenSource();
        _selectionCts = cts;
        FailureSummary = "正在加载失败项…";

        try
        {
            var page = await Client.GetFailuresAsync(folder.Id, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            OverviewViewModel.Replace(Failures, page.Items.Select(f => new FailureItemViewModel(f)));
            FailureSummary = Failures.Count == 0
                ? "该文件夹没有失败项"
                : $"{Failures.Count} 个失败项";

            // 详情头部的分档统计（folders.get）；失败项列表已先渲染，这里失败只影响统计文字。
            var detail = await Client.GetFolderAsync(folder.Id, cts.Token);
            if (!cts.IsCancellationRequested)
            {
                DetailStats = $"待重试 {detail.Unreadable} · 已隔离 {detail.Quarantined} · 已跳过 {detail.Skipped}";
            }
        }
        catch (OperationCanceledException)
        {
            // 切换文件夹导致的取消，属正常路径。
        }
        catch (Exception ex)
        {
            StatusText = $"加载失败项失败：{ex.Message}";
        }
    }

    private async Task RunAsync(Func<FolderItemViewModel, Task<FileSync.Ipc.CommandResultDto>> action)
    {
        if (Selected is null)
        {
            return;
        }

        try
        {
            var result = await action(Selected);
            StatusText = result.Message ?? (result.Ok ? "操作已提交" : "操作没有完成");
        }
        catch (Exception ex)
        {
            StatusText = $"操作失败：{ex.Message}";
        }
    }

    private void RaiseCommands()
    {
        PauseCommand.RaiseCanExecuteChanged();
        ResumeCommand.RaiseCanExecuteChanged();
        RescanCommand.RaiseCanExecuteChanged();
        RetryCommand.RaiseCanExecuteChanged();
    }
}
