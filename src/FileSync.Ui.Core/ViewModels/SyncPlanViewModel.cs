using System.Collections.ObjectModel;
using FileSync.Ipc;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Formatting;
using FileSync.Ui.Core.Mvvm;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>权威模式的展示项。<see cref="Key"/> 与配置契约的文本一一对应（不翻译键）。</summary>
public sealed record AuthorityChoice(string Key, string Label, string Hint);

/// <summary>
/// 主端候选。<see cref="DeviceId"/> 取 <c>self</c> 或对端 id ——
/// UI 拿不到本机 id（它是 daemon 的身份），所以 "self" 是契约里唯一的特殊值，
/// 由 daemon 在 <c>folders.setAuthority</c> 入口解析。
/// </summary>
public sealed record PrimaryChoice(string DeviceId, string Label);

/// <summary>
/// 计划页的一行。中文映射集中在这里：daemon 只下发 <c>Push</c>/<c>Conflict</c> 这类
/// 稳定枚举名，换语言时改这一处就够，不必让历史日志跟着变。
/// </summary>
public sealed class PlanRowViewModel(PlanRowDto dto, DateTimeOffset now)
{
    public string Path => dto.Path;

    public string LocalTime => dto.LocalModifiedAt is { } t ? Formatters.Relative(t, now) : "—";

    public string RemoteTime => dto.RemoteModifiedAt is { } t ? Formatters.Relative(t, now) : "—";

    /// <summary>谁更新。这是用户第一眼要找的那一列。</summary>
    public string Verdict => dto.Relation switch
    {
        "Same" => "一致",
        "LocalNewer" => "本地更新",
        "RemoteNewer" => "远端更新",
        "Concurrent" => "同时修改",
        "LocalOnly" => "仅本地有",
        "RemoteOnly" => "仅远端有",
        "LocalDeleted" => "本地已删",
        "RemoteDeleted" => "远端已删",
        _ => "暂时读不到",
    };

    public string ActionText => dto.Action switch
    {
        "Push" => "推送",
        "Pull" => "拉取",
        "Conflict" => "双保留",
        "DeleteLocal" => "删本地",
        "DeleteRemote" => "删远端",
        "Blocked" => "暂停",
        _ => "—",
    };

    public string Direction => dto.Direction;

    public string Reason => dto.Reason;

    public bool IsConflict => dto.Action == "Conflict";

    /// <summary>
    /// 会真正搬数据的两种动作。两者必须同色：它们的区别在"方向"列已经写明，
    /// 若在这里给"拉取"绿色、"推送"灰色，等于暗示推送不要紧——而灰色在本表里
    /// 是"什么都不用做"的意思，最常出现的那一行反而被画成了没事。
    /// </summary>
    public bool IsTransfer => dto.Action is "Push" or "Pull";

    /// <summary>删除是本机要动文件的操作，配色必须与"取回内容"区分开。</summary>
    public bool IsDelete => dto.Action is "DeleteLocal" or "DeleteRemote";
}

/// <summary>
/// 同步计划页：回答「哪个文件最新、要推还是拉、发往哪台设备」。
///
/// 数据来自 daemon 的一次真实拨号（取对端索引后与本地比较），所以它是**网络操作**：
/// 加载期间必须显示"正在连接"，失败要能说清是"没配对"还是"连不上"。
/// 计划本身**不改磁盘** —— 看计划与真正同步是两件事，不能因为点了一下就动文件。
/// </summary>
public sealed class SyncPlanViewModel : PageViewModel
{
    /// <summary>权威轴选项。合并页的文件夹详情复用同一份 —— 两处各写一遍必然漂移。</summary>
    public static readonly IReadOnlyList<AuthorityChoice> AuthorityChoices =
    [
        new("peer", "无主（对等）", "双方同时修改时两份都保留"),
        new("primary", "指定主端", "并发时主端保留原名"),
        new("mirror", "镜像（跟随主端）", "从端不推送、不传播删除"),
        new("backup", "备份（只收不发）", "只接收主端变更，适合异地副本"),
    ];

