using FileSync.Core;

namespace FileSync.Storage;

/// <summary>失败发生在哪个阶段（写入 <c>file_failure.phase</c>，供 UI 区分"扫描时读不到"与"落盘时失败"）。</summary>
public enum FailurePhase
{
    Scan,
    Hash,
    Fetch,
    Commit,
    Rename,
}

/// <summary>
/// 异常文件的生命周期。<c>Quarantined</c> = 已隔离、禁推送；<c>Skipped</c> = 用户显式跳过；
/// <c>Resolved</c> = 已回归（由清扫逻辑删除）。
/// </summary>
public enum FailureState
{
    Pending,
    Quarantined,
    Skipped,
    Resolved,
}

/// <summary>
/// 一条文件级失败。upsert 键是 <c>(folder, relPath, code)</c>：同一文件反复失败只涨
/// <see cref="Attempts"/>，不追加行（§11.5：一次 10 分钟占用能产生 600 次失败）。
///
/// <see cref="FileId"/> 与 <see cref="Detail"/> 是可选诊断列 —— 文档的结构体只有前五项，
/// 但表里已有 <c>file_id</c>/<c>detail</c>，不给入口它们永远是 NULL。
/// </summary>
public readonly record struct FileFailure(
    string FolderId,
    string RelPath,
    ErrorCode Code,
    FailurePhase Phase,
    int Attempts,
    long? FileId = null,
    string? Detail = null)
{
    /// <summary>分类不出来的兜底值；<see cref="FileFailureClassifier.Classify"/> 以它为基底。</summary>
    public static FileFailure Unknown =>
        new(string.Empty, string.Empty, ErrorCode.Unknown, FailurePhase.Scan, 0);
}

/// <summary>
/// 异常 → 错误码。整仓唯一入口，避免各模块自己判断"0x20 算不算占用"。
/// 复用 <see cref="Errors.FromIo(int)"/>：Win32 码到错误码的映射只应存在一份。
/// </summary>
public static class FileFailureClassifier
{
    /// <summary>
    /// 未知异常 → <see cref="ErrorCode.Unknown"/>（调用方按 Quarantine 处理，不重试）。
    /// 不抛异常：分类器本身失败会把"记录失败"变成"再次失败"。
    /// </summary>
    public static FileFailure Classify(Exception ex, FailurePhase phase)
    {
        ArgumentNullException.ThrowIfNull(ex);

        var code = ex switch
        {
            UnauthorizedAccessException => ErrorCode.AccessDenied,
            FileNotFoundException or DirectoryNotFoundException => ErrorCode.FileVanished,
            PathTooLongException => ErrorCode.PathTooLong,
            IOException io => Errors.FromIo(io.HResult & 0xFFFF),
            _ => ErrorCode.Unknown,
        };

        return FileFailure.Unknown with { Code = code, Phase = phase };
    }
}

/// <summary>只读投影：<c>folders.failures</c> 与 <c>RepairPlanner</c> 都吃它，不直接暴露数据行。</summary>
public sealed record FailureView(
    long Id,
    string FolderId,
    string RelPath,
    long? FileId,
    ErrorCode Code,
    FailurePhase Phase,
    int Attempts,
    long FirstSeenUtc,
    long LastSeenUtc,
    long? NextRetryUtc,
    FailureState State,
    string? Detail);
