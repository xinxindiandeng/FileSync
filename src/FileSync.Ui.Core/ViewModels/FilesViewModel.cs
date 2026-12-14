using System.Collections.ObjectModel;
using FileSync.Ipc;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Diffs;
using FileSync.Ui.Core.Mvvm;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 「同步与文件」页：把原来的「文件夹」页与「文件」页合成一页三栏。
///
/// 左栏 = 位置（本机同步文件夹 + 已配对设备），中栏 = 目录树，右栏 = 预览/差异，
/// 或**选中文件夹时的详情**（健康度、失败项、暂停/重扫/移除、共享与权限）。
///
/// 为什么要合并：两页回答的是同一个问题——"这个目录现在怎么样、里面有什么"。
/// 分成两页时，看失败项要在一页、看文件在另一页，来回切还得重新找同一个目录。
///
/// 远端是只读浏览：拨号到对端 --serve，取它暴露的那一份索引，
/// 并按对端授予的权限显示"只读 / 未共享"；比较只对本地文件夹开放。
/// </summary>
public sealed class FilesViewModel : PageViewModel
{
    private static readonly ShareChoice[] ShareChoices =
    [
        new("read", "只读共享", "已配对设备可以浏览并预览这个目录"),
        new("none", "不共享", "对端连这个目录是否存在都看不到"),
    ];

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
    private string _previewLanguage = "plaintext";
    private bool _hasPreview;
    private bool _canLoadMore;

    /// <summary>
    /// 已加载的预览文本。分页时按页追加 —— 用 StringBuilder 累加，
    /// 每页只做一次 ToString（拼接字符串会让 16 MiB 预算变成 O(n²) 次拷贝）。
    /// </summary>
    private readonly System.Text.StringBuilder _previewBuffer = new();
    private long _previewNext;
    private string _previewToken = string.Empty;

    /// <summary>
    /// 本次预览窗口的起点。预算（<c>preview.maxBytes</c>）从这里往后算：跳到 8 MB 处之后
    /// 仍能读 8 MB 往后的一段，而不是被判"已经超出 256 KiB"。
    /// </summary>
    private long _previewWindowStart;

    /// <summary>当前预览文件的大小。跳到末尾要靠它算偏移（节点里的 Size 可能是索引时的旧值）。</summary>
    private long _previewSize;

    private string _jumpLineText = string.Empty;
    private bool _canLocate;

    /// <summary>
    /// 预览代次。翻页/切文件/刷新都会自增：任何一页回来时代次不符就丢弃，
    /// 避免"用户已经点了别的文件，上一份的第 3 页才飞回来"把内容拼错。
    /// </summary>
    private int _previewGeneration;
    private bool _isDiffVisible;
    private string _diffHeader = string.Empty;
    private string _diffMessage = string.Empty;

    /// <summary>
    /// 差异代次。与预览同理：换文件/关面板都要自增，否则在途的那一页会写进新面板。
    /// </summary>
    private int _diffGeneration;

    /// <summary>续取时的定位依据：面板打开时的文件夹与路径，而不是"当前选中项"。</summary>
    private string? _diffFolderId;
    private string _diffPath = string.Empty;
    private int _diffTotal;
    private int _diffNext;
    private bool _canLoadMoreDiff;
    private string _failureSummary = "该文件夹没有失败项";
    private string _detailStats = string.Empty;
    private string _shareText = string.Empty;
    private bool _shareHintVisible = true;
    private bool _removePending;
    private ShareChoice _selectedShare = ShareChoices[0];
    private string? _detailFolderId;

    /// <summary>上次对齐到界面的服务端共享状态（见 <see cref="SyncShareTargets"/>）。</summary>
    /// <remarks>
    /// ponytail: 只比"服务端状态"这一行字符串；用户未提交的勾选/下拉编辑期间不变，
    /// 所以每秒推送不会把它们冲掉。服务端状态真的变了才重建。
    /// </remarks>
    private string? _shareSignature;

    private AuthorityChoice _selectedAuthority = SyncPlanViewModel.AuthorityChoices[0];
    private PrimaryChoice? _selectedPrimary;
    private string _authoritySummary = string.Empty;

    /// <summary>主端候选的签名；设备列表没变就不重建，避免每秒把下拉选中项冲掉。</summary>
    private string _primarySignature = string.Empty;

    public FilesViewModel(SyncClient client) : base(client)
    {
        CompareCommand = new AsyncRelayCommand(CompareAsync, () => CanCompare);
        RefreshCommand = new AsyncRelayCommand(LoadTreeAsync);
        PauseCommand = new AsyncRelayCommand(
            () => RunFolderAsync(f => Client.PauseAsync(f.Id, CancellationToken.None)),
            () => SelectedLocation is { IsRemote: false });
        ResumeCommand = new AsyncRelayCommand(
            () => RunFolderAsync(f => Client.ResumeAsync(f.Id, CancellationToken.None)),
            () => SelectedLocation is { IsRemote: false });
        RescanCommand = new AsyncRelayCommand(
            () => RunFolderAsync(f => Client.RescanAsync(f.Id, CancellationToken.None)),
            () => SelectedLocation is { IsRemote: false });
        RemoveCommand = new RelayCommand(() => RemovePending = true);
        ConfirmRemoveCommand = new AsyncRelayCommand(ConfirmRemoveAsync);
        CancelRemoveCommand = new RelayCommand(() => RemovePending = false);
        ApplyShareCommand = new AsyncRelayCommand(ApplyShareAsync, () => SelectedLocation is { IsRemote: false });
        ApplyAuthorityCommand = new AsyncRelayCommand(ApplyAuthorityAsync, CanApplyAuthority);
        LoadMoreCommand = new AsyncRelayCommand(LoadMoreAsync, () => CanLoadMore);
        JumpToLineCommand = new AsyncRelayCommand(JumpToLineAsync, () => CanLocate);
        JumpToEndCommand = new AsyncRelayCommand(JumpToEndAsync, () => CanLocate);
        JumpToStartCommand = new AsyncRelayCommand(
            () => LocateAsync(0, 0, string.Empty),
            () => CanLocate);
        // 先建「继续加载」再建关闭：关闭的 lambda 要引用它，反过来编译器会说它可能为 null。
        LoadMoreDiffCommand = new AsyncRelayCommand(LoadMoreDiffAsync, () => CanLoadMoreDiff);
        CloseDiffCommand = new RelayCommand(() =>
        {
            _diffGeneration++;   // 作废在途的那一页，否则它会往"已关闭"的面板里塞行
            IsDiffVisible = false;
            DiffLines.Clear();
            CanLoadMoreDiff = false;
            LoadMoreDiffCommand.RaiseCanExecuteChanged();
        });
    }

