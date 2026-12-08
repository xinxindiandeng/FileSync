using FileSync.Core;
using FileSync.Storage;

namespace FileSync.Engine;

/// <summary>一条删除的执行结果。</summary>
public enum DeleteStatus
{
    /// <summary>已移入版本库并从磁盘删除。</summary>
    Deleted = 0,

    /// <summary>预演（<c>--dry-run</c>）：只报"本来会删"，磁盘没动。</summary>
    WouldDelete = 1,

    /// <summary>磁盘上本来就没有（幂等，不是失败）。</summary>
    Missing = 2,

    /// <summary>本轮不动：目录还有内容（删除意图挂起，等子树先删空）。</summary>
    Deferred = 3,

    /// <summary>失败：路径非法、被占用、无权限、备份失败。</summary>
    Failed = 4,
}

/// <summary>
/// 一条删除结果。<see cref="BackupPath"/> 非空表示"内容还在版本库里"——
/// 这是"删除可恢复"的唯一证据，也是对外报告"删了什么、能恢复到哪"的依据。
/// </summary>
public readonly record struct DeleteOutcome(
    string Path,
    DeleteStatus Status,
    string? BackupPath = null,
    string? Detail = null);

/// <summary>删除报告。<see cref="Items"/> 按输入顺序，便于把 CLI 输出与参数对照。</summary>
public sealed record DeleteReport(IReadOnlyList<DeleteOutcome> Items)
{
    public static DeleteReport Empty { get; } = new([]);

    public int Deleted => Count(DeleteStatus.Deleted);

    public int WouldDelete => Count(DeleteStatus.WouldDelete);

    public int Missing => Count(DeleteStatus.Missing);

    public int Deferred => Count(DeleteStatus.Deferred);

    public int Failed => Count(DeleteStatus.Failed);

    public int Count(DeleteStatus status)
    {
        var count = 0;
        foreach (var item in Items)
        {
            if (item.Status == status)
            {
                count++;
            }
        }

        return count;
    }

    public IReadOnlyList<DeleteOutcome> Failures
    {
        get
        {
            var list = new List<DeleteOutcome>();
            foreach (var item in Items)
            {
                if (item.Status == DeleteStatus.Failed)
                {
                    list.Add(item);
                }
            }

            return list;
        }
    }
}

/// <summary>删除执行参数。<see cref="Strategy"/> 关掉时"删除"变成不可恢复的动作，报告里会体现（无备份路径）。</summary>
public sealed record DeleteOptions(
    string Root,
    ulong DeviceShort = 0,
    VersionStrategy? Strategy = null,
    TimeProvider? Clock = null)
{
    public VersionStrategy EffectiveStrategy => Strategy ?? VersionStrategy.Staggered;
}

