using System.Collections.ObjectModel;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Diffs;
using FileSync.Ui.Core.Mvvm;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 文件页：左边选位置（本地同步文件夹 / 已配对设备），中间是文件目录树，
/// 右边预览（Arc 的只读 CodeBlock）与历史版本差异。
///
/// 远端是只读浏览：拨号到对端 --serve，取它暴露的那一份索引；不做历史版本比较
/// （版本库在对端本地，不在这个协议里）。比较只对本地文件夹开放。
/// </summary>
public sealed class FilesViewModel : PageViewModel
{
    private LocationItemViewModel? _selectedLocation;
    private FileNodeViewModel? _selectedNode;
    private CancellationTokenSource? _loadCts;
    private string? _loadedKey;

    /// <summary>上次加载本地列表时该文件夹的文件总数。扫描是异步的，数量变化即意味着索引有新结果。</summary>
    /// <remarks>ponytail: 只比数量；同名文件被原地修改（数量不变）不会自动刷新列表，用户重新选中即可。</remarks>
    private int? _loadedFileCount;
    private bool _refreshing;
    private string _statusText = string.Empty;
    private string _previewTitle = "选择一个文件预览";
    private string _previewMeta = string.Empty;
    private string _previewText = string.Empty;
    private string _previewMessage = string.Empty;
    private string _previewLanguage = "text";
    private bool _hasPreview;
    private bool _isDiffVisible;
    private string _diffHeader = string.Empty;
    private string _diffMessage = string.Empty;

    public FilesViewModel(SyncClient client) : base(client)
    {
        CompareCommand = new AsyncRelayCommand(CompareAsync, () => CanCompare);
        RefreshCommand = new AsyncRelayCommand(LoadTreeAsync);
        CloseDiffCommand = new RelayCommand(() =>
        {
            IsDiffVisible = false;
            DiffLines.Clear();
        });
    }

    public override string Key => "files";
    public override string Title => "文件";

    /// <summary>左侧位置列表：本地文件夹 + 已配对设备。</summary>
    public ObservableCollection<LocationItemViewModel> Locations { get; } = [];
    public ObservableCollection<FileNodeViewModel> Roots { get; } = [];
    public ObservableCollection<DiffLineViewModel> DiffLines { get; } = [];

    public AsyncRelayCommand CompareCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand CloseDiffCommand { get; }

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string PreviewTitle { get => _previewTitle; private set => SetProperty(ref _previewTitle, value); }
    public string PreviewMeta { get => _previewMeta; private set => SetProperty(ref _previewMeta, value); }
    public string PreviewText { get => _previewText; private set => SetProperty(ref _previewText, value); }
    public string PreviewMessage { get => _previewMessage; private set => SetProperty(ref _previewMessage, value); }
    public string PreviewLanguage { get => _previewLanguage; private set => SetProperty(ref _previewLanguage, value); }
    public bool HasPreview { get => _hasPreview; private set => SetProperty(ref _hasPreview, value); }

    /// <summary>当前位置是不是远端设备（视图据此显示"只读"提示、隐藏比较按钮）。</summary>
    public bool IsRemote => SelectedLocation?.IsRemote == true;

    /// <summary>比较只在"本地文件夹 + 选中文件"时可用。</summary>
    public bool CanCompare => SelectedLocation is { IsRemote: false } && SelectedNode is { IsDirectory: false };

    public bool IsDiffVisible
    {
        get => _isDiffVisible;
        private set
        {
            if (SetProperty(ref _isDiffVisible, value))
            {
                OnPropertyChanged(nameof(IsPreviewVisible));
            }
        }
    }

    public bool IsPreviewVisible => !IsDiffVisible;
    public string DiffHeader { get => _diffHeader; private set => SetProperty(ref _diffHeader, value); }
    public string DiffMessage { get => _diffMessage; private set => SetProperty(ref _diffMessage, value); }

    public LocationItemViewModel? SelectedLocation
    {
        get => _selectedLocation;
        set
        {
            // 每秒推送会重建列表并写回选中项；那不是用户切换，不能触发目录重载。
            if (!SetProperty(ref _selectedLocation, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsRemote));
            CompareCommand.RaiseCanExecuteChanged();

            if (!_refreshing)
            {
                _ = LoadTreeAsync();
            }
        }
    }