    private FolderDto? _selectedFolder;
    private PeerDto? _selectedPeer;
    private AuthorityChoice? _selectedMode;
    private PrimaryChoice? _selectedPrimary;
    private bool _isLoading;
    private bool _hasPlan;
    private string _errorText = string.Empty;
    private string _statusText = string.Empty;
    private string _authoritySummary = string.Empty;

    public SyncPlanViewModel(SyncClient client) : base(client)
    {
        ReloadCommand = new AsyncRelayCommand(ReloadAsync, CanReload);
        ApplyAuthorityCommand = new AsyncRelayCommand(ApplyAuthorityAsync, CanApplyAuthority);
        SelectedMode = AuthorityChoices[0];
    }

    public override string Key => "plan";

    public override string Title => "同步计划";

    public ObservableCollection<FolderDto> Folders { get; } = [];

    public ObservableCollection<PeerDto> Peers { get; } = [];

    public ObservableCollection<PlanRowViewModel> Rows { get; } = [];

    /// <summary>主端候选：本机 + 所有已配对设备。</summary>
    public ObservableCollection<PrimaryChoice> PrimaryOptions { get; } = [];

    public IReadOnlyList<AuthorityChoice> AuthorityOptions => AuthorityChoices;

    public AsyncRelayCommand ReloadCommand { get; }

    public AsyncRelayCommand ApplyAuthorityCommand { get; }

    public FolderDto? SelectedFolder
    {
        get => _selectedFolder;
        set
        {
            // ComboBox 在 ItemsSource 还没填完时会把 SelectedItem=null 写回（双向绑定）。
            // 那是控件的时序噪音，不是用户的选择 —— 不挡住的话"默认选中第一个"会被立刻抹掉，
            // 界面上表现为"明明有三个文件夹，下拉却是空的"（截图里踩过）。
            if (value is null && Folders.Count > 0)
            {
                return;
            }

            if (!SetProperty(ref _selectedFolder, value))
            {
                return;
            }

            LoadAuthorityFromFolder();
            OnPropertyChanged(nameof(HasFolder));
            ReloadCommand.RaiseCanExecuteChanged();

            // 切文件夹就重新取计划：让用户再点一次"刷新"是把实现的偷懒转嫁给使用者。
            if (value is not null)
            {
                _ = ReloadAsync();
            }
        }
    }

