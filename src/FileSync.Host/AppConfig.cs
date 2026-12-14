namespace FileSync.Host;

/// <summary>
/// <c>fsync.json</c> 的模型（HOST-M03）。
///
/// **只放用户真会改的**：同步根、对端、限速、版本库策略、端口。
/// 块大小档位、信用窗口、批量条数一律写死在代码里（PR4-05）——那些是协议常量，
/// 一改就会让对端算出不同的块边界，做成"配置项"只会制造不可复现的故障。
///
/// 全部 <c>init</c> + 数组：配置在启动时读一次，之后只读。可变模型会让"谁改了配置"
/// 变成需要考古的问题；写回走 <c>with</c> 表达式，改动点在代码里显式可见。
///
/// UI 偏好（主题、语言、托盘）**不在这里**：它们是 UI 的状态，且与本机路径无关；
/// 混进来会让"把配置拷到另一台机器"这种常见操作把别人的主题也带过去。
/// </summary>
public sealed record AppConfig
{
    /// <summary>配置结构版本。比程序支持的高 → 拒绝启动（宁可不跑，也不要按旧字段猜）。</summary>
    public int SchemaVersion { get; init; } = ConfigLoader.CurrentSchemaVersion;

    /// <summary>本机身份。首次生成后**永不改变**：它进入版本向量的键，改了等于换一台设备。</summary>
    public DeviceSection Device { get; init; } = new();

    /// <summary>监听参数。</summary>
    public ServerSection Server { get; init; } = new();

    /// <summary>索引库位置（相对配置目录，或绝对路径）。</summary>
    public IndexSection Index { get; init; } = new();

    /// <summary>同步根列表。顺序即 UI 展示顺序。</summary>
    public FolderSection[] Folders { get; init; } = [];

    /// <summary>已配对的对端。</summary>
    public PeerSection[] Peers { get; init; } = [];

    /// <summary>限速与并发。</summary>
    public LimitSection Limits { get; init; } = new();

    /// <summary>预览/比较的读取上限。</summary>
    public PreviewSection Preview { get; init; } = new();

    /// <summary>版本库策略。</summary>
    public VersioningSection Versioning { get; init; } = new();
}

/// <summary>
/// 预览/比较的**总量**预算（<c>preview.maxBytes</c>）。本地读盘与远端拉块用同一个值。
/// 这是**用户会按文件类型调的**：源码目录想要更大，日志/数据目录保持默认 ——
/// 所以它属于配置，而块大小、信用窗口那些协议常量不属于（见本文件头注释）。
/// <para>
/// 注意语义：它是"一次预览最多给界面多少"，**不是"一帧装多少"**。单页装多少由
/// <see cref="FileSync.Core.PreviewPager.MaxPageBytes"/> 决定（480 KiB，受 1 MiB IPC 帧约束），
/// 超出部分按页续取 —— 所以这里可以比一帧大得多。
/// </para>
/// </summary>
public sealed record PreviewSection
{
    /// <summary>默认 256 KiB：够看清一个源码文件的开头，且 LOH 分配可控。</summary>
    public const int DefaultBytes = 256 * 1024;

    /// <summary>下限。再小预览就没有信息量了，只是白花一次 IPC 往返。</summary>
    public const int MinBytes = 4 * 1024;

    /// <summary>
    /// 总量上限 16 MiB。这是**产品上限**而不是协议上限：再大界面也读不动，
    /// 而且每次"继续加载"都要重新读盘 + 重新编码一帧，收益递减。
    /// </summary>
    public const int TotalUpperBytes = 16 * 1024 * 1024;

    public int MaxBytes { get; init; } = DefaultBytes;
}

/// <summary>本机设备身份。`Id` 是 Base32 指纹文本（56 字符，见 <c>DeviceId</c>）。</summary>
public sealed record DeviceSection
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;
}

/// <summary>监听参数。默认 8385：避开 Syncthing 的 8384（评审小问题 ⑤）。</summary>
public sealed record ServerSection
{
    public const int DefaultPort = 8385;

    public int Port { get; init; } = DefaultPort;

    /// <summary>绑定地址。默认只绑回环，改成 <c>0.0.0.0</c> 是显式的对外暴露动作。</summary>
    public string Bind { get; init; } = "127.0.0.1";
}

/// <summary>索引库位置。默认与配置同目录的 <c>index.db</c>。</summary>
public sealed record IndexSection
{
    public string File { get; init; } = "index.db";
}

/// <summary>
/// 一个同步根。<c>Id</c> 是稳定标识（跨重命名不变），<c>Path</c> 是绝对路径。
/// </summary>
public sealed record FolderSection
{
    public string Id { get; init; } = string.Empty;

