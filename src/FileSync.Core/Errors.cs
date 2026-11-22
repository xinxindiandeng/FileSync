using System.Collections.Frozen;
using System.Runtime.InteropServices;

namespace FileSync.Core;

/// <summary>
/// 全仓错误码。数值等于 <c>FS-xxxx</c> 的后四位；一经发布不可改语义、不可复用编号（PR4-03）。
/// </summary>
public enum ErrorCode
{
    Unknown = 1000,
    IoFailure = 1001,
    Cancelled = 1002,

    UsnJournalDeleted = 2001,
    UsnOverflow = 2002,
    FswOverflow = 2003,
    PathTooLong = 2004,
    InvalidFileName = 2005,
    CloudPlaceholder = 2006,

    SharingViolation = 3001,
    AccessDenied = 3002,
    DiskFull = 3003,
    FileVanished = 3004,
    ChangedDuringRead = 3005,
    IndexCorrupt = 3006,
    SchemaTooNew = 3007,
    QuotaExceeded = 3008,

    FrameTooLarge = 4001,
    ProtocolMismatch = 4002,
    BlockUnavailable = 4003,
    HandshakeFailed = 4004,
    CertRejected = 4005,

    VersionRegression = 5001,
    IllegalTransition = 5002,
    RetryExhausted = 5003,
    FolderFaulted = 5004,

    ConfigInvalid = 6001,
    PortInUse = 6002,
    IpcUnavailable = 6003,
    WebTokenInvalid = 6004,
    SelftestFailed = 6005,
}

/// <summary>失败分类。决定"重试、放弃、降级还是停机"的唯一依据。</summary>
public enum ErrorClass
{
    Transient,
    Permanent,
    Degraded,
    Fatal,
}

/// <summary>
/// 全仓唯一的失败分类器。各模块不许自己判断"什么算严重"。
/// </summary>
public static class Errors
{
    /// <summary>错误码文案。静态字典而非 .resx：AOT 下不做资源查找。</summary>
    private static readonly FrozenDictionary<ErrorCode, (string Zh, string En)> Texts =
        new Dictionary<ErrorCode, (string Zh, string En)>
        {
            [ErrorCode.Unknown] = ("未知错误", "Unknown error"),
            [ErrorCode.IoFailure] = ("磁盘读写失败", "I/O failure"),
            [ErrorCode.Cancelled] = ("操作已取消", "Cancelled"),
            [ErrorCode.UsnJournalDeleted] = ("USN 日志已删除，需要全量扫描", "USN journal deleted"),
            [ErrorCode.UsnOverflow] = ("USN 读取落后，正在追赶", "USN overflow"),
            [ErrorCode.FswOverflow] = ("目录监视溢出，需要刷新", "File watcher overflow"),
            [ErrorCode.PathTooLong] = ("路径过长", "Path too long"),
            [ErrorCode.InvalidFileName] = ("文件名不合法", "Invalid file name"),
            [ErrorCode.CloudPlaceholder] = ("云占位文件尚未下载", "Cloud placeholder"),
            [ErrorCode.SharingViolation] = ("文件正被其他程序占用", "File is in use"),
            [ErrorCode.AccessDenied] = ("拒绝访问", "Access denied"),
            [ErrorCode.DiskFull] = ("磁盘空间不足", "Disk full"),
            [ErrorCode.FileVanished] = ("文件已消失", "File vanished"),
            [ErrorCode.ChangedDuringRead] = ("读取期间文件被修改", "Changed during read"),
            [ErrorCode.IndexCorrupt] = ("索引损坏，需要重建", "Index corrupt"),
            [ErrorCode.SchemaTooNew] = ("索引版本高于程序", "Schema too new"),
            [ErrorCode.QuotaExceeded] = ("超出配额", "Quota exceeded"),
            [ErrorCode.FrameTooLarge] = ("帧超过大小上限", "Frame too large"),
            [ErrorCode.ProtocolMismatch] = ("协议版本不兼容", "Protocol mismatch"),
            [ErrorCode.BlockUnavailable] = ("数据块暂不可用", "Block unavailable"),
            [ErrorCode.HandshakeFailed] = ("握手失败", "Handshake failed"),
            [ErrorCode.CertRejected] = ("证书指纹不符", "Certificate rejected"),
            [ErrorCode.VersionRegression] = ("版本倒退", "Version regression"),
            [ErrorCode.IllegalTransition] = ("非法状态转移", "Illegal transition"),
            [ErrorCode.RetryExhausted] = ("重试次数用尽", "Retry exhausted"),
            [ErrorCode.FolderFaulted] = ("文件夹同步失败", "Folder faulted"),
            [ErrorCode.ConfigInvalid] = ("配置无效", "Invalid config"),
            [ErrorCode.PortInUse] = ("端口被占用", "Port in use"),
            [ErrorCode.IpcUnavailable] = ("无法连接同步服务", "IPC unavailable"),
            [ErrorCode.WebTokenInvalid] = ("Web 令牌无效", "Invalid web token"),
            [ErrorCode.SelftestFailed] = ("自检失败", "Selftest failed"),
        }.ToFrozenDictionary();