    public PeerDto? SelectedPeer
    {
        get => _selectedPeer;
        set
        {
            if (value is null && Peers.Count > 0)
            {
                return;
            }

            if (SetProperty(ref _selectedPeer, value))
            {
                ReloadCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public AuthorityChoice? SelectedMode
    {
        get => _selectedMode;
        set
        {
            if (SetProperty(ref _selectedMode, value))
            {
                OnPropertyChanged(nameof(NeedsPrimary));
                OnPropertyChanged(nameof(ModeHint));
                ApplyAuthorityCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public PrimaryChoice? SelectedPrimary
    {
        get => _selectedPrimary;
        set
        {
            if (value is null && PrimaryOptions.Count > 0 && NeedsPrimary)
            {
                // 同上：ItemsSource 重建期间的 null 写回不是用户意图。
                // 例外：切到 peer 模式时允许清空（NeedsPrimary=false 时不拦）。
                return;
            }

            if (SetProperty(ref _selectedPrimary, value))
            {
                ApplyAuthorityCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasFolder => _selectedFolder is not null;

    /// <summary>只有 primary 必须指定主端：mirror/backup 允许留空（保守禁推）。</summary>
    public bool NeedsPrimary => _selectedMode?.Key is "primary" or "mirror" or "backup";

    public string ModeHint => _selectedMode?.Hint ?? string.Empty;

    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }

    public bool HasPlan { get => _hasPlan; private set => SetProperty(ref _hasPlan, value); }

    public bool IsEmpty => HasPlan && Rows.Count == 0;

    /// <summary>
    /// 什么时候画表格。三个状态必须互斥：没选文件夹 → 提示；加载失败 → 错误；
    /// 加载成功但零行 → 空态。用 Rows.Count 而不是 IsEmpty 反值，
    /// 是为了让"失败时 Rows 已清空但 HasPlan=false"不会画出一张空表。
    /// </summary>
    public bool ShowTable => HasFolder && HasPlan && Rows.Count > 0;

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorText);

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (SetProperty(ref _statusText, value))
            {
                OnPropertyChanged(nameof(HasStatus));
            }
        }
    }

    public bool HasStatus => !string.IsNullOrEmpty(_statusText);

    /// <summary>当前文件夹的权威策略摘要，如"主端：本机"或"无主（对等）"。</summary>
    public string AuthoritySummary { get => _authoritySummary; private set => SetProperty(ref _authoritySummary, value); }

    public override void Refresh()
    {
        var snapshot = Client.Snapshot();
        SyncFolders(snapshot.Folders);
        SyncPeers(snapshot.Peers);
    }

    public override async Task LoadAsync(CancellationToken ct)
    {
        Refresh();

        if (_selectedFolder is not null && !HasPlan)
        {
            await ReloadAsync();
        }
    }

    /// <summary>
    /// 渲染接缝：直接灌一份计划。离屏渲染没有对端可拨号，
    /// 走真实路径只会得到"连接失败"的空屏 —— 那样截出来的图不能评审布局。
    /// </summary>
    internal void ApplyPlanForTests(SyncPlanDto plan) => ApplyPlan(plan);

    private bool CanReload() => _selectedFolder is not null && !IsLoading;

    private bool CanApplyAuthority() =>
        _selectedFolder is not null
        && _selectedMode is not null
        && (!NeedsPrimary || _selectedPrimary is not null);

    /// <summary>
    /// 把"网络/命令失败"收敛成一处。UI 层不允许异常逃到 UI 线程，
    /// 但也不该为每种失败各写一个捕获块 —— 捕获数量在本仓库是冻结预算
    /// （`tools/gates/exception-manifest.txt`），重复的捕获点会被判成"新增边界"。
    /// </summary>
    private async Task<bool> GuardAsync(Func<Task> body, Action<string> report, string prefix)
    {
        try
        {
            await body();
            return true;
        }
        catch (Exception ex)
        {
            report($"{prefix}：{ex.Message}");
            return false;
        }
    }

    private async Task ReloadAsync()
    {
        if (_selectedFolder is not { } folder)
        {
            return;
        }

        IsLoading = true;
        ErrorText = string.Empty;

        // 连不上对端是常态：说清原因即可，不要弹异常。
        var ok = await GuardAsync(
            async () =>
            {
                var plan = await Client.GetPlanAsync(folder.Id, _selectedPeer?.DeviceId, CancellationToken.None);
                ApplyPlan(plan);
            },
            message => ErrorText = message,
            "读取计划失败");

        if (!ok)
        {
            Rows.Clear();
            HasPlan = false;
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowTable));
        }

        IsLoading = false;
        ReloadCommand.RaiseCanExecuteChanged();
    }

    private void ApplyPlan(SyncPlanDto plan)
    {
        Rows.Clear();

        if (!plan.Ok)
        {
            ErrorText = plan.Error ?? "无法读取计划";
            HasPlan = false;
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowTable));
            return;
        }

        var now = DateTimeOffset.Now;
        foreach (var row in plan.Rows)
        {
            Rows.Add(new PlanRowViewModel(row, now));
        }

        ErrorText = string.Empty;
        HasPlan = true;
        AuthoritySummary = DescribeAuthority(plan.Authority, plan.AuthorityText);
        StatusText = plan.Rows.Length == 0
            ? "两侧没有需要同步的条目"
            : $"冲突 {plan.Conflicts} · 待推送 {plan.Pushes} · 待拉取 {plan.Pulls}";
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowTable));
    }

    private async Task ApplyAuthorityAsync()
    {
        if (_selectedFolder is not { } folder || _selectedMode is not { } mode)
        {
            return;
        }

        // peer 是"无主"，不能带主端（配置层会判错）。
        var primary = mode.Key == "peer" ? null : _selectedPrimary?.DeviceId;

        await GuardAsync(
            async () =>
            {
                var result = await Client.SetAuthorityAsync(folder.Id, mode.Key, primary, CancellationToken.None);
                StatusText = result.Message ?? (result.Ok ? "已更新" : "更新失败");

                if (result.Ok)
                {
                    // 改完立刻按新策略重算：否则用户看到的仍是旧结论（"主端是本机"但方向没变）。
                    await ReloadAsync();
                }
            },
            message => StatusText = message,
            "更新失败");
    }

    private void SyncFolders(IReadOnlyList<FolderDto> folders)
    {
        var keep = _selectedFolder?.Id;

        // 内容与顺序都没变就不重建：每秒一次的推送会抹掉 ComboBox 的展开状态。
        if (Folders.Count == folders.Count && Folders.Zip(folders).All(p => p.First.Id == p.Second.Id))
        {
            for (var i = 0; i < folders.Count; i++)
            {
                Folders[i] = folders[i];
            }

            // 元素被就地替换后，_selectedFolder 仍指向**已经不在集合里**的旧对象，
            // ComboBox 的 SelectedItem 找不到它 → 显示成"未选择"（曾经踩过，截图里是空的）。
            if (_selectedFolder is { } current)
            {
                _selectedFolder = Folders.FirstOrDefault(f => f.Id == current.Id) ?? Folders.FirstOrDefault();
                OnPropertyChanged(nameof(SelectedFolder));
            }

            LoadAuthorityFromFolder();
            return;
        }

        Folders.Clear();
        foreach (var folder in folders)
        {
            Folders.Add(folder);
        }

        _selectedFolder = Folders.FirstOrDefault(f => f.Id == keep) ?? Folders.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedFolder));
        OnPropertyChanged(nameof(HasFolder));
        LoadAuthorityFromFolder();
        ReloadCommand.RaiseCanExecuteChanged();
    }

    private void SyncPeers(IReadOnlyList<PeerDto> peers)
    {
        PrimaryOptions.Clear();
        PrimaryOptions.Add(new PrimaryChoice("self", "本机"));
        foreach (var peer in peers)
        {
            PrimaryOptions.Add(new PrimaryChoice(peer.DeviceId, peer.Name));
        }

        var keep = _selectedPeer?.DeviceId;
        Peers.Clear();
        foreach (var peer in peers)
        {
            Peers.Add(peer);
        }

        _selectedPeer = Peers.FirstOrDefault(p => p.DeviceId == keep) ?? Peers.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedPeer));

        // 主端候选刚被重建：之前在 SyncFolders 里回填的 SelectedPrimary 指向旧对象，
        // 若不重算，界面上"主端"下拉会显示为空（即使配置里明确写了主端）。
        LoadAuthorityFromFolder();
    }

    /// <summary>把文件夹当前的权威设置回填到控件上，避免"显示 peer 但实际是 primary"。</summary>
    private void LoadAuthorityFromFolder()
    {
        if (_selectedFolder is not { } folder)
        {
            return;
        }

        var mode = AuthorityChoices.FirstOrDefault(m => m.Key == folder.Authority) ?? AuthorityChoices[0];
        _selectedMode = mode;
        OnPropertyChanged(nameof(SelectedMode));
        OnPropertyChanged(nameof(NeedsPrimary));
        OnPropertyChanged(nameof(ModeHint));

        _selectedPrimary = folder.PrimaryIsSelf
            ? PrimaryOptions.FirstOrDefault(p => p.DeviceId == "self")
            : PrimaryOptions.FirstOrDefault(p => string.Equals(p.DeviceId, folder.Primary, StringComparison.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(SelectedPrimary));

        AuthoritySummary = DescribeAuthority(folder.Authority, folder.PrimaryLabel);
        ApplyAuthorityCommand.RaiseCanExecuteChanged();
    }

    /// <summary>权威的一句话说明；合并页与计划页共用同一套词。</summary>
    public static string DescribeAuthority(string authority, string primaryLabel) => authority switch
    {
        "peer" => "无主（对等）",
        "primary" => $"主端：{(string.IsNullOrEmpty(primaryLabel) ? "未指定" : primaryLabel)}",
        "mirror" => $"镜像，主端：{(string.IsNullOrEmpty(primaryLabel) ? "未指定" : primaryLabel)}",
        _ => $"备份，主端：{(string.IsNullOrEmpty(primaryLabel) ? "未指定" : primaryLabel)}",
    };
}
