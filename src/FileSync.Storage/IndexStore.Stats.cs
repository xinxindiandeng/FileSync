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
    /// ENGNG-M07 的取数口。四次子查询在同一条语句里，保证四个数字来自**同一时刻**的快照，
    /// 不会出现"文件数已经涨了、字节数还没涨"的撕裂。
    /// </summary>
    public ValueTask<IndexStats> GetStatsAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM entry WHERE deleted = 0 AND type = 0),
              (SELECT COUNT(*) FROM entry WHERE deleted = 1),
              (SELECT COALESCE(SUM(size), 0) FROM entry WHERE deleted = 0 AND type = 0),
              (SELECT COALESCE(MAX(mtime_utc), 0) FROM entry WHERE deleted = 0)
            """;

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

    /// <summary>待办条数（Pending + Inflight）——"还差多少"的唯一来源。</summary>
    public ValueTask<int> CountPendingJournalAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM journal WHERE state IN (0, 1)";
        return ValueTask.FromResult(Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>未解决冲突数。</summary>
    public ValueTask<int> CountUnresolvedConflictsAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM conflict WHERE resolved = 0";
        return ValueTask.FromResult(Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
    }
}
