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
    DateTimeOffset LastSyncedAt)
{
    /// <summary>
    /// 权威轴（与 <c>Mode</c> 的方向轴分开）：<c>peer</c> / <c>primary</c> /
    /// <c>mirror</c> / <c>backup</c>。用 init 而不是位置参数，是为了让既有构造点
    /// 不必为一个"老配置默认为 peer"的字段全员改签名。
    /// </summary>
    public string Authority { get; init; } = "peer";

    /// <summary>主端设备 id（16 位十六进制短 id）；无主端时为空。</summary>
    public string Primary { get; init; } = string.Empty;

    /// <summary>主端的可读名字（找不到对应设备时为空，UI 退回显示短 id）。</summary>
    public string PrimaryLabel { get; init; } = string.Empty;

    /// <summary>
    /// 主端是否就是本机。单独给一个布尔值而不是让 UI 比 <c>Primary</c> 与自己的 id：
    /// UI 根本拿不到本机 id（它是 daemon 的身份，不在契约里），
    /// 让它去比会迫使 UI 从别处猜一个"我"。
    /// </summary>
    public bool PrimaryIsSelf { get; init; }

    /// <summary>共享访问级别：<c>none</c> / <c>read</c>（第三条正交的轴：谁能看见这个目录）。</summary>
    public string Share { get; init; } = "read";

    /// <summary>共享白名单（16 位短 id）。空 = 收窄到"已配对设备"。</summary>
    public string[] ShareWith { get; init; } = [];

    /// <summary>白名单里那些设备的名字（找不到的空着，UI 退回显示短 id）。</summary>
    public string[] ShareWithLabels { get; init; } = [];

    /// <summary>共享策略的一句话说明，由 daemon 生成（避免 UI 各写一份中文）。</summary>
    public string ShareText { get; init; } = string.Empty;

    /// <summary>
    /// 白名单勾选项：每台已配对设备 + "是否在名单里"。
    ///
    /// 由 daemon 算而不是 UI 算：白名单存的是 16 位短 id，而设备 id 是 56 字符 Base32，
    /// 归一化要用 Core 的 <c>DeviceId</c> —— UI 层刻意不引用 Core。
    /// </summary>
    public ShareTargetDto[] ShareTargets { get; init; } = [];
}

/// <summary>共享白名单的一行：设备 + 是否勾选。<c>DeviceId</c> 用完整 Base32，UI 直接回传。</summary>
public sealed record ShareTargetDto(string DeviceId, string Name, bool Checked);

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

/// <summary>
/// 分页预览请求。Offset 是本页起点（字节），Length 为 0 表示"由服务端按帧预算决定"；
/// Token 是上一页带回的内容指纹，跨页不一致时服务端拒发（文件在两页之间被改了）。
/// <para>
/// <c>AlignToLine</c> 只用于**新的预览起点**：把 Offset 推到下一行行首再读（用户给的位置多半在行中间）。
/// 翻页续读必须保持 false —— 超大单行文件的下一页起点本来就在行中间，对齐会把中间那段整段跳过。
/// 老 daemon 不认识这个字段，反序列化时按默认 false 处理，行为与升级前一致。
/// </para>
/// </summary>
public sealed record PreviewPageRequestDto(
    string FolderId,
    string RelativePath,
    long Offset,
    int Length = 0,
    string Token = "",
    bool AlignToLine = false,
    long WindowStart = -1);

/// <summary>按行定位请求。<c>Line</c> 从 1 开始（与界面行号一致）。</summary>
public sealed record PreviewSeekRequestDto(string FolderId, string RelativePath, long Line);

/// <summary>
/// 按行定位结果。<c>Offset</c> 是该行起始字节，可直接作为分页请求的起点；
/// <c>Exact=false</c> 表示文件没有这么多行（Offset 落在最后一行，<c>Line</c> 是**实际总行数**），
/// 界面应提示"文件只有 N 行"而不是假装跳到了第 M 行。
/// </summary>
public sealed record PreviewSeekDto(
    string RelativePath,
    long Size,
    long Offset,
    long Line,
    bool Exact,
    string Token);

