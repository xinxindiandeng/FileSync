namespace FileSync.Ipc;

// UI 与 daemon 之间的全部 DTO。
// 约定：只暴露 UI 需要的字段，不把同步域内部结构（版本向量、块映射）漏进契约。
// 字段单位统一为：时间 = 本地可读的 DateTimeOffset，字节 = byte，速率 = byte/s。

/// <summary>全局状态，概览页四张指标卡的数据源。</summary>
public sealed record StatusDto(
    string DaemonVersion,
    int UptimeSeconds,
    string State,
    int Folders,
    int PendingFiles,
    long BytesPerSec,
    int Conflicts,
    int FailedItems,
    long TransferredToday);

/// <summary>
/// 文件夹快照。进度字段由 daemon 计算（P2：一个数字只有一个来源），
/// UI 只负责格式化显示，不做字节加减。
/// </summary>
public sealed record FolderDto(
    string Id,
    string Name,
    string Path,
    string Mode,
    string State,
    int Files,
    int Pending,
    int Done,
    int Failures,
    long TotalBytes,
    long DoneBytes,
    long BytesPerSec,
    DateTimeOffset LastSyncedAt);

/// <summary>文件夹详情页头部的失败统计。</summary>
public sealed record FolderDetailDto(
    FolderDto Folder,
    int Unreadable,
    int Quarantined,
    int Skipped);

/// <summary>单个失败项。每行都必须能对应一个可执行动作（P3）。</summary>
public sealed record FailureDto(
    string Path,
    string Stage,
    string Code,
    string Reason,
    int RetryCount,
    string Status);

/// <summary>分页载荷。首屏只取 200 条，避免一次拉 10 万条（§12.2）。</summary>
public sealed record PageDto<T>(T[] Items, string? Next);

/// <summary>冲突的一侧（本地或远端）的元数据。</summary>
public sealed record ConflictSideDto(
    string Device,
    DateTimeOffset ModifiedAt,
    long Size,
    string Hash,
    string? CopyPath);

/// <summary>
/// 冲突卡。IfUnchanged 是乐观并发令牌：
/// 提交裁决时必须带回，防止"用户看到的是旧状态"。
/// </summary>
public sealed record ConflictDto(
    string Id,
    string Path,
    DateTimeOffset DetectedAt,
    ConflictSideDto Local,
    ConflictSideDto Remote,
    string Reason,
    string Suggestion,
    string IfUnchanged);

/// <summary>冲突证据链，供详情/解释区使用。</summary>
public sealed record ConflictExplainDto(
    ConflictSideDto Local,
    ConflictSideDto Remote,
    string Reason,
    string Suggestion);

/// <summary>设备（对端）状态。</summary>
public sealed record PeerDto(
    string DeviceId,
    string Name,
    string State,
    string Address,
    int LatencyMs,
    long BytesPerSec,
    string Protocol,
    DateTimeOffset LastHandshake);

/// <summary>活动事件。Level 取 info / warning / error。</summary>
public sealed record EventDto(
    long Seq,
    DateTimeOffset At,
    string Level,
    string Folder,
    string Message,
    string? Code);

/// <summary>设置页全量数据。</summary>
public sealed record SettingsDto(
    bool AutoStart,
    bool CloseToTray,
    string Language,
    string Theme,
    string Accent,
    string Motion,
    int ListenPort,
    int LimitUpKbps,
    int LimitDownKbps,
    string IndexPath,
    string LogLevel,
    int ConcurrentConnections,
    string Version);

/// <summary>命令类方法的统一返回。</summary>
public sealed record CommandResultDto(bool Ok, string? Message);

/// <summary>设置更新结果：RestartRequired 告诉 UI 是否要提示重启服务。</summary>
public sealed record SettingsUpdateResultDto(bool Ok, bool RestartRequired, string? Message);

/// <summary>诊断包导出结果：只给路径，UI 负责"打开所在目录"。</summary>
public sealed record DiagnosticsResultDto(string Path, long SizeBytes);

// ───────────────────────── 请求参数 ─────────────────────────

/// <summary>只带文件夹 id 的写操作参数。</summary>
public sealed record FolderRefDto(string Id);

/// <summary>添加同步文件夹参数。Path 是本机绝对路径（可来自选择器或拖拽）。</summary>
public sealed record FolderAddDto(string Path);

/// <summary>冲突裁决参数。</summary>
public sealed record ConflictResolveDto(string Id, string Keep, string IfUnchanged);

/// <summary>添加设备参数。指纹由用户逐字确认后传入（§6.4）。</summary>
public sealed record PeerAddDto(string DeviceId, string? Address, string Fingerprint);

/// <summary>设备移除参数。</summary>
public sealed record PeerRemoveDto(string DeviceId);

/// <summary>事件查询参数。</summary>
public sealed record EventQueryDto(long? Since, string? Level, string? FolderId, int Limit);

/// <summary>订阅参数。Since 用于断线补发。</summary>
public sealed record SubscribeDto(string[] Topics, long Since);

/// <summary>文件页的一行：相对路径 + 大小 + 修改时间。</summary>
public sealed record FileItemDto(string RelativePath, long Size, DateTimeOffset ModifiedAt);

/// <summary>文件列表结果。Truncated 表示大文件夹只返回了前 N 个。</summary>
public sealed record FileListResultDto(FileItemDto[] Items, bool Truncated);

/// <summary>按"文件夹 + 相对路径"读取一个文件（预览与比较共用）。</summary>
public sealed record FileReadDto(string FolderId, string RelativePath);

/// <summary>文本预览。Binary 为真时 Text 为 null（不猜编码、不塞乱码）。</summary>
public sealed record FilePreviewDto(
    string RelativePath,
    long Size,
    DateTimeOffset ModifiedAt,
    string? Text,
    bool Binary,
    bool Truncated,
    string? Message);

/// <summary>远端浏览：按设备 ID 读取该设备 --serve 暴露的那一份索引。</summary>
public sealed record RemoteDeviceRefDto(string DeviceId);

/// <summary>远端预览：设备 ID + 对端索引里的相对路径。</summary>
public sealed record RemoteReadDto(string DeviceId, string RelativePath);

/// <summary>远端目录树的一条。IsDirectory 为真时 Size 无意义。</summary>
public sealed record RemoteTreeItemDto(
    string RelativePath,
    bool IsDirectory,
    long Size,
    DateTimeOffset ModifiedAt);

/// <summary>
/// 远端目录树。Ok=false 时 Message 说明原因（设备不存在、地址不可用、连接失败…），
/// 不抛异常 —— "对端不可达"是浏览的常态，不是故障。
/// </summary>
public sealed record RemoteTreeDto(
    bool Ok,
    string? Message,
    string Folder,
    RemoteTreeItemDto[] Items,
    bool Truncated);

/// <summary>与最近一份历史版本快照比较。VersionLabel 是快照时间（本地可读）。</summary>
public sealed record FileCompareDto(
    string RelativePath,
    string? Local,
    string? Version,
    string? VersionLabel,
    bool Binary,
    bool Truncated,
    string? Message);

/// <summary>
/// 设置补丁。只有非 null 字段会被应用，避免"整对象覆盖"带来的竞态。
/// </summary>
public sealed record SettingsPatchDto(
    bool? AutoStart,
    bool? CloseToTray,
    string? Language,
    string? Theme,
    string? Accent,
    string? Motion,
    int? ListenPort,
    int? LimitUpKbps,
    int? LimitDownKbps,
    string? IndexPath,
    string? LogLevel,
    int? ConcurrentConnections);
