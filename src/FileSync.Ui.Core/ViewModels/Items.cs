using FileSync.Ipc;
using FileSync.Ui.Core.Diffs;
using FileSync.Ui.Core.Formatting;
using FileSync.Ui.Core.Mvvm;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 文件夹行/卡片。把 DTO 翻译成"可直接绑定"的字符串，
/// 视图里不再出现任何格式化代码。
/// </summary>
public sealed class FolderItemViewModel(FolderDto dto) : ObservableObject
{
    public string Id { get; } = dto.Id;
    public string Name { get; } = dto.Name;
    public string Path { get; } = dto.Path;
    public string ModeText { get; } = Mode(dto.Mode);
    public string StateText { get; } = StateTextOf(dto.State);
    public string FilesText { get; } = $"{dto.Files} 个文件";
    public string FailuresText { get; } = dto.Failures > 0 ? $"{dto.Failures} 个失败" : "无失败";
    public bool HasFailures { get; } = dto.Failures > 0;
    public bool IsPaused { get; } = dto.State == "paused";

    /// <summary>正在同步/已索引。视图用它选状态徽标的颜色，避免在 XAML 里写取反转换器。</summary>
    public bool IsActive => !IsPaused;
    public string ProgressText { get; } = $"{Formatters.Percent(dto.DoneBytes, dto.TotalBytes)} · {Formatters.Bytes(dto.DoneBytes)} / {Formatters.Bytes(dto.TotalBytes)}";
    public double ProgressValue { get; } = dto.TotalBytes > 0
        ? Math.Clamp(dto.DoneBytes * 100.0 / dto.TotalBytes, 0, 100)
        : dto.State == "idle" ? 100 : 0;
    public string RateText { get; } = Formatters.Rate(dto.BytesPerSec);
    public string LastSyncText { get; } = dto.LastSyncedAt == DateTimeOffset.MinValue
        ? "从未同步"
        : Formatters.Relative(dto.LastSyncedAt, DateTimeOffset.Now);
    public FolderDto Dto { get; } = dto;

    private static string Mode(string mode) => mode switch
    {
        "primary" => "主设备",
        "mirror" => "镜像",
        "backup" => "备份",
        "sendOnly" => "只发送",
        "receiveOnly" => "只接收",
        _ => "双向",
    };

    /// <summary>状态文案。公开成静态方法：合并页的位置列表也要用同一套词，各写一份必然漂移。</summary>
    public static string StateTextOf(string state) => state switch
    {
        "syncing" => "同步中",
        "paused" => "已暂停",
        "error" => "异常",
        _ => "已索引",
    };
}

/// <summary>冲突卡。左右两栏的数据在这里预先格式化好。</summary>
public sealed class ConflictItemViewModel : ObservableObject
{
    public ConflictItemViewModel(ConflictDto dto, Func<ConflictItemViewModel, string, Task>? resolve = null)
    {
        Id = dto.Id;
        Path = dto.Path;
        DetectedText = $"检测于 {dto.DetectedAt:HH:mm}";
        LocalDevice = dto.Local.Device;
        LocalMeta = $"{dto.Local.ModifiedAt:MM-dd HH:mm} · {Formatters.Bytes(dto.Local.Size)}";
        LocalHash = Short(dto.Local.Hash);
        RemoteDevice = dto.Remote.Device;
        RemoteMeta = $"{dto.Remote.ModifiedAt:MM-dd HH:mm} · {Formatters.Bytes(dto.Remote.Size)}";
        RemoteHash = Short(dto.Remote.Hash);
        Reason = dto.Reason;
        Suggestion = dto.Suggestion;
        IfUnchanged = dto.IfUnchanged;

        // 命令挂在卡片上，XAML 不需要 RelativeSource 去父级找命令。
        // 裁决期间三个按钮一起禁用：AsyncRelayCommand 只防同一个按钮连点，
        // 用户仍可能先点"保留本地"再点"保留远端"。
        KeepLocalCommand = new AsyncRelayCommand(() => resolve?.Invoke(this, "local") ?? Task.CompletedTask, () => !IsResolving);
        KeepRemoteCommand = new AsyncRelayCommand(() => resolve?.Invoke(this, "remote") ?? Task.CompletedTask, () => !IsResolving);
        KeepBothCommand = new AsyncRelayCommand(() => resolve?.Invoke(this, "both") ?? Task.CompletedTask, () => !IsResolving);
    }