/// <summary>
/// 分页预览的一页。<c>Next == Size</c> 表示到底；<c>Truncated</c> 表示命中总量上限
/// （<c>preview.maxBytes</c>），两者不是一回事：前者"文件没了"，后者"按设置不再给"。
/// <c>AtLineStart=false</c> 表示本页首字符不是行首（上一页把一行切断了，超大单行文件才会出现）。
/// </summary>
public sealed record PreviewPageDto(
    string RelativePath,
    long Size,
    DateTimeOffset ModifiedAt,
    long Offset,
    long Next,
    string Token,
    string? Text,
    bool AtLineStart,
    bool Truncated,
    bool Binary,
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
    bool Truncated,
    string Label = "",
    string Access = "");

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
/// 分段对比请求。<c>From</c> 是改动块序号（0 基，**只数改动块**，不数相同的块 ——
/// 界面的「下一处」按钮走一步就是一个改动）；<c>Count = 0</c> 表示"由服务端按字节预算决定"。
/// </summary>
public sealed record CompareHunksRequestDto(
    string FolderId,
    string RelativePath,
    int From = 0,
    int Count = 0);

/// <summary>
/// 一处改动。行号 **1 基**（与界面显示一致，0 基在这里只会在某处漏加 1），
/// 两侧文本是该块内完整的行（用 <c>\n</c> 连接、不带尾随换行）。
/// <para>
/// <c>OldCount = 0</c> 是纯新增、<c>NewCount = 0</c> 是纯删除 —— 界面按这个画"只加"或"只删"，
/// 不能把 0 当成"没数据"。
/// </para>
/// </summary>
public sealed record DiffHunkDto(
    int OldLine,
    int OldCount,
    int NewLine,
    int NewCount,
    string OldText,
    string NewText,
    bool Clipped);

/// <summary>
/// 分段对比结果。<c>Next</c> 是下一次请求该传的 <c>from</c>，等于 <c>TotalHunks</c> 表示到底。
/// <para><c>GaveUp</c> 与 <c>TooLarge</c> 是两件事：</para>
/// <list type="bullet">
/// <item><c>GaveUp</c>：算出来了，但某段太碎/太深被整体标成"换了"，**不是最小差异**；</item>
/// <item><c>TooLarge</c>：根本没算（文件或行数超硬上界），<c>Hunks</c> 为空。</item>
/// </list>
/// </summary>
public sealed record FileHunksDto(
    string RelativePath,
    string? VersionLabel,
    int OldLines,
    int NewLines,
    int ChangedLines,
    int TotalHunks,
    int Next,
    DiffHunkDto[] Hunks,
    bool GaveUp,
    bool TooLarge,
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

/// <summary>
/// 同步计划请求。<c>DeviceId</c> 为空时取第一个已配对设备 ——
/// "看计划"是高频动作，不该强制用户先选设备（单设备用户永远只有一个选项）。
/// </summary>
public sealed record PlanRequestDto(string FolderId, string? DeviceId);

/// <summary>
/// 计划里的一行。枚举以**字符串**下发（<c>Push</c> / <c>Conflict</c> …），
/// 中文由 UI 映射：契约里放本地化文本，换语言时会让历史日志与旧界面互相看不懂。
///
/// <c>LocalModifiedAt</c>/<c>RemoteModifiedAt</c> 为 null 表示该侧没有这条（不是"1970 年"）。
/// <c>LocalVersion</c>/<c>RemoteVersion</c> 是**各自设备**的写入次数，只用于展示，
/// **不可用来比较谁更新**（两者互不包含时就是并发）。
/// </summary>
public sealed record PlanRowDto(
    string Path,
    string Relation,
    string Action,
    string Winner,
    DateTimeOffset? LocalModifiedAt,
    DateTimeOffset? RemoteModifiedAt,
    ulong LocalVersion,
    ulong RemoteVersion,
    string Direction,
    string Reason);

/// <summary>
/// 一份计划。<c>Ok=false</c> 时 <c>Error</c> 是可直接展示的原因（连不上/没配对），
/// 与远端浏览同一约定：连不上是常态，不是异常。
/// </summary>
public sealed record SyncPlanDto(
    bool Ok,
    string? Error,
    string FolderId,
    string Peer,
    string Authority,
    string AuthorityText,
    PlanRowDto[] Rows,
    int Conflicts,
    int Pushes,
    int Pulls);

/// <summary>
/// 设置权威策略。<c>Mode</c> 取 <c>peer</c>/<c>primary</c>/<c>mirror</c>/<c>backup</c>；
/// <c>Primary</c> 只在非 <c>peer</c> 时有意义（<c>peer</c> 带主端会被配置层判错）。
/// </summary>
public sealed record AuthoritySetDto(string FolderId, string Mode, string? Primary);

/// <summary>
/// 设置某个同步根的共享策略（第三条正交的轴：谁能看见这个目录）。
/// <c>Access</c> 取 <c>none</c> / <c>read</c>；<c>With</c> 为空 = 收窄到"已配对设备"。
/// </summary>
public sealed record ShareSetDto(string FolderId, string Access, string[]? With);