    public override string Key => "files";
    public override string Title => "同步与文件";

    /// <summary>左侧位置列表：本地文件夹 + 已配对设备。</summary>
    public ObservableCollection<LocationItemViewModel> Locations { get; } = [];
    public ObservableCollection<FileNodeViewModel> Roots { get; } = [];
    /// <summary>
    /// 差异行。用范围集合是必要的：一页改动动辄几千行，<see cref="ObservableCollection{T}"/>
    /// 逐条 Add 会把每一次都变成一次列表通知 + 一次布局。
    /// </summary>
    public RangeObservableCollection<DiffLineViewModel> DiffLines { get; } = [];
    public ObservableCollection<FailureItemViewModel> Failures { get; } = [];

    /// <summary>共享白名单的勾选项：已配对设备。一个都不勾 = 收窄到"所有已配对设备"。</summary>
    public ObservableCollection<ShareTargetViewModel> ShareTargets { get; } = [];

    public AsyncRelayCommand CompareCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand PauseCommand { get; }
    public AsyncRelayCommand ResumeCommand { get; }
    public AsyncRelayCommand RescanCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public AsyncRelayCommand ConfirmRemoveCommand { get; }
    public RelayCommand CancelRemoveCommand { get; }
    public AsyncRelayCommand ApplyShareCommand { get; }
    public RelayCommand CloseDiffCommand { get; }

    /// <summary>取下一页（只在 daemon 支持分页、且本页还没到总量上限时可执行）。</summary>
    public AsyncRelayCommand LoadMoreCommand { get; }

    /// <summary>取下一批改动块（服务端算差异时才有；老 daemon 走整份对比，不显示按钮）。</summary>
    public AsyncRelayCommand LoadMoreDiffCommand { get; }

    /// <summary>跳到指定行 / 文件末尾 / 回到开头。老 daemon 没有定位能力时整组隐藏。</summary>
    public AsyncRelayCommand JumpToLineCommand { get; }
    public AsyncRelayCommand JumpToEndCommand { get; }
    public AsyncRelayCommand JumpToStartCommand { get; }

    public IReadOnlyList<ShareChoice> ShareOptions => ShareChoices;

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string PreviewTitle { get => _previewTitle; private set => SetProperty(ref _previewTitle, value); }
    public string PreviewMeta { get => _previewMeta; private set => SetProperty(ref _previewMeta, value); }
    public string PreviewText { get => _previewText; private set => SetProperty(ref _previewText, value); }
    public string PreviewMessage { get => _previewMessage; private set => SetProperty(ref _previewMessage, value); }
    public string PreviewLanguage { get => _previewLanguage; private set => SetProperty(ref _previewLanguage, value); }
    public bool HasPreview { get => _hasPreview; private set => SetProperty(ref _hasPreview, value); }

    /// <summary>还有下一页（视图据此显示「继续加载」）。</summary>
    public bool CanLoadMore { get => _canLoadMore; private set => SetProperty(ref _canLoadMore, value); }

    /// <summary>还有没显示的改动块（视图据此显示差异面板里的「继续加载」）。</summary>
    public bool CanLoadMoreDiff { get => _canLoadMoreDiff; private set => SetProperty(ref _canLoadMoreDiff, value); }

    /// <summary>daemon 支持按行定位、且当前是本地文件时才显示定位工具条。</summary>
    public bool CanLocate { get => _canLocate; private set => SetProperty(ref _canLocate, value); }

    /// <summary>行号输入框（1 基）。空串 = 还没打算跳。</summary>
    public string JumpLineText
    {
        get => _jumpLineText;
        set => SetProperty(ref _jumpLineText, value);
    }

    /// <summary>当前位置是不是远端设备（视图据此显示"只读"提示、隐藏比较按钮）。</summary>
    public bool IsRemote => SelectedLocation?.IsRemote == true;

    /// <summary>选中了文件（不是目录）。右栏在"预览"与"文件夹详情"之间的分叉点。</summary>
    public bool IsFileSelected => SelectedNode is { IsDirectory: false };

    /// <summary>比较只在"本地文件夹 + 选中文件"时可用。</summary>
    public bool CanCompare => SelectedLocation is { IsRemote: false } && SelectedNode is { IsDirectory: false };

    public bool IsDiffVisible
    {
        get => _isDiffVisible;
        private set
        {
            if (SetProperty(ref _isDiffVisible, value))
            {
                RaisePanelState();
            }
        }
    }

    /// <summary>
    /// 右栏三种状态必须互斥：预览 / 文件夹详情 / 远端说明。
    /// 上一轮的教训是"表格被空态压住"——那正是两个状态同时可见造成的。
    /// </summary>
    public bool IsPreviewVisible => IsFileSelected && !IsDiffVisible;

    /// <summary>本地文件夹被选中但没选文件：右栏显示详情（健康度 + 失败项 + 共享与权限）。</summary>
    public bool IsFolderDetailVisible => !IsFileSelected && !IsDiffVisible && SelectedLocation is { IsRemote: false };

    /// <summary>远端位置选中但没选文件：右栏只说明"这是什么、能做什么"。</summary>
    public bool IsRemotePaneVisible => !IsFileSelected && !IsDiffVisible && SelectedLocation is { IsRemote: true };

    public string DiffHeader { get => _diffHeader; private set => SetProperty(ref _diffHeader, value); }
    public string DiffMessage { get => _diffMessage; private set => SetProperty(ref _diffMessage, value); }

    public string DetailTitle => SelectedLocation?.Name ?? string.Empty;
    public string DetailPath => SelectedLocation?.Detail ?? string.Empty;
    public string DetailState => SelectedLocation?.StateText ?? string.Empty;
    public string DetailShareText => _shareText;