    public string Id { get; }
    public string Path { get; }
    public string DetectedText { get; }
    public string LocalDevice { get; }
    public string LocalMeta { get; }
    public string LocalHash { get; }
    public string RemoteDevice { get; }
    public string RemoteMeta { get; }
    public string RemoteHash { get; }
    public string Reason { get; }
    public string Suggestion { get; }
    public string IfUnchanged { get; }

    public AsyncRelayCommand KeepLocalCommand { get; }
    public AsyncRelayCommand KeepRemoteCommand { get; }
    public AsyncRelayCommand KeepBothCommand { get; }

    private string _errorText = string.Empty;

    /// <summary>裁决失败时在卡片内显示，不把卡片移除。</summary>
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

    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    /// <summary>裁决提交中：卡内三个按钮全部禁用，防重复提交。</summary>
    public bool IsResolving
    {
        get => _resolving;
        private set
        {
            if (!SetProperty(ref _resolving, value))
            {
                return;
            }

            KeepLocalCommand.RaiseCanExecuteChanged();
            KeepRemoteCommand.RaiseCanExecuteChanged();
            KeepBothCommand.RaiseCanExecuteChanged();
        }
    }

    private bool _resolving;

    /// <summary>记录一次失败原因。</summary>
    public void SetError(string text) => ErrorText = text;

    /// <summary>由父 ViewModel 标记提交中/结束。</summary>
    public void SetResolving(bool value) => IsResolving = value;

    private static string Short(string hash) =>
        hash.Length <= 12 ? hash : $"{hash[..7]}…{hash[^4..]}";
}

/// <summary>设备行。</summary>
public sealed class PeerItemViewModel : ObservableObject
{
    public PeerItemViewModel(PeerDto dto, Func<PeerItemViewModel, Task>? remove = null)
    {
        DeviceId = dto.DeviceId;
        Name = dto.Name;
        StateText = dto.State == "online" ? "在线" : "离线";
        IsOnline = dto.State == "online";
        Address = dto.Address;
        // 不知道的指标就不要画：以前离线设备那行是"— — v1 3 小时前"，两个破折号既不像数据
        // 也不像说明。改成"有值才显示"，剩下的"v1 · 3 小时前"自己就说得清。
        HasLatency = dto.LatencyMs > 0;
        HasRate = dto.BytesPerSec > 0;
        LatencyText = HasLatency ? $"{dto.LatencyMs} ms" : string.Empty;
        RateText = HasRate ? Formatters.Rate(dto.BytesPerSec) : string.Empty;
        Protocol = dto.Protocol;
        LastHandshakeText = Formatters.Relative(dto.LastHandshake, DateTimeOffset.Now);
        RemoveCommand = new AsyncRelayCommand(() => remove?.Invoke(this) ?? Task.CompletedTask);
        PromptRemoveCommand = new RelayCommand(() => IsRemovePending = true);
        CancelRemoveCommand = new RelayCommand(() => IsRemovePending = false);
    }

    public string DeviceId { get; }
    public string Name { get; }
    public string StateText { get; }
    public bool IsOnline { get; }
    public string Address { get; }
    public string LatencyText { get; }
    public string RateText { get; }
    /// <summary>延迟/速率是否"有值"。未知时不占位，避免一排破折号。</summary>
    public bool HasLatency { get; }
    public bool HasRate { get; }
    public string Protocol { get; }
    public string LastHandshakeText { get; }
    public AsyncRelayCommand RemoveCommand { get; }

    /// <summary>移除设备会把它从所有文件夹的同步范围移除，必须先二次确认（§6.4）。</summary>
    public RelayCommand PromptRemoveCommand { get; }
    public RelayCommand CancelRemoveCommand { get; }

    private bool _isRemovePending;

    public bool IsRemovePending
    {
        get => _isRemovePending;
        private set
        {
            if (SetProperty(ref _isRemovePending, value))
            {
                OnPropertyChanged(nameof(IsIdle));
            }
        }
    }

    public bool IsIdle => !IsRemovePending;
}

