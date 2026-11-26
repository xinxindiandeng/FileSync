using System.Collections.ObjectModel;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Mvvm;
using FileSync.Ui.Core.State;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 活动页：用户问"刚才发生了什么"时的第一落点。
/// 过滤在前端做，因为快照已经只保留最近 500 条，量级可控。
/// </summary>
public sealed class ActivityViewModel : PageViewModel
{
    private FilterOption _selectedLevel;
    private FilterOption _selectedFolder = new("all", "全部文件夹");
    private string _statusText = string.Empty;

    /// <summary>上一轮过滤结果的 seq，用来判断是否真的需要重建列表。</summary>
    private long[] _lastSeqs = [];

    public ActivityViewModel(SyncClient client) : base(client)
    {
        _selectedLevel = LevelOptions[0];
        ExportCommand = new AsyncRelayCommand(ExportAsync);
    }

    public override string Key => "activity";
    public override string Title => "活动";

    public IReadOnlyList<FilterOption> LevelOptions { get; } =
    [
        new("all", "全部级别"),
        new("info", "信息"),
        new("warning", "警告"),
        new("error", "错误"),
    ];

    public ObservableCollection<FilterOption> FolderOptions { get; } = [new("all", "全部文件夹")];
    public ObservableCollection<EventItemViewModel> Events { get; } = [];

    public AsyncRelayCommand ExportCommand { get; }

    /// <summary>级别过滤。</summary>
    public FilterOption SelectedLevel
    {
        get => _selectedLevel;
        set
        {
            if (value is not null && SetProperty(ref _selectedLevel, value))
            {
                ApplyFilter(Client.Snapshot());
            }
        }
    }

    /// <summary>文件夹过滤。</summary>
    public FilterOption SelectedFolder
    {
        get => _selectedFolder;
        set
        {
            if (value is not null && SetProperty(ref _selectedFolder, value))
            {
                ApplyFilter(Client.Snapshot());
            }
        }
    }

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public bool IsEmpty => Events.Count == 0;

    public override void Refresh()
    {
        var snapshot = Client.Snapshot();

        // 文件夹下拉项跟随快照更新；用 record 值相等避免每秒重建。
        var options = new List<FilterOption> { new("all", "全部文件夹") };
        options.AddRange(snapshot.Folders.Select(f => new FilterOption(f.Id, f.Name)));
        if (!options.SequenceEqual(FolderOptions))
        {
            FolderOptions.Clear();
            foreach (var option in options)
            {
                FolderOptions.Add(option);
            }
        }

        // 选中的文件夹若已消失，回落到"全部"。
        _selectedFolder = FolderOptions.FirstOrDefault(o => o.Key == _selectedFolder.Key) ?? FolderOptions[0];
        OnPropertyChanged(nameof(SelectedFolder));

        ApplyFilter(snapshot);
    }

    /// <summary>套用两个过滤条件。纯内存操作，不请求服务。</summary>
    private void ApplyFilter(AppSnapshot snapshot)
    {
        var filtered = snapshot.Events.Where(e =>
            (SelectedLevel.Key == "all" || e.Level == SelectedLevel.Key) &&
            (SelectedFolder.Key == "all" || e.Folder == SelectedFolder.Key)).ToArray();

        // 结果没变就不重建：每秒推送重建整表会把时间线滚动位置弹回顶部。
        var seqs = filtered.Select(e => e.Seq).ToArray();
        if (!seqs.SequenceEqual(_lastSeqs))
        {
            _lastSeqs = seqs;

            // 事件里只有文件夹 id；表格要的是名字（见 EventItemViewModel.Folder）。
            var names = snapshot.Folders.ToDictionary(f => f.Id, f => f.Name, StringComparer.Ordinal);
            OverviewViewModel.Replace(
                Events,
                filtered.Select(e => new EventItemViewModel(e, names.GetValueOrDefault(e.Folder))));
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    /// <summary>导出诊断包。成功只显示路径，不自动打开资源管理器（P4：可逆）。</summary>
    private async Task ExportAsync()
    {
        try
        {
            var result = await Client.ExportDiagnosticsAsync(CancellationToken.None);
            StatusText = $"诊断包已导出：{result.Path}";
        }
        catch (Exception ex)
        {
            StatusText = $"导出失败：{ex.Message}";
        }
    }
}
