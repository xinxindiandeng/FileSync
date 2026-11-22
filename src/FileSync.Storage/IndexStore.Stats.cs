namespace FileSync.Storage;

/// <summary>
/// 索引的聚合视图。全部由 SQL 一次算出，**不在内存里遍历** ——
/// 100 万条目时前者是毫秒级，后者会把 UI 首屏拖到秒级（P2：一个数字只有一个来源）。
/// </summary>
/// <param name="Files">未删除的文件数（<c>type = 0</c>）。</param>
/// <param name="DeletedFiles">墓碑数。</param>
/// <param name="TotalBytes">未删除文件的总字节。</param>
/// <param name="NewestMtimeUtc">最近一次内容变更的 mtime（UTC ticks，0 表示空库）。</param>
public readonly record struct IndexStats(int Files, int DeletedFiles, long TotalBytes, long NewestMtimeUtc);

public sealed partial class IndexStore
{
    /// <summary>
    /// 全库聚合。**只有一个文件夹时才等价于"这个文件夹的状态"** ——
    /// 多文件夹场景必须用带 <paramref name="folderId"/> 的重载，否则 N 个文件夹会显示同一个全库数字
    /// （这是 §10.4 记录的真缺陷，不是精度问题）。
    /// </summary>
    public ValueTask<IndexStats> GetStatsAsync(CancellationToken ct) => GetStatsAsync(null, ct);

    /// <summary>
    /// ENGNG-M07 的取数口。<paramref name="folderId"/> 为 null = 全库，否则只数该文件夹的子树。
    /// 四个子查询在同一条语句里，保证四个数字来自**同一时刻**的快照，
    /// 不会出现"文件数已经涨了、字节数还没涨"的撕裂。
    ///
    /// 子树过滤依赖 <c>entry.folder_id</c>（V5/ADR-016）：作用域在建行时写入，因此这里是
    /// 一次索引查找，而不是每次查询都递归展开整棵树。
    /// </summary>
    public ValueTask<IndexStats> GetStatsAsync(string? folderId, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        var filter = string.IsNullOrEmpty(folderId) ? string.Empty : " AND folder_id = $f";
        using var command = _write.CreateCommand();
        command.CommandText = $"""
            SELECT
              (SELECT COUNT(*) FROM entry WHERE deleted = 0 AND type = 0{filter}),
              (SELECT COUNT(*) FROM entry WHERE deleted = 1{filter}),
              (SELECT COALESCE(SUM(size), 0) FROM entry WHERE deleted = 0 AND type = 0{filter}),
              (SELECT COALESCE(MAX(mtime_utc), 0) FROM entry WHERE deleted = 0{filter})
            """;
        if (filter.Length > 0)
        {
            command.Parameters.AddWithValue("$f", folderId);
        }

        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return ValueTask.FromResult(default(IndexStats));
        }

        return ValueTask.FromResult(new IndexStats(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt64(2),
            reader.GetInt64(3)));
    }

    /// <summary>待办条数（Pending + Inflight）——"还差多少"的唯一来源。<paramref name="folderId"/> 为 null = 全部。</summary>
    public ValueTask<int> CountPendingJournalAsync(CancellationToken ct) => CountPendingJournalAsync(null, ct);

    /// <inheritdoc cref="CountPendingJournalAsync(CancellationToken)"/>
    public ValueTask<int> CountPendingJournalAsync(string? folderId, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        var scoped = !string.IsNullOrEmpty(folderId);
        using var command = _write.CreateCommand();
        command.CommandText = scoped
            ? "SELECT COUNT(*) FROM journal WHERE state IN (0, 1) AND folder_id = $f"
            : "SELECT COUNT(*) FROM journal WHERE state IN (0, 1)";
        if (scoped)
        {
            command.Parameters.AddWithValue("$f", folderId);
        }

        return ValueTask.FromResult(Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>未解决冲突数。<paramref name="folderId"/> 为 null = 全部。</summary>
    public ValueTask<int> CountUnresolvedConflictsAsync(CancellationToken ct) => CountUnresolvedConflictsAsync(null, ct);

    /// <inheritdoc cref="CountUnresolvedConflictsAsync(CancellationToken)"/>
    public ValueTask<int> CountUnresolvedConflictsAsync(string? folderId, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        var scoped = !string.IsNullOrEmpty(folderId);
        using var command = _write.CreateCommand();
        command.CommandText = scoped
            ? "SELECT COUNT(*) FROM conflict WHERE resolved = 0 AND folder_id = $f"
            : "SELECT COUNT(*) FROM conflict WHERE resolved = 0";
        if (scoped)
        {
            command.Parameters.AddWithValue("$f", folderId);
        }

        return ValueTask.FromResult(Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
    }
}