/// <summary>活动时间线的一条。</summary>
public sealed class EventItemViewModel(EventDto dto, string? folderLabel = null)
{
    public long Seq { get; } = dto.Seq;
    public string TimeText { get; } = dto.At.ToString("HH:mm:ss");
    public string Level { get; } = dto.Level;
    public string LevelText { get; } = dto.Level switch
    {
        "error" => "错误",
        "warning" => "警告",
        _ => "信息",
    };

    // 视图靠这两个开关换圆点颜色：不用值转换器，编译绑定也能在构建期检查。
    public bool IsError { get; } = dto.Level == "error";
    public bool IsWarning { get; } = dto.Level == "warning";
    public bool IsInfo => !IsError && !IsWarning;

    /// <summary>
    /// 文件夹显示名。事件里带的是文件夹 id（"work"），表格里给人看的是名字（"工作文档"）；
    /// id 不在当前快照里时（如 peers / settings 这类非文件夹来源）原样显示。
    /// </summary>
    public string Folder { get; } = string.IsNullOrEmpty(folderLabel) ? dto.Folder : folderLabel;

    public string Message { get; } = dto.Message;
    public string Code { get; } = dto.Code ?? string.Empty;
    public bool HasCode { get; } = !string.IsNullOrEmpty(dto.Code);
}

/// <summary>失败项表格的一行。</summary>
public sealed class FailureItemViewModel(FailureDto dto)
{
    public string Path { get; } = dto.Path;
    public string StageText { get; } = dto.Stage switch
    {
        "scan" => "扫描",
        "read" => "读取",
        "send" => "传输",
        "write" => "写入",
        "verify" => "校验",
        _ => dto.Stage,
    };
    public string Code { get; } = dto.Code;
    public string Reason { get; } = dto.Reason;
    public string RetryText { get; } = $"{dto.RetryCount}/5";
    public string StatusText { get; } = dto.Status switch
    {
        "quarantined" => "已隔离",
        "skipped" => "已跳过",
        _ => "待重试",
    };
}

/// <summary>
/// 合并页左侧的一个"位置"：本地同步文件夹，或已配对设备的远端目录。
/// 两者共用一套列表，靠 <see cref="IsRemote"/> 区分行为（远端只读、只能手动刷新）。
///
/// 文件夹额外带上"健康度"（状态、失败数、暂停）与"共享给谁"：
/// 合并页之后这里就是用户唯一的入口，缺一样就会逼人回到别处找。
/// </summary>
public sealed class LocationItemViewModel(string id, string name, string detail, bool isRemote)
{
    /// <summary>文件夹 ID 或设备 ID（喂给 IPC）。</summary>
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Detail { get; } = detail;
    public bool IsRemote { get; } = isRemote;
    public bool IsLocal => !IsRemote;
    public string KindText => IsRemote ? "远程" : "本地";

    /// <summary>文件夹状态（同步中 / 已暂停 / 有失败…）。远端位置留空。</summary>
    public string StateText { get; init; } = string.Empty;

    /// <summary>未解决的失败项数量。0 时不画徽标。</summary>
    public int Failures { get; init; }

    public bool HasFailures => Failures > 0;
    public string FailureBadge => Failures > 99 ? "99+" : Failures.ToString();

    public bool Paused { get; init; }

    /// <summary>共享说明（"只读共享（2 台指定设备）" / "不共享"）。远端位置留空。</summary>
    public string ShareText { get; init; } = string.Empty;

    /// <summary>是否对外共享。用布尔而不是让视图比对文本：颜色/徽标要跟着它走。</summary>
    public bool IsShared { get; init; }

    public bool HasShareText => ShareText.Length > 0;

    /// <summary>重建列表时用它判断"还是同一个位置"；本地与远端的 ID 空间不同，必须带前缀。</summary>
    public string Key => (IsRemote ? "peer:" : "folder:") + Id;

    /// <summary>
    /// 该行**显示内容**的签名。每秒推送的 <c>Refresh</c> 只替换签名变化的行：
    /// 无条件替换会触发 ListBox 的 Replace，选中项被短暂置空，右栏详情（含下拉）随宿主
    /// 隐藏而关闭 —— 表现就是"下拉点开就收回"。内容没变就不该动列表。
    /// </summary>
    public string ContentSignature =>
        $"{Key}|{Name}|{Detail}|{StateText}|{Failures}|{Paused}|{ShareText}|{IsShared}";
}