/// <summary>
/// ENGN-M04 的删除面：把"远端墓碑"变成"本地磁盘动作"。
///
/// 顺序**不可交换**（与写文件那条一样是实测出来的）：
/// <code>
/// 1. 路径归一与校验          ← 远端给的字符串一律不可信
/// 2. 判定是文件还是目录
/// 3. 文件：先 Versioner 快照 → 再 Delete   ← 反过来就先丢内容，"可恢复"无从谈起
/// 4. 目录：非空一律不动（Deferred）
/// </code>
///
/// **目录为什么不递归删**：目录墓碑只带目录自己的版本，子项的版本不在里面。
/// 递归删会把"对端误删父目录 + 本地在子目录里新加的文件"一起删掉 —— 那正是 §12.2 第 2 条
/// 要禁止的事（内容存在是事实，删除只是意图）。所以先挂起，等子项各自收到墓碑并删空后再删这一层。
/// </summary>
public sealed class DeleteExecutor(DeleteOptions options)
{
    private readonly DeleteOptions _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>
    /// 依次处理 <paramref name="relativePaths"/>。<paramref name="dryRun"/> 为 true 时不碰磁盘、
    /// 不建版本目录，只报 <see cref="DeleteStatus.WouldDelete"/>。
    /// </summary>
    public async ValueTask<DeleteReport> ExecuteAsync(
        string folderId,
        IReadOnlyList<string> relativePaths,
        bool dryRun,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ArgumentNullException.ThrowIfNull(relativePaths);

        if (relativePaths.Count == 0)
        {
            return DeleteReport.Empty;
        }

        var results = new List<DeleteOutcome>(relativePaths.Count);
        var versioner = new Versioner(_options.Root, _options.Clock);

        foreach (var path in relativePaths)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await DeleteOneAsync(versioner, folderId, path, dryRun, ct).ConfigureAwait(false));
        }

        return new DeleteReport(results);
    }

    private async ValueTask<DeleteOutcome> DeleteOneAsync(
        Versioner versioner,
        string folderId,
        string path,
        bool dryRun,
        CancellationToken ct)
    {
        Span<char> scratch = stackalloc char[PathGuard.MaxTotalChars];
        if (!PathGuard.TryNormalize(path, scratch, out var written) || written == 0)
        {
            return new DeleteOutcome(path, DeleteStatus.Failed, Detail: "路径非法");
        }

        var relative = scratch[..written].ToString();
        var full = PathGuard.Join(_options.Root, relative);

        // 字符串层挡不住"根内的 junction 指向根外"；删除不可逆，必须在动手前过句柄层。
        if (PathRealizer.HasReparsePointInChain(_options.Root, relative.AsSpan(), out var reparse))
        {
            return new DeleteOutcome(
                relative,
                DeleteStatus.Failed,
                Detail: $"路径含重解析点，拒绝删除：{PathGuard.SanitizeForLog(reparse)}");
        }

        if (Directory.Exists(full))
        {
            return DeleteDirectory(full, relative, dryRun);
        }

        if (!File.Exists(full))
        {
            return new DeleteOutcome(relative, DeleteStatus.Missing);
        }

        if (dryRun)
        {
            return new DeleteOutcome(relative, DeleteStatus.WouldDelete);
        }

        // 先备份、后删除。快照失败不是"继续删"的理由：那会把删除变成不可恢复。
        string? backup;
        try
        {
            backup = await versioner
                .SnapshotAsync(
                    new VersionRequest(folderId, relative, _options.DeviceShort, _options.EffectiveStrategy),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DeleteOutcome(relative, DeleteStatus.Failed, Detail: $"版本库备份失败：{ex.GetType().Name}");
        }

        if (backup is { Length: 0 })
        {
            // Versioner 用空串表示"给了坏路径"（bug 信号），不能用它继续删。
            return new DeleteOutcome(relative, DeleteStatus.Failed, Detail: "版本库拒绝了该路径");
        }

        try
        {
            File.Delete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DeleteOutcome(
                relative,
                DeleteStatus.Failed,
                backup,
                $"删除失败：{ex.GetType().Name}");
        }

        return new DeleteOutcome(relative, DeleteStatus.Deleted, backup);
    }

    private static DeleteOutcome DeleteDirectory(string full, string relative, bool dryRun)
    {
        bool empty;
        try
        {
            empty = !Directory.EnumerateFileSystemEntries(full).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DeleteOutcome(relative, DeleteStatus.Failed, Detail: $"读目录失败：{ex.GetType().Name}");
        }

        if (!empty)
        {
            return new DeleteOutcome(
                relative,
                DeleteStatus.Deferred,
                Detail: "目录非空：先等子项各自收到墓碑并删空");
        }

        if (dryRun)
        {
            return new DeleteOutcome(relative, DeleteStatus.WouldDelete);
        }

        try
        {
            Directory.Delete(full, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DeleteOutcome(relative, DeleteStatus.Failed, Detail: $"删目录失败：{ex.GetType().Name}");
        }

        // 空目录没有内容可备份：Deleted 但 BackupPath 为空是正确结果，不是遗漏。
        return new DeleteOutcome(relative, DeleteStatus.Deleted);
    }
}
