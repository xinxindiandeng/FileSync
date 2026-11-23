using FileSync.Ipc;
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
    public string StateText { get; } = State(dto.State);
    public string FilesText { get; } = $"{dto.Files} 个文件";
    public string FailuresText { get; } = dto.Failures > 0 ? $"{dto.Failures} 个失败" : "无失败";
    public bool HasFailures { get; } = dto.Failures > 0;
    public bool IsPaused { get; } = dto.State == "paused";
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

    private static string State(string state) => state switch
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
        KeepLocalCommand = new AsyncRelayCommand(() => resolve?.Invoke(this, "local") ?? Task.CompletedTask);
        KeepRemoteCommand = new AsyncRelayCommand(() => resolve?.Invoke(this, "remote") ?? Task.CompletedTask);
        KeepBothCommand = new AsyncRelayCommand(() => resolve?.Invoke(this, "both") ?? Task.CompletedTask);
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

    /// <summary>记录一次失败原因。</summary>
    public void SetError(string text) => ErrorText = text;

    private static string Short(string hash) =>
        hash.Length <= 12 ? hash : $"{hash[..7]}…{hash[^4..]}";
}

/// <summary>设备行。</summary>
public sealed class PeerItemViewModel
{
    public PeerItemViewModel(PeerDto dto, Func<PeerItemViewModel, Task>? remove = null)
    {
        DeviceId = dto.DeviceId;
        Name = dto.Name;
        StateText = dto.State == "online" ? "在线" : "离线";
        IsOnline = dto.State == "online";
        Address = dto.Address;
        LatencyText = dto.LatencyMs > 0 ? $"{dto.LatencyMs} ms" : "—";
        RateText = Formatters.Rate(dto.BytesPerSec);
        Protocol = dto.Protocol;
        LastHandshakeText = Formatters.Relative(dto.LastHandshake, DateTimeOffset.Now);
        RemoveCommand = new AsyncRelayCommand(() => remove?.Invoke(this) ?? Task.CompletedTask);
    }

    public string DeviceId { get; }
    public string Name { get; }
    public string StateText { get; }
    public bool IsOnline { get; }
    public string Address { get; }
    public string LatencyText { get; }
    public string RateText { get; }
    public string Protocol { get; }
    public string LastHandshakeText { get; }
    public AsyncRelayCommand RemoveCommand { get; }
}

/// <summary>活动时间线的一条。</summary>
public sealed class EventItemViewModel(EventDto dto)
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
    public string Folder { get; } = dto.Folder;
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