/// <summary>共享级别的下拉项。<see cref="Key"/> 与配置/IPC 的文本一一对应（不翻译键）。</summary>
public sealed record ShareChoice(string Key, string Label, string Hint);

/// <summary>
/// 共享白名单的一行：一台已配对设备 + 是否勾选。
///
/// 一个都不勾 = 收窄到"所有已配对设备"（与服务端同一套语义）。
/// 这样界面不需要"全选"，也不会出现"全勾"和"不勾"两种写法表示同一件事的歧义。
/// </summary>
public sealed class ShareTargetViewModel(string deviceId, string name, bool isChecked) : ObservableObject
{
    private bool _isChecked = isChecked;

    /// <summary>完整设备 id（Base32）；IPC 接受完整 id，也接受 16 位短 id。</summary>
    public string DeviceId { get; } = deviceId;

    public string Name { get; } = name;

    public bool IsChecked
    {
        get => _isChecked;
        set => SetProperty(ref _isChecked, value);
    }
}

/// <summary>目录树里的一个节点。目录可展开，文件可选中预览。</summary>
public sealed class FileNodeViewModel : ObservableObject
{
    public FileNodeViewModel(string relativePath, bool isDirectory, long size, DateTimeOffset modifiedAt)
    {
        RelativePath = relativePath;
        IsDirectory = isDirectory;
        Size = size;
        Name = relativePath[(relativePath.LastIndexOf('/') + 1)..];
        SizeText = isDirectory ? string.Empty : Formatters.Bytes(size);
        ModifiedText = isDirectory || modifiedAt == DateTimeOffset.MinValue
            ? string.Empty
            : Formatters.Relative(modifiedAt, DateTimeOffset.Now);
        Language = isDirectory || Path.GetExtension(relativePath) is not { Length: > 1 } ext
            ? "plaintext"
            : LanguageId(ext[1..].ToLowerInvariant());
    }

    /// <summary>
    /// 扩展名 → Monaco 语言 id。CodeEditor 的 <c>LanguageId</c> 只认 id（csharp）
    /// 或名字（C#），不认扩展名（cs）；不映射的话预览会全部退回纯文本。
    /// </summary>
    private static string LanguageId(string ext) => ext switch
    {
        "cs" => "csharp",
        "js" or "mjs" or "cjs" or "jsx" => "javascript",
        "ts" or "tsx" => "typescript",
        "json" or "jsonc" => "json",
        "xml" or "xaml" or "axaml" or "csproj" or "props" or "targets" or "svg" => "xml",
        "html" or "htm" => "html",
        "css" => "css",
        "md" or "markdown" => "markdown",
        "py" => "python",
        "rs" => "rust",
        "go" => "go",
        "java" => "java",
        "c" => "c",
        "h" or "hpp" or "cpp" or "cc" or "cxx" => "cpp",
        "sh" or "bash" => "shell",
        "ps1" or "psm1" => "powershell",
        "yml" or "yaml" => "yaml",
        "toml" => "toml",
        "ini" or "cfg" or "conf" => "ini",
        "sql" => "sql",
        "diff" or "patch" => "diff",
        _ => "plaintext",
    };

    public string RelativePath { get; }
    public string Name { get; }
    public bool IsDirectory { get; }
    public bool IsFile => !IsDirectory;

    /// <summary>字节大小。「跳到文件末尾」要拿它算偏移，只有 <see cref="SizeText"/> 是格式化过的，算不了。</summary>
    public long Size { get; }
    public string SizeText { get; }
    public string ModifiedText { get; }
    public string Language { get; }

    /// <summary>平铺索引 → 树时一次建成，浏览期间不再变，所以用 List 而不是 ObservableCollection。</summary>
    public List<FileNodeViewModel> Children { get; } = [];

    private bool _isExpanded;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }
}

/// <summary>树构建器的输入一行：本地与远端的文件列表共用这一种形状。</summary>
public readonly record struct FileTreeEntry(
    string RelativePath,
    bool IsDirectory,
    long Size,
    DateTimeOffset ModifiedAt);