    public string Label { get; init; } = string.Empty;

    public string Path { get; init; } = string.Empty;

    /// <summary>sendReceive / sendOnly / receiveOnly。默认双向。</summary>
    public string Mode { get; init; } = "sendReceive";

    /// <summary>
    /// 权威轴（ADR-023：与 <see cref="Mode"/> 的方向轴**分开**，不合并）：
    /// <c>peer</c> / <c>primary</c> / <c>mirror</c> / <c>backup</c>。默认 <c>peer</c>（无主）。
    ///
    /// 它只回答"两边同时改了同一路径时谁赢"，不回答"能不能收/发"（那是 <see cref="Mode"/>）。
    /// 合成一个键会让 <c>mirror</c> 还得再说一遍主端是谁，配置立刻出现自相矛盾的组合。
    /// </summary>
    public string Authority { get; init; } = "peer";

    /// <summary>
    /// 主端设备 id（16 位十六进制短 id，或 Base32 全 id）。
    /// 仅 <c>primary</c>/<c>mirror</c>/<c>backup</c> 有意义；<c>peer</c> 下必须留空。
    /// </summary>
    public string Primary { get; init; } = string.Empty;

    /// <summary>暂停只影响调度，不删索引（暂停不该让数据看起来"没了"）。</summary>
    public bool Paused { get; init; }

    /// <summary>
    /// 共享策略：**谁能通过 <c>--serve</c> 看到并读取这个目录**。
    /// 与 <see cref="Mode"/>（同步方向）、<see cref="Authority"/>（并发裁决）是三条正交的轴。
    /// 默认不共享 —— 不做配置就连"这个目录存在"都不告诉对端。
    /// </summary>
    public ShareSection Share { get; init; } = new();
}

/// <summary>
/// 一个同步根对外的共享策略。
///
/// 只有两档：<c>none</c> / <c>read</c>。没有 <c>full</c> —— 当前协议只有读方向
/// （索引 + 块），写/删还没进协议；加一个不生效的档位等于骗人（见 <c>ShareAccess</c>）。
/// </summary>
public sealed record ShareSection
{
    /// <summary>
    /// <c>read</c>（默认：已配对设备可读）/ <c>none</c>（明确关掉共享，<c>--serve</c> 会拒绝启动）。
    /// 默认 read 而不是 none 是有意的：配对本身已经是逐指纹确认过的强授权，
    /// 再要求为每个目录显式开一遍，只会让人随手全开 —— 真正收窄权限靠的是 <see cref="With"/>。
    /// </summary>
    public string Access { get; init; } = "read";

    /// <summary>
    /// 白名单：设备 id（16 位短 id 或 Base32 全 id）。**空 = 所有已配对设备**。
    /// 写本机 id 会被判错：那不是"谁能访问我"，是把方向搞反了。
    /// </summary>
    public string[] With { get; init; } = [];

    /// <summary>
    /// 显式允许**未配对**设备读取（默认 <c>false</c>）。
    ///
    /// 只在"白名单为空且一台设备都没配对"时才有意义；那是临时发布/门禁场景，
    /// 明确写下来才生效。**默认 false 是本轮修掉的洞**：以前这种情况被静默解释成
    /// "不限制对端"，一个还没配对的实例执行 <c>--serve</c> 就等于对全网开放。
    ///
    /// 与"白名单非空"或"<c>access=none</c>"同时出现属于自相矛盾配置，加载时判错 ——
    /// 一个永远不生效的开关比没有这个开关更坏。
    /// </summary>
    public bool AllowUnpaired { get; init; }
}

/// <summary>已配对的对端。<c>Fingerprint</c> 是用户逐字确认过的证书指纹。</summary>
public sealed record PeerSection
{
    public string DeviceId { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Address { get; init; } = string.Empty;

    public string Fingerprint { get; init; } = string.Empty;
}

/// <summary>限速（kbps，0 = 不限）与并发连接数。</summary>
public sealed record LimitSection
{
    public int UpKbps { get; init; }

    public int DownKbps { get; init; }

    public int Connections { get; init; } = 4;
}

/// <summary>
/// 版本库策略：<c>off</c>（不备份）/ <c>staggered</c>（默认）/ <c>simple</c>（留最近 <see cref="Keep"/> 份）/
/// <c>keepAll</c>（备份但不修剪）/ <c>trashcan</c>（仅删项备份）。
/// 与 <c>VersionStrategyKind</c> 的映射在组合根做（配置层不认识业务枚举）。
/// </summary>
public sealed record VersioningSection
{
    public string Policy { get; init; } = "staggered";

    /// <summary>保留份数；0 表示按策略的默认上限。</summary>
    public int Keep { get; init; }
}