    /// <summary>详情头部那颗共享徽标只在有内容时显示 —— 空 chip 看起来像渲染坏了。</summary>
    public bool HasDetailShare => _shareText.Length > 0;

    public string FailureSummary
    {
        get => _failureSummary;
        private set
        {
            if (SetProperty(ref _failureSummary, value))
            {
                OnPropertyChanged(nameof(ShowFailureNote));
                OnPropertyChanged(nameof(HasFailures));
            }
        }
    }

    public bool ShowFailureNote => Failures.Count == 0;
    public bool HasFailures => Failures.Count > 0;
    public string DetailStats { get => _detailStats; private set => SetProperty(ref _detailStats, value); }

    /// <summary>"不共享"时白名单没有意义，提示语留着会误导人去勾。</summary>
    public bool ShareHintVisible
    {
        get => _shareHintVisible;
        private set => SetProperty(ref _shareHintVisible, value);
    }

    public ShareChoice SelectedShare
    {
        get => _selectedShare;
        set
        {
            // ComboBox 在 ItemsSource 未就绪时会把 null 写回（双向绑定），挡住它。
            if (value is null)
            {
                return;
            }

            if (SetProperty(ref _selectedShare, value))
            {
                ShareHintVisible = value.Key == "read";
            }
        }
    }

    /// <summary>权威轴（主从）：无主 / 指定主端 / 镜像 / 备份。与「方向」是两条正交的轴。</summary>
    public IReadOnlyList<AuthorityChoice> AuthorityOptions => SyncPlanViewModel.AuthorityChoices;

    /// <summary>主端候选：本机 + 已配对设备。daemon 用 "self" 解析本机身份。</summary>
    public ObservableCollection<PrimaryChoice> PrimaryOptions { get; } = [];

    public AsyncRelayCommand ApplyAuthorityCommand { get; }

    public bool NeedsAuthorityPrimary => _selectedAuthority.Key is "primary" or "mirror" or "backup";

    public string AuthorityHint => _selectedAuthority.Hint;

    public string AuthoritySummary => _authoritySummary;

    public AuthorityChoice SelectedAuthority
    {
        get => _selectedAuthority;
        set
        {
            // ComboBox 在 ItemsSource 未就绪时会把 null 写回（双向绑定），挡住它。
            if (value is null || !SetProperty(ref _selectedAuthority, value))
            {
                return;
            }

            OnPropertyChanged(nameof(NeedsAuthorityPrimary));
            OnPropertyChanged(nameof(AuthorityHint));
            ApplyAuthorityCommand.RaiseCanExecuteChanged();
        }
    }