/// <summary>
/// 把"相对路径列表"摊成目录树。本地列表只有文件（目录要在这里合成），
/// 远端索引两者都给；重复条目按路径去重，目录排在文件前面、同级按名字排序。
/// </summary>
public static class FileTree
{
    /// <summary>节点上限：挡住"十万个文件拼一棵树"把 UI 线程拖死。</summary>
    public const int MaxNodes = 5000;

    public static (IReadOnlyList<FileNodeViewModel> Roots, bool Truncated) Build(
        IEnumerable<FileTreeEntry> entries,
        int maxNodes = MaxNodes)
    {
        var roots = new List<FileNodeViewModel>();
        var byPath = new Dictionary<string, FileNodeViewModel>(StringComparer.Ordinal);
        var count = 0;
        var truncated = false;

        foreach (var entry in entries)
        {
            var path = Normalize(entry.RelativePath);
            if (path.Length == 0)
            {
                continue;
            }

            if (EnsureNode(path, entry.IsDirectory, entry.Size, entry.ModifiedAt,
                    roots, byPath, ref count, maxNodes, ref truncated) is null)
            {
                break;
            }
        }

        Sort(roots);
        return (roots, truncated);
    }

    private static FileNodeViewModel? EnsureNode(
        string path,
        bool isDirectory,
        long size,
        DateTimeOffset modifiedAt,
        List<FileNodeViewModel> roots,
        Dictionary<string, FileNodeViewModel> byPath,
        ref int count,
        int maxNodes,
        ref bool truncated)
    {
        if (byPath.TryGetValue(path, out var existing))
        {
            return existing;
        }

        if (count >= maxNodes)
        {
            truncated = true;
            return null;
        }

        var node = new FileNodeViewModel(path, isDirectory, size, modifiedAt);
        byPath[path] = node;
        count++;

        var slash = path.LastIndexOf('/');
        if (slash < 0)
        {
            roots.Add(node);
            return node;
        }

        // 本地文件列表里没有目录条目：父目录在这里合成。
        var parent = EnsureNode(
            path[..slash], true, 0, DateTimeOffset.MinValue,
            roots, byPath, ref count, maxNodes, ref truncated);
        if (parent is null)
        {
            return null;
        }

        parent.Children.Add(node);
        return node;
    }

    private static void Sort(List<FileNodeViewModel> nodes)
    {
        nodes.Sort(static (a, b) => a.IsDirectory != b.IsDirectory
            ? a.IsDirectory ? -1 : 1
            : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        foreach (var node in nodes)
        {
            if (node.Children.Count > 0)
            {
                Sort(node.Children);
            }
        }
    }

    private static string Normalize(string? relativePath) =>
        string.IsNullOrWhiteSpace(relativePath)
            ? string.Empty
            : relativePath.Replace('\\', '/').Trim().Trim('/');
}

/// <summary>
/// 差异视图的一行。三种来源：文件内容的 <c>+/−/空格</c> 行、块头（<c>@@ … @@</c>）、提示行
/// （"该块过大，只显示了一部分"）。后两种不是文件内容，<see cref="IsNote"/> 让视图能把它们画淡。
/// </summary>
public sealed class DiffLineViewModel
{
    public DiffLineViewModel(DiffLine line)
    {
        Marker = line.Kind switch
        {
            DiffKind.Added => "+",
            DiffKind.Removed => "−",
            _ => " ",
        };
        Text = line.Text;
        IsAdded = line.Kind == DiffKind.Added;
        IsRemoved = line.Kind == DiffKind.Removed;
    }

    private DiffLineViewModel(string marker, string text)
    {
        Marker = marker;
        Text = text;
        IsNote = true;
    }

    /// <summary>块头或说明。<c>@</c> 前缀不会和任何文件内容行的标记冲突（正文只有空格/+/−）。</summary>
    public static DiffLineViewModel Note(string text) => new("@", text);

    public string Marker { get; }
    public string Text { get; }
    public bool IsAdded { get; }
    public bool IsRemoved { get; }
    public bool IsNote { get; }
}

/// <summary>设置页的分类项。</summary>
public sealed record SettingRow(string Group, string Key, string Label, string Detail);

/// <summary>
/// 下拉过滤器选项。重写 ToString 让 ComboBox 直接显示中文标题，
/// 避免为每个 ComboBox 再写一个 DisplayMemberBinding。
/// </summary>
public sealed record FilterOption(string Key, string Title)
{
    public override string ToString() => Title;
}