    /// <summary>
    /// 失败分类。未知码一律 Permanent：不重试比乱重试安全（保守原则）。
    /// </summary>
    public static ErrorClass Classify(ErrorCode code) => code switch
    {
        ErrorCode.Unknown
            or ErrorCode.FrameTooLarge
            or ErrorCode.IndexCorrupt
            or ErrorCode.SchemaTooNew
            or ErrorCode.VersionRegression
            or ErrorCode.IllegalTransition
            or ErrorCode.SelftestFailed => ErrorClass.Fatal,

        ErrorCode.IoFailure
            or ErrorCode.UsnJournalDeleted
            or ErrorCode.UsnOverflow
            or ErrorCode.FswOverflow
            or ErrorCode.SharingViolation
            or ErrorCode.FileVanished
            or ErrorCode.ChangedDuringRead
            or ErrorCode.BlockUnavailable
            or ErrorCode.HandshakeFailed
            or ErrorCode.IpcUnavailable => ErrorClass.Transient,

        ErrorCode.DiskFull
            or ErrorCode.QuotaExceeded
            or ErrorCode.FolderFaulted
            or ErrorCode.PortInUse => ErrorClass.Degraded,

        // Cancelled 不是失败；归 Permanent 表示"不要自动重试"。
        _ => ErrorClass.Permanent,
    };

    /// <summary>
    /// 只认进程级不可恢复异常。其余异常都应在捕获边界转换成 ErrorCode。
    /// </summary>
    public static bool IsFatal(this Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex is OutOfMemoryException or AccessViolationException or SEHException;
    }

    /// <summary>按语言取文案；未知 culture 回退中文，绝不抛异常。</summary>
    public static string Describe(ErrorCode code, string culture = "zh")
    {
        var useEnglish = culture.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        if (!Texts.TryGetValue(code, out var text))
        {
            return code.ToString();
        }

        return useEnglish ? text.En : text.Zh;
    }

    /// <summary>Win32 错误码 → 错误码。未映射的一律 IoFailure（可重试）。</summary>
    public static ErrorCode FromIo(int win32Error) => win32Error switch
    {
        0x20 or 0x21 => ErrorCode.SharingViolation, // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
        0x05 => ErrorCode.AccessDenied,
        0x27 or 0x70 => ErrorCode.DiskFull,          // ERROR_HANDLE_DISK_FULL / ERROR_DISK_FULL
        _ => ErrorCode.IoFailure,
    };
}

/// <summary>
/// 退避策略。纯函数 + 注入时钟：模拟器可以用假时钟复现任意等待序列。
/// </summary>
public static class RetryPolicy
{
    /// <summary>最大尝试次数；超过后不再重试。</summary>
    private const int MaxAttempt = 5;

    /// <summary>
    /// 第 <paramref name="attempt"/> 次（从 0 开始）失败后的等待时间：
    /// baseDelay × 2^n，叠 ±20% 抖动；n &gt; 5 返回无限等待（由调用方标记失败）。
    /// </summary>
    public static TimeSpan NextDelay(int attempt, TimeSpan baseDelay, TimeProvider clock)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(attempt);
        ArgumentNullException.ThrowIfNull(clock);
        if (baseDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(baseDelay), "基础退避必须为正");
        }

        if (attempt > MaxAttempt)
        {
            return Timeout.InfiniteTimeSpan;
        }

        var exponentialMs = baseDelay.TotalMilliseconds * Math.Pow(2, attempt);

        // 抖动只从注入时钟派生，不用 Random：同一时钟序列必然得到同一结果（T2-02）。
        var noise = (uint)((clock.GetUtcNow().UtcTicks + attempt * 2654435761L) & 0x7FFFFFFF);
        var factor = 0.8 + noise % 401 / 1000.0; // 0.800 ~ 1.200
        return TimeSpan.FromMilliseconds(exponentialMs * factor);
    }
}