    public PrimaryChoice? SelectedPrimary
    {
        get => _selectedPrimary;
        set
        {
            if (SetProperty(ref _selectedPrimary, value))
            {
                ApplyAuthorityCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private bool CanApplyAuthority() =>
        SelectedLocation is { IsRemote: false }
        && (!NeedsAuthorityPrimary || _selectedPrimary is not null);

    /// <summary>移除二次确认：先亮出后果，再等用户点头。</summary>
    public bool RemovePending
    {
        get => _removePending;
        private set
        {
            if (SetProperty(ref _removePending, value))
            {
                OnPropertyChanged(nameof(IsIdleActionsVisible));
            }
        }
    }

    public bool IsIdleActionsVisible => !RemovePending;

    public LocationItemViewModel? SelectedLocation
    {
        get => _selectedLocation;
        set
        {
            // 每秒推送会重建列表并写回选中项；那不是用户切换，不能触发目录重载。
            // 刷新期间 ListBox 的 Replace 还会先把选中项写回 null 再写回新行 —— 认下这个 null
            // 会让右栏详情（含正在展开的下拉）瞬间隐藏，表现为"下拉点开就收回"。
            // 空写入在刷新期间一并忽略（列表里还有行时），刷新末尾会按 Key 重新对齐；
            // 列表真的空了就照常清空选中，不能把已移除的文件夹留在详情里。
            if (value is null && _refreshing && Locations.Count > 0)
            {
                return;
            }

            var previous = _selectedLocation;
            if (!SetProperty(ref _selectedLocation, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsRemote));
            OnPropertyChanged(nameof(DetailTitle));
            OnPropertyChanged(nameof(DetailPath));
            OnPropertyChanged(nameof(DetailState));
            CompareCommand.RaiseCanExecuteChanged();
            PauseCommand.RaiseCanExecuteChanged();
            ResumeCommand.RaiseCanExecuteChanged();
            RescanCommand.RaiseCanExecuteChanged();
            ApplyShareCommand.RaiseCanExecuteChanged();
            ApplyAuthorityCommand.RaiseCanExecuteChanged();
            RaisePanelState();

            // 换了位置就作废未确认的移除，避免把"确认"点到别的文件夹上。
            RemovePending = false;

            if (_refreshing)
            {
                return;
            }

            // 离开这台远端设备（切到本地或另一台）就释放会话：不占着对端的连接槽，
            // 下次回来也会重新取索引而不是看旧快照。
            if (previous is { IsRemote: true }
                && !string.Equals(previous.Key, value?.Key, StringComparison.Ordinal))
            {
                _ = CloseRemoteSessionAsync(previous.Id);
            }

            _ = LoadTreeAsync();
            _ = LoadDetailAsync(value);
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
            RaisePanelState();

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

    private void RaisePanelState()
    {
        OnPropertyChanged(nameof(IsFileSelected));
        OnPropertyChanged(nameof(IsPreviewVisible));
        OnPropertyChanged(nameof(IsFolderDetailVisible));
        OnPropertyChanged(nameof(IsRemotePaneVisible));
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
            else
            {
                // 就地替换：状态/失败数/共享说明都在项里，只比 Key 会让徽标永远停在首屏。
                // 但**内容没变的行不替换** —— 每秒都换新对象会触发 ListBox Replace，
                // 选中项被短暂置空，右栏详情（含下拉）闪一下关闭（"下拉点开就收回"）。
                for (var i = 0; i < locations.Length; i++)
                {
                    if (!string.Equals(Locations[i].ContentSignature, locations[i].ContentSignature,
                            StringComparison.Ordinal))
                    {
                        Locations[i] = locations[i];
                    }
                }
            }

            SelectedLocation = Locations.FirstOrDefault(l => l.Key == currentKey) ?? Locations.FirstOrDefault();
            SyncShareTargets();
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
            locations.Add(new LocationItemViewModel(folder.Id, folder.Name, folder.Path, isRemote: false)
            {
                StateText = FolderItemViewModel.StateTextOf(folder.State),
                Failures = folder.Failures,
                Paused = folder.State == "paused",
                ShareText = folder.ShareText,
                IsShared = folder.Share != "none",
            });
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

    /// <summary>
    /// 把白名单勾选项与当前文件夹的配置对齐。
    ///
    /// 每秒推送都会走到这里。**只有服务端状态真的变了才重建**：无条件重建会把用户
    /// 刚勾上的设备、刚选的访问级别在下一拍推回旧值 —— 点「应用」时发出去的又是旧配置，
    /// 表现为"这个页面选了不生效"。编辑期间保持用户输入，服务端确认后再对齐。
    /// </summary>
    private void SyncShareTargets()
    {
        var snapshot = Client.Snapshot();
        SyncPrimaryOptions(snapshot.Peers);

        var folder = snapshot.Folders.FirstOrDefault(f =>
            string.Equals(f.Id, SelectedLocation?.Id, StringComparison.Ordinal));

        var signature = ShareSignatureOf(folder);
        if (string.Equals(signature, _shareSignature, StringComparison.Ordinal))
        {
            return;
        }

        _shareSignature = signature;

        // 勾选项由 daemon 算好（短 id 与 Base32 的归一化需要 Core 的 DeviceId，UI 层不引用 Core）。
        ShareTargets.Clear();
        if (folder is null)
        {
            _authoritySummary = string.Empty;
            OnPropertyChanged(nameof(AuthoritySummary));
            return;
        }

        foreach (var target in folder.ShareTargets)
        {
            ShareTargets.Add(new ShareTargetViewModel(target.DeviceId, target.Name, target.Checked));
        }

        ApplyShareToUi(folder);
        ApplyAuthorityToUi(folder);
    }

    /// <summary>主端候选：设备列表没变就不重建（每秒推送会抹掉下拉的选中项）。</summary>
    private void SyncPrimaryOptions(IReadOnlyList<PeerDto> peers)
    {
        var signature = string.Join('|', peers.Select(p => p.DeviceId + ":" + p.Name));
        if (string.Equals(signature, _primarySignature, StringComparison.Ordinal))
        {
            return;
        }

        _primarySignature = signature;
        var keep = _selectedPrimary?.DeviceId;
        PrimaryOptions.Clear();
        PrimaryOptions.Add(new PrimaryChoice("self", "本机"));
        foreach (var peer in peers)
        {
            PrimaryOptions.Add(new PrimaryChoice(peer.DeviceId, peer.Name));
        }

        _selectedPrimary = PrimaryOptions.FirstOrDefault(p => p.DeviceId == keep);
        OnPropertyChanged(nameof(SelectedPrimary));
    }

    /// <summary>把文件夹当前的权威（主从）设置回填到控件，避免"显示无主但实际是镜像"。</summary>
    private void ApplyAuthorityToUi(FolderDto folder)
    {
        _selectedAuthority = AuthorityOptions.FirstOrDefault(a => a.Key == folder.Authority) ?? AuthorityOptions[0];
        OnPropertyChanged(nameof(SelectedAuthority));
        OnPropertyChanged(nameof(NeedsAuthorityPrimary));
        OnPropertyChanged(nameof(AuthorityHint));

        _selectedPrimary = folder.PrimaryIsSelf
            ? PrimaryOptions.FirstOrDefault(p => p.DeviceId == "self")
            : PrimaryOptions.FirstOrDefault(p =>
                string.Equals(p.DeviceId, folder.Primary, StringComparison.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(SelectedPrimary));

        _authoritySummary = SyncPlanViewModel.DescribeAuthority(folder.Authority, folder.PrimaryLabel);
        OnPropertyChanged(nameof(AuthoritySummary));
        ApplyAuthorityCommand.RaiseCanExecuteChanged();
    }

    /// <summary>服务端共享状态的一行摘要；文件夹切换或配置变化才会变。</summary>
    private static string ShareSignatureOf(FolderDto? folder)
    {
        if (folder is null)
        {
            return "-";
        }

        var checkedIds = string.Join(',', folder.ShareTargets.Where(t => t.Checked).Select(t => t.DeviceId));
        return $"{folder.Id}|{folder.Share}|{folder.Authority}|{folder.Primary}|{folder.PrimaryIsSelf}|{checkedIds}";
    }

    private void ApplyShareToUi(FolderDto folder)
    {
        _selectedShare = ShareChoices.FirstOrDefault(s => s.Key == folder.Share) ?? ShareChoices[0];
        OnPropertyChanged(nameof(SelectedShare));
        ShareHintVisible = _selectedShare.Key == "read";
        _shareText = folder.ShareText;
        OnPropertyChanged(nameof(DetailShareText));
        OnPropertyChanged(nameof(HasDetailShare));
    }

    /// <summary>
    /// 渲染接缝：离屏环境没有 daemon，正常的选择动作会触发 IPC 并把已经灌好的树清空。
    /// 与 <c>SyncPlanViewModel.ApplyPlanForTests</c> 同一个理由 —— 截图要评的是布局，不是连通性。
    /// </summary>
    internal void SelectForTests(LocationItemViewModel location, FileNodeViewModel? node = null)
    {
        _refreshing = true;
        SelectedLocation = location;
        _refreshing = false;
        SelectedNode = node;
    }

    /// <summary>
    /// 渲染接缝：灌入失败项与详情统计（正常路径走 IPC）。夹具里位置项标了"N 个失败"，
    /// 详情卡就必须真的列出 N 条；两处数字不一致比空表更误导评审。
    /// </summary>
    internal void SeedFailuresForTests(IReadOnlyList<FailureDto> failures, string stats = "")
    {
        OverviewViewModel.Replace(Failures, failures.Select(f => new FailureItemViewModel(f)));
        FailureSummary = Failures.Count == 0 ? "该文件夹没有失败项" : $"{Failures.Count} 个失败项";
        DetailStats = stats;
    }

    /// <summary>
    /// 渲染接缝：直接摆好差异面板（正常路径要先发 IPC 取块，离屏环境没有 daemon）。
    /// 行数由调用方给，是给「一次渲染多少个节点」那条断言用的。
    /// </summary>
    internal void ShowDiffForTests(int lines)
    {
        var batch = new List<DiffLineViewModel>(lines);
        for (var i = 0; i < lines; i++)
        {
            // 每 100 行插一个块头：真实使用里没有块头就没有行号参照，截图要能评到它。
            if (i % 100 == 0)
            {
                batch.Add(DiffLineViewModel.Note($"@@ 第 {i + 1} 行起改写 10 行 @@"));
            }

            var kind = i % 3 == 0 ? DiffKind.Removed : DiffKind.Added;
            batch.Add(new DiffLineViewModel(new DiffLine(kind, $"2026-11-27T23:40:{i % 60:00} INFO  sync chunk {i}")));
        }

        DiffLines.AddRange(batch);
        DiffHeader = "big.log · 历史版本 2026-11-27 23:40";
        DiffMessage = $"共 {lines} 行";
        IsDiffVisible = true;
    }

    /// <summary>
    /// 把"命令/网络失败"收敛成一处。UI 层不允许异常逃到 UI 线程，
    /// 但也不该为每种失败各写一个捕获块 —— 捕获数量在本仓库是冻结预算
    /// （<c>tools/gates/exception-manifest.txt</c>），重复的捕获点会被判成"新增边界"。
    /// </summary>
    private async Task TryRunAsync(Func<Task> body, string prefix)
    {
        try
        {
            await body();
        }
        catch (Exception ex)
        {
            StatusText = $"{prefix}：{ex.Message}";
        }
    }

    /// <summary>
    /// 添加同步文件夹。调用方（选择器按钮 / 拖拽）已拿到真实路径；
    /// 服务端做存在性与重复校验，这里只负责转达结果 —— 从原「文件夹」页原样搬来。
    /// </summary>
    public Task AddFolderAsync(string path) => TryRunAsync(async () =>
    {
        var result = await Client.AddFolderAsync(path, CancellationToken.None);
        StatusText = result.Message ?? (result.Ok ? "文件夹已添加" : "没有添加成功");
        if (result.Ok)
        {
            Refresh();
        }
    }, "添加失败");

    /// <summary>
    /// 选中文件夹时补一次详情：失败项 + 分档统计。
    /// 与目录树并行触发，互不阻塞 —— 失败项慢不该让目录树也慢。
    /// </summary>
    private async Task LoadDetailAsync(LocationItemViewModel? location)
    {
        _detailFolderId = location is { IsRemote: false } ? location.Id : null;

        if (location is not { IsRemote: false })
        {
            Failures.Clear();
            FailureSummary = "该文件夹没有失败项";
            DetailStats = string.Empty;
            _shareText = string.Empty;
            OnPropertyChanged(nameof(DetailShareText));
            OnPropertyChanged(nameof(HasDetailShare));
            return;
        }

        FailureSummary = "正在加载失败项…";

        await TryRunAsync(async () =>
        {
            var page = await Client.GetFailuresAsync(location.Id, CancellationToken.None);
            if (_detailFolderId != location.Id)
            {
                return;
            }

            OverviewViewModel.Replace(Failures, page.Items.Select(f => new FailureItemViewModel(f)));
            FailureSummary = Failures.Count == 0 ? "该文件夹没有失败项" : $"{Failures.Count} 个失败项";

            var detail = await Client.GetFolderAsync(location.Id, CancellationToken.None);
            if (_detailFolderId == location.Id)
            {
                DetailStats = $"待重试 {detail.Unreadable} · 已隔离 {detail.Quarantined} · 已跳过 {detail.Skipped}";
            }
        }, "加载失败项失败");
    }

    private Task RunFolderAsync(Func<LocationItemViewModel, Task<CommandResultDto>> action)
    {
        if (SelectedLocation is not { IsRemote: false } location)
        {
            return Task.CompletedTask;
        }

        return TryRunAsync(async () =>
        {
            var result = await action(location);
            StatusText = result.Message ?? (result.Ok ? "操作已提交" : "操作没有完成");
        }, "操作失败");
    }

    private Task ConfirmRemoveAsync()
    {
        if (SelectedLocation is not { IsRemote: false } folder)
        {
            return Task.CompletedTask;
        }

        return TryRunAsync(async () =>
        {
            var result = await Client.RemoveFolderAsync(folder.Id, CancellationToken.None);
            StatusText = result.Message ?? (result.Ok ? "文件夹已移除" : "没有移除成功");
            if (!result.Ok)
            {
                return;
            }

            RemovePending = false;

            // 移除后回到"第一个位置"，而不是留在一个已经不存在的文件夹上。
            _selectedLocation = null;
            OnPropertyChanged(nameof(SelectedLocation));
            Refresh();
        }, "移除失败");
    }

    /// <summary>
    /// 应用共享策略。白名单一个都不勾 = 收窄到"所有已配对设备"（与服务端同一套语义），
    /// 于是界面不需要"全选"按钮，也不会出现"全勾 vs 不勾"两种写法表示同一件事的歧义。
    /// </summary>
    private Task ApplyShareAsync()
    {
        if (SelectedLocation is not { IsRemote: false } folder)
        {
            return Task.CompletedTask;
        }

        var with = ShareTargets.Where(t => t.IsChecked).Select(t => t.DeviceId).ToArray();

        return TryRunAsync(async () =>
        {
            var result = await Client.SetShareAsync(folder.Id, SelectedShare.Key, with, CancellationToken.None);
            StatusText = result.Message ?? (result.Ok ? "共享策略已更新" : "没有更新成功");

            if (result.Ok)
            {
                // 立刻按新配置重画：否则用户看到的还是旧的"共享给谁"。
                Refresh();
                await LoadDetailAsync(SelectedLocation);
            }
        }, "更新共享失败");
    }

    /// <summary>
    /// 应用主从（权威）设置。<c>peer</c> 是无主，不能带主端 —— 配置层会判错，
    /// 与计划页同一套规则，避免两个入口写出不同语义。
    /// </summary>
    private Task ApplyAuthorityAsync()
    {
        if (SelectedLocation is not { IsRemote: false } folder)
        {
            return Task.CompletedTask;
        }

        var mode = _selectedAuthority;
        var primary = mode.Key == "peer" ? null : _selectedPrimary?.DeviceId;

        return TryRunAsync(async () =>
        {
            var result = await Client.SetAuthorityAsync(folder.Id, mode.Key, primary, CancellationToken.None);
            StatusText = result.Message ?? (result.Ok ? "主从设置已更新" : "没有更新成功");

            if (result.Ok)
            {
                Refresh();
                await LoadDetailAsync(SelectedLocation);
            }
        }, "更新主从设置失败");
    }

    /// <summary>尽力释放远端会话；失败不打扰用户（daemon 的 30 s 空闲回收是兜底）。</summary>
    private async Task CloseRemoteSessionAsync(string deviceId)
    {
        try
        {
            await Client.CloseRemoteSessionAsync(deviceId, CancellationToken.None).ConfigureAwait(true);
        }
        catch
        {
            // 老 daemon 没有这个方法、或 daemon 已退出：都不影响用户正在做的事。
        }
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
            // 换了位置/离开页面 = 正常取消（E2-02 允许的"无动作"：不是失败，不改状态）。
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
        _previewGeneration++; // 作废在途的翻页请求，否则它们回来会把内容写进"已清空"的预览
        _previewBuffer.Clear();
        _previewNext = 0;
        _previewToken = string.Empty;
        _previewWindowStart = 0;
        _previewSize = 0;
        PreviewTitle = "选择一个文件预览";
        PreviewMeta = string.Empty;
        PreviewText = string.Empty;
        PreviewMessage = string.Empty;
        PreviewLanguage = "plaintext";
        HasPreview = false;
        CanLoadMore = false;
        CanLocate = false;
        JumpLineText = string.Empty;
    }

    private Task LoadPreviewAsync(FileNodeViewModel node) => StartPreviewAsync(node, 0, 0, string.Empty);

    /// <summary>跳到第 N 行（1 基）。空/非数字只提示，不发请求。</summary>
    private async Task JumpToLineAsync()
    {
        var text = (JumpLineText ?? string.Empty).Trim();
        if (!long.TryParse(text, out var line) || line < 1)
        {
            PreviewMessage = "行号要填正整数（从 1 开始）";
            return;
        }

        await LocateAsync(0, line, string.Empty).ConfigureAwait(true);
    }

    /// <summary>
    /// 跳到文件末尾。留 4 KiB 上下文是有意的：日志最后一行往往很长，
    /// 直接从 <c>size</c> 起读只会得到空页，用户看到"跳了但什么都没有"。
    /// </summary>
    private Task JumpToEndAsync()
    {
        var node = SelectedNode;
        var location = SelectedLocation;
        if (node is null || location is null || location.IsRemote)
        {
            return Task.CompletedTask;
        }

        var size = _previewSize > 0 ? _previewSize : node.Size;
        if (size <= 0)
        {
            PreviewMessage = "文件是空的，没有末尾可跳";
            return Task.CompletedTask;
        }

        return LocateAsync(Math.Max(0, size - 4096), 0, "已跳到末尾");
    }

    /// <summary>
    /// 在当前位置开一个新的预览窗口。<paramref name="line"/> &gt; 0 时先按行定位拿偏移。
    /// 每次定位都清空已加载内容：预算按窗口算，不清空的话连跳 5 次就是 5 份 256 KiB。
    /// </summary>
    private async Task LocateAsync(long offset, long line, string hint)
    {
        var node = SelectedNode;
        if (node is null || node.IsDirectory)
        {
            return;
        }

        await StartPreviewAsync(node, offset, line, hint).ConfigureAwait(true);
    }

    private async Task StartPreviewAsync(FileNodeViewModel node, long offset, long line, string hint)
    {
        var location = SelectedLocation;
        if (location is null)
        {
            return;
        }

        var generation = ++_previewGeneration;
        PreviewTitle = node.RelativePath;
        PreviewMeta = node.ModifiedText.Length > 0 ? $"{node.SizeText} · {node.ModifiedText}" : node.SizeText;
        PreviewLanguage = node.Language;
        HasPreview = false;
        CanLoadMore = false;
        CanLocate = !location.IsRemote && SupportsPaging && SupportsLocate && node.IsFile;
        PreviewText = string.Empty;
        PreviewMessage = "正在读取…";
        _previewBuffer.Clear();
        _previewNext = 0;
        _previewToken = string.Empty;
        _previewWindowStart = 0;
        _previewSize = node.Size;

        try
        {
            // 远端预览仍是一次性整份（对端每次拨号 + 整份索引，分页会把成本乘上页数）；
            // 老 daemon 没有分页能力位，同样退回整份预览 —— 不猜、不降级成"看起来能用"。
            if (location.IsRemote || !SupportsPaging)
            {
                if (offset > 0 || line > 0)
                {
                    PreviewMessage = location.IsRemote
                        ? "远端预览不支持定位：每次定位都要重新拨号，成本落在于对端，暂不做"
                        : "当前 daemon 不支持定位，请升级后再试";
                    CanLocate = false;
                    return;
                }

                var preview = location.IsRemote
                    ? await Client.PreviewRemoteFileAsync(location.Id, node.RelativePath, CancellationToken.None)
                        .ConfigureAwait(true)
                    : await Client.PreviewFileAsync(location.Id, node.RelativePath, CancellationToken.None)
                        .ConfigureAwait(true);

                if (generation != _previewGeneration)
                {
                    return;
                }

                PreviewText = preview.Text ?? string.Empty;
                HasPreview = preview.Text is not null;
                PreviewMessage = preview.Message
                    ?? (preview.Binary ? "二进制文件，不做文本预览"
                        : preview.Truncated ? "内容较大，只显示了开头一部分（上限可在配置 preview.maxBytes 调整）" : string.Empty);
                return;
            }

            var token = string.Empty;
            var start = offset;
            var notice = hint;
            if (line > 0)
            {
                var seek = await Client
                    .PreviewSeekAsync(location.Id, node.RelativePath, line, CancellationToken.None)
                    .ConfigureAwait(true);

                if (generation != _previewGeneration)
                {
                    return;
                }

                start = seek.Offset;
                token = seek.Token;
                notice = seek.Exact
                    ? $"已跳到第 {seek.Line} 行"
                    : $"文件只有 {seek.Line} 行，已停在最后一行";
            }

            var page = await Client
                .PreviewPageAsync(location.Id, node.RelativePath, start, token, CancellationToken.None,
                    alignToLine: start > 0, windowStart: start)
                .ConfigureAwait(true);

            if (generation != _previewGeneration)
            {
                return;
            }

            _previewWindowStart = start;
            ApplyPage(page, notice);
        }
        catch (Exception ex)
        {
            if (generation != _previewGeneration)
            {
                return;
            }

            // FS-4091（扫超上界）/ FS-4004（位置越界）/ FS-4090（文件被改）都是用户能自己处理的，
            // 原样给原因；其余异常加前缀，免得把内部故障读成操作提示。
            PreviewMessage = ex is IpcCommandException { Code: "FS-4091" or "FS-4004" or "FS-4090" }
                ? ex.Message
                : $"预览失败：{ex.Message}";
        }
    }

    /// <summary>daemon 是否支持分页预览。缺失即老 daemon：整份预览，不显示「继续加载」。</summary>
    private bool SupportsPaging =>
        Array.IndexOf(Client.Caps, IpcProtocol.Caps.FilesPreviewPage) >= 0;

    /// <summary>daemon 是否支持按行定位 / 起点对齐行首（两者绑同一个能力位）。</summary>
    private bool SupportsLocate =>
        Array.IndexOf(Client.Caps, IpcProtocol.Caps.FilesPreviewLocate) >= 0;

    private void ApplyPage(PreviewPageDto page, string notice = "")
    {
        _previewNext = page.Next;
        _previewToken = page.Token;
        _previewSize = page.Size;

        if (page.Binary)
        {
            HasPreview = false;
            CanLoadMore = false;
            CanLocate = false;
            PreviewMessage = page.Message ?? "二进制文件，不做文本预览";
            LoadMoreCommand.RaiseCanExecuteChanged();
            return;
        }

        if (page.Text is { Length: > 0 })
        {
            _previewBuffer.Append(page.Text);
            PreviewText = _previewBuffer.ToString();
        }

        HasPreview = _previewBuffer.Length > 0;
        CanLoadMore = !page.Truncated && page.Next < page.Size;
        PreviewMessage = BuildPreviewMessage(page, notice);

        LoadMoreCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// 预览状态文案。要说清三件事：<b>跳到哪了</b>（notice）、<b>这一段读了多久</b>（窗口内字节）、
    /// <b>还在文件的什么位置</b>（绝对偏移 / 总大小）。只有"已显示 x/y"时，从 8 MB 处跳进去
    /// 会显示"已显示 256 KB / 9 MB"，读起来像从头读了 256 KB。
    /// </summary>
    private string BuildPreviewMessage(PreviewPageDto page, string notice)
    {
        if (page.Message is { Length: > 0 })
        {
            return page.Message;
        }

        var inWindow = Math.Max(0, _previewNext - _previewWindowStart);
        var position = $"位置 {FormatBytes(_previewWindowStart)}–{FormatBytes(_previewNext)} / 共 {FormatBytes(page.Size)}";
        var tail = page.Truncated
            ? $"已读本段 {FormatBytes(inWindow)}，继续加载会从当前位置再读一段"
            : $"已读本段 {FormatBytes(inWindow)}";

        return string.IsNullOrEmpty(notice) ? $"{position}（{tail}）" : $"{notice} · {position}（{tail}）";
    }

    private async Task LoadMoreAsync()
    {
        var location = SelectedLocation;
        var node = SelectedNode;
        if (location is null || node is null || location.IsRemote || !CanLoadMore)
        {
            return;
        }

        var generation = _previewGeneration;
        CanLoadMore = false;
        LoadMoreCommand.RaiseCanExecuteChanged();
        PreviewMessage = "正在读取…";

        try
        {
            var page = await Client
                .PreviewPageAsync(location.Id, node.RelativePath, _previewNext, _previewToken, CancellationToken.None,
                    alignToLine: false, windowStart: _previewWindowStart)
                .ConfigureAwait(true);

            if (generation != _previewGeneration)
            {
                return;
            }

            ApplyPage(page);
        }
        catch (IpcCommandException ex) when (ex.Code == "FS-4090")
        {
            // 两页之间文件被改了：已拼的内容不再是同一份文件，整份重来（一次）。
            if (generation != _previewGeneration)
            {
                return;
            }

            await LoadPreviewAsync(node).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (generation != _previewGeneration)
            {
                return;
            }

            PreviewMessage = $"加载失败：{ex.Message}";
            CanLoadMore = true;
            LoadMoreCommand.RaiseCanExecuteChanged();
        }
    }

    private static string FormatBytes(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / (1024.0 * 1024.0):F1} MB"
        : $"{bytes / 1024.0:F0} KB";

    private async Task CompareAsync()
    {
        var location = SelectedLocation;
        var node = SelectedNode;
        if (location is null || node is null || location.IsRemote || node.IsDirectory)
        {
            return;
        }

        var generation = ++_diffGeneration;
        _diffFolderId = location.Id;
        _diffPath = node.RelativePath;
        _diffTotal = 0;
        _diffNext = 0;
        CanLoadMoreDiff = false;
        LoadMoreDiffCommand.RaiseCanExecuteChanged();

        DiffHeader = node.RelativePath;
        DiffMessage = "正在读取历史版本…";
        DiffLines.Clear();
        IsDiffVisible = true;

        await RunDiffAsync(generation, 0).ConfigureAwait(true);
    }

    /// <summary>
    /// 差异的唯一错误处理入口。<see cref="CompareAsync"/>（首屏）与 <see cref="LoadMoreDiffAsync"/>（续取）
    /// 走同一条路：两条路各自 try 一次，等于把"失败时该恢复哪些状态"写两遍，迟早只改一处。
    /// </summary>
    private async Task RunDiffAsync(int generation, int from)
    {
        try
        {
            // 老 daemon 只能"两侧各给一段文本"（每侧 240 KiB），它给不出改动块，
            // 也就不该显示「继续加载」—— 按钮点了只会重复同一份前缀。
            if (Array.IndexOf(Client.Caps, IpcProtocol.Caps.FilesCompareHunks) < 0)
            {
                await CompareWholeAsync(generation).ConfigureAwait(true);
                return;
            }

            await LoadHunksAsync(generation, from).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (generation != _diffGeneration)
            {
                return;
            }

            DiffMessage = $"比较失败：{ex.Message}";
            CanLoadMoreDiff = false;
            LoadMoreDiffCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 老 daemon 的整份对比：两侧文本都回来之后在本地算 LCS（上限每侧 240 KiB、各 1000 行）。
    /// 这条路径已经"看不了大文件"，保留它只是因为新 daemon 还没升级到对端时没有别的选择。
    /// </summary>
    private async Task CompareWholeAsync(int generation)
    {
        var compare = await Client.CompareFileAsync(_diffFolderId!, _diffPath, CancellationToken.None)
            .ConfigureAwait(true);
        if (generation != _diffGeneration)
        {
            return;
        }

        if (compare.Local is null || compare.Version is null)
        {
            DiffMessage = compare.Message ?? "没有可比较的另一侧";
            return;
        }

        var lines = LineDiff.Compute(compare.Version, compare.Local);
        if (lines is null)
        {
            DiffMessage = $"文件超过 {LineDiff.MaxLines} 行，暂不比较（升级对端后可比）";
            return;
        }

        // 老 daemon 的整份对比：最多 LineDiff.MaxLines 行，仍然一次追加完，不逐条通知。
        DiffLines.AddRange(lines.Select(line => new DiffLineViewModel(line)).ToList());

        DiffHeader = $"{_diffPath} · 历史版本 {compare.VersionLabel}";
        DiffMessage = compare.Truncated
            ? "内容较大，只比较了开头一部分（该对端不支持分段对比，上限每侧 240 KiB）"
            : $"共 {lines.Count} 行";
    }

    private async Task LoadMoreDiffAsync()
    {
        if (!CanLoadMoreDiff)
        {
            return;
        }

        // 先关掉按钮再发请求：连点两下会取两页同一批改动，界面上就是每处改动出现两遍。
        CanLoadMoreDiff = false;
        LoadMoreDiffCommand.RaiseCanExecuteChanged();
        await RunDiffAsync(_diffGeneration, _diffNext).ConfigureAwait(true);
    }

    private async Task LoadHunksAsync(int generation, int from)
    {
        if (_diffFolderId is null)
        {
            return;
        }

        var page = await Client
            .CompareHunksAsync(_diffFolderId, _diffPath, from, CancellationToken.None)
            .ConfigureAwait(true);

        if (generation != _diffGeneration)
        {
            return;
        }

        if (page.TooLarge || (page.TotalHunks == 0 && page.Message is not null))
        {
            DiffMessage = page.Message ?? "暂不比较";
            return;
        }

        // 先在这边攒齐，再一次性追加：整页一条通知，而不是每行一条。
        var batch = new List<DiffLineViewModel>(page.Hunks.Length * 4);
        foreach (var hunk in page.Hunks)
        {
            AppendHunk(hunk, batch);
        }

        DiffLines.AddRange(batch);

        _diffTotal = page.TotalHunks;
        _diffNext = page.Next;
        CanLoadMoreDiff = _diffNext < _diffTotal;

        DiffHeader = page.VersionLabel is { Length: > 0 }
            ? $"{_diffPath} · 历史版本 {page.VersionLabel}"
            : _diffPath;

        // 「段」不是「处」：超长改动块会在服务端按行切成连续几段（一段最多 2000 行），
        // 所以一处大改动可能显示成两三段。这里如实说"段"，不拿段数冒充改动处数。
        var summary = page.TotalHunks == 0
            ? "两侧内容相同"
            : $"共 {page.TotalHunks} 段改动 / {page.ChangedLines} 行（旧 {page.OldLines:N0} 行 · 新 {page.NewLines:N0} 行）";
        if (CanLoadMoreDiff)
        {
            summary += $"，已显示 {_diffNext} 段";
        }

        if (page.GaveUp)
        {
            summary += "；部分区域按整段替换呈现";
        }

        DiffMessage = summary;
        LoadMoreDiffCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// 把一处改动渲染成"块头 + 旧侧行 + 新侧行"，追加到本批的临时列表。
    /// 块头把行号说清楚是必要的：不显示未改动的行之后，读者唯一的定位依据就是它。
    /// </summary>
    /// <remarks>
    /// 收集到 <paramref name="batch"/> 而不是直接写 <c>DiffLines</c>：一页几千行，
    /// 逐条 Add 会让列表收到几千次通知，整页一次 <c>AddRange</c> 只发一条。
    /// </remarks>
    private static void AppendHunk(DiffHunkDto hunk, List<DiffLineViewModel> batch)
    {
        var head = hunk.OldCount == 0
            ? $"@@ 在第 {hunk.OldLine} 行前新增 {hunk.NewCount} 行 @@"
            : hunk.NewCount == 0
                ? $"@@ 删除第 {hunk.OldLine}–{hunk.OldLine + hunk.OldCount - 1} 行（共 {hunk.OldCount} 行）@@"
                : hunk.OldCount == hunk.NewCount
                    ? $"@@ 第 {hunk.OldLine} 行起改写 {hunk.OldCount} 行 @@"
                    : $"@@ 第 {hunk.OldLine} 行起 {hunk.OldCount} 行 → 第 {hunk.NewLine} 行起 {hunk.NewCount} 行 @@";
        batch.Add(DiffLineViewModel.Note(head));

        foreach (var line in SplitPart(hunk.OldText, hunk.OldCount))
        {
            batch.Add(new DiffLineViewModel(new DiffLine(DiffKind.Removed, line)));
        }

        foreach (var line in SplitPart(hunk.NewText, hunk.NewCount))
        {
            batch.Add(new DiffLineViewModel(new DiffLine(DiffKind.Added, line)));
        }

        if (hunk.Clipped)
        {
            batch.Add(DiffLineViewModel.Note("…（该块过大，只显示了一部分；完整内容请看「预览」）"));
        }
    }

    private static string[] SplitPart(string text, int count) =>
        count <= 0 ? [] : text.Split('\n');
}
