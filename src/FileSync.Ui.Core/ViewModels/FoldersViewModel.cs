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

    public FoldersViewModel(SyncClient client) : base(client)
    {
        PauseCommand = new AsyncRelayCommand(() => RunAsync(f => Client.PauseAsync(f.Id, CancellationToken.None)), () => Selected is not null);
        ResumeCommand = new AsyncRelayCommand(() => RunAsync(f => Client.ResumeAsync(f.Id, CancellationToken.None)), () => Selected is not null);
        RescanCommand = new AsyncRelayCommand(() => RunAsync(f => Client.RescanAsync(f.Id, CancellationToken.None)), () => Selected is not null);
        RetryCommand = new AsyncRelayCommand(() => RunAsync(f => Client.RescanAsync(f.Id, CancellationToken.None)), () => Selected is not null);
        BackCommand = new RelayCommand(() => Selected = null);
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

    /// <summary>选中文件夹。null 表示回到列表。</summary>
    public FolderItemViewModel? Selected
    {
        get => _selected;
        set
        {
            // 每秒推送都会换一个新的 FolderItemViewModel，但 Id 不变；
            // 只有真的换了文件夹才重新拉失败项，否则会在"取消-重发"里循环，永远拉不到。
            var previousId = _selected?.Id;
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
            RaiseCommands();

            if (!string.Equals(previousId, value?.Id, StringComparison.Ordinal))
            {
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
    public string FailureSummary { get => _failureSummary; private set => SetProperty(ref _failureSummary, value); }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    public override void Refresh()
    {
        // 尽量保持当前选中项，避免每秒推送把详情页弹回列表。
        var selectedId = Selected?.Id;
        OverviewViewModel.Replace(Folders, Client.Snapshot().Folders.Select(f => new FolderItemViewModel(f)));
        if (selectedId is not null)
        {
            Selected = Folders.FirstOrDefault(f => f.Id == selectedId);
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