    public FileNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (!SetProperty(ref _selectedNode, value))
            {
                return;
            }

            CompareCommand.RaiseCanExecuteChanged();
            IsDiffVisible = false;
            DiffLines.Clear();

            if (value is { IsDirectory: false })
            {
                _ = LoadPreviewAsync(value);
                return;
            }

            ResetPreview();
            if (value is not null)
            {
                PreviewTitle = value.Name;
                PreviewMessage = "目录：展开后选择文件预览";
            }
        }
    }

    public override async Task LoadAsync(CancellationToken ct)
    {
        Refresh();
        if (Locations.Count == 0)
        {
            StatusText = "还没有同步文件夹或已配对设备";
            return;
        }

        if (SelectedLocation is null)
        {
            SelectedLocation = Locations[0];
        }

        await LoadTreeAsync().WaitAsync(ct).ConfigureAwait(true);
    }

    public override void Refresh()
    {
        _refreshing = true;
        try
        {
            var currentKey = SelectedLocation?.Key;
            var locations = BuildLocations();
            if (!SameLocations(locations))
            {
                Locations.Clear();
                foreach (var location in locations)
                {
                    Locations.Add(location);
                }
            }

            SelectedLocation = Locations.FirstOrDefault(l => l.Key == currentKey) ?? Locations.FirstOrDefault();
        }
        finally
        {
            _refreshing = false;
        }

        // 首次进入、或索引里的文件数变了：补一次加载。
        // 只看"位置变没变"会让首屏扫描完成后的结果永远不出现（实测：先进文件页会一直是空树）。
        if (SelectedLocation is { IsRemote: false } &&
            (SelectedLocation.Key != _loadedKey || FolderFileCount(SelectedLocation.Id) != _loadedFileCount))
        {
            _ = LoadTreeAsync();
        }
    }

    private LocationItemViewModel[] BuildLocations()
    {
        var snapshot = Client.Snapshot();
        var locations = new List<LocationItemViewModel>(snapshot.Folders.Count + snapshot.Peers.Count);

        foreach (var folder in snapshot.Folders)
        {
            locations.Add(new LocationItemViewModel(folder.Id, folder.Name, folder.Path, isRemote: false));
        }

        foreach (var peer in snapshot.Peers)
        {
            locations.Add(new LocationItemViewModel(
                peer.DeviceId,
                peer.Name,
                peer.Address == "—" ? "未填写地址" : peer.Address,
                isRemote: true));
        }

        return [.. locations];
    }

    private bool SameLocations(IReadOnlyList<LocationItemViewModel> locations)
    {
        if (Locations.Count != locations.Count)
        {
            return false;
        }

        for (var i = 0; i < locations.Count; i++)
        {
            if (!string.Equals(Locations[i].Key, locations[i].Key, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>快照里该文件夹当前的索引文件数；找不到返回 null（尚未推送过）。</summary>
    private int? FolderFileCount(string folderId)
    {
        foreach (var folder in Client.Snapshot().Folders)
        {
            if (folder.Id == folderId)
            {
                return folder.Files;
            }
        }

        return null;
    }

    private async Task LoadTreeAsync()
    {
        var location = SelectedLocation;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        Roots.Clear();
        ResetSelection(clearPreview: true);

        if (location is null)
        {
            _loadedKey = null;
            _loadedFileCount = null;
            StatusText = string.Empty;
            return;
        }

        _loadedKey = location.Key;
        StatusText = "正在读取…";

        try
        {
            FileTreeEntry[] entries;
            if (location.IsRemote)
            {
                var tree = await Client.GetRemoteTreeAsync(location.Id, ct).ConfigureAwait(true);
                if (!tree.Ok)
                {
                    StatusText = tree.Message ?? "读取远端目录失败";
                    _loadedFileCount = null;
                    return;
                }

                entries = tree.Items
                    .Select(i => new FileTreeEntry(i.RelativePath, i.IsDirectory, i.Size, i.ModifiedAt))
                    .ToArray();
                StatusText = tree.Truncated ? $"远端目录较大，仅显示前 {entries.Length} 项" : "远端只读";
            }
            else
            {
                var list = await Client.GetFilesAsync(location.Id, ct).ConfigureAwait(true);
                entries = list.Items
                    .Select(i => new FileTreeEntry(i.RelativePath, false, i.Size, i.ModifiedAt))
                    .ToArray();
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            var (roots, truncated) = FileTree.Build(entries);
            foreach (var root in roots)
            {
                Roots.Add(root);
            }

            if (!location.IsRemote)
            {
                _loadedFileCount = FolderFileCount(location.Id);
            }

            var files = CountFiles(Roots);
            StatusText = location.IsRemote
                ? $"远端只读 · {files} 个文件"
                : truncated ? $"文件较多，仅显示 {files} 个" : $"{files} 个文件";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StatusText = $"读取失败：{ex.Message}";
        }
    }

    private static int CountFiles(IEnumerable<FileNodeViewModel> nodes)
    {
        var count = 0;
        foreach (var node in nodes)
        {
            if (node.IsDirectory)
            {
                count += CountFiles(node.Children);
            }
            else
            {
                count++;
            }
        }

        return count;
    }

    private void ResetSelection(bool clearPreview)
    {
        _selectedNode = null;
        OnPropertyChanged(nameof(SelectedNode));
        CompareCommand.RaiseCanExecuteChanged();
        IsDiffVisible = false;
        DiffLines.Clear();

        if (clearPreview)
        {
            ResetPreview();
        }
    }

    private void ResetPreview()
    {
        PreviewTitle = "选择一个文件预览";
        PreviewMeta = string.Empty;
        PreviewText = string.Empty;
        PreviewMessage = string.Empty;
        PreviewLanguage = "text";
        HasPreview = false;
    }

    private async Task LoadPreviewAsync(FileNodeViewModel node)
    {
        var location = SelectedLocation;
        if (location is null)
        {
            return;
        }

        PreviewTitle = node.RelativePath;
        PreviewMeta = node.ModifiedText.Length > 0 ? $"{node.SizeText} · {node.ModifiedText}" : node.SizeText;
        PreviewLanguage = node.Language;
        HasPreview = false;
        PreviewText = string.Empty;
        PreviewMessage = "正在读取…";

        try
        {
            var preview = location.IsRemote
                ? await Client.PreviewRemoteFileAsync(location.Id, node.RelativePath, CancellationToken.None)
                    .ConfigureAwait(true)
                : await Client.PreviewFileAsync(location.Id, node.RelativePath, CancellationToken.None)
                    .ConfigureAwait(true);

            if (!ReferenceEquals(SelectedNode, node))
            {
                return;
            }

            PreviewText = preview.Text ?? string.Empty;
            HasPreview = preview.Text is not null;
            PreviewMessage = preview.Message
                ?? (preview.Binary ? "二进制文件，不做文本预览"
                    : preview.Truncated ? "内容较大，只显示前 256 KB" : string.Empty);
        }
        catch (Exception ex)
        {
            HasPreview = false;
            PreviewMessage = $"预览失败：{ex.Message}";
        }
    }

    private async Task CompareAsync()
    {
        var location = SelectedLocation;
        var node = SelectedNode;
        if (location is null || node is null || location.IsRemote || node.IsDirectory)
        {
            return;
        }

        DiffHeader = node.RelativePath;
        DiffMessage = "正在读取历史版本…";
        DiffLines.Clear();
        IsDiffVisible = true;

        try
        {
            var compare = await Client.CompareFileAsync(location.Id, node.RelativePath, CancellationToken.None)
                .ConfigureAwait(true);
            if (compare.Local is null || compare.Version is null)
            {
                DiffMessage = compare.Message ?? "没有可比较的另一侧";
                return;
            }

            var lines = LineDiff.Compute(compare.Version, compare.Local);
            if (lines is null)
            {
                DiffMessage = $"文件超过 {LineDiff.MaxLines} 行，暂不比较";
                return;
            }

            foreach (var line in lines)
            {
                DiffLines.Add(new DiffLineViewModel(line));
            }

            DiffHeader = $"{node.RelativePath} · 历史版本 {compare.VersionLabel}";
            DiffMessage = compare.Truncated ? "内容较大，只比较了前 256 KB" : $"共 {lines.Count} 行";
        }
        catch (Exception ex)
        {
            DiffMessage = $"比较失败：{ex.Message}";
        }
    }
}
