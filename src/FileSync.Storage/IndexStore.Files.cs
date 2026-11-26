namespace FileSync.Storage;

/// <summary>索引里的一个文件：相对路径由递归 CTE 在库内拼好，不在进程里建树。</summary>
public readonly record struct IndexedFile(string RelativePath, long Size, long MtimeUtc);

public sealed partial class IndexStore
{
    /// <summary>
    /// 列出文件夹下的全部文件（递归带目录）。路径在 SQL 里拼，避免"取回整棵树再在内存里还原路径"。
    /// 结果按相对路径排序，调用方不需要二次排序。
    /// ponytail: 上限由调用方给；十万级文件夹要翻页时改成 keyset（WHERE rel &gt; $last）。
    /// </summary>
    public async ValueTask<IReadOnlyList<IndexedFile>> ListFilesAsync(
        string folderId,
        int limit,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        var root = await GetRootEntryIdAsync(folderId, ct).ConfigureAwait(false);
        if (root <= 0)
        {
            return [];
        }

        using var command = _write.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE tree(id, rel, type, size, mtime_utc, deleted) AS (
                SELECT e.id, e.name, e.type, e.size, e.mtime_utc, e.deleted
                  FROM entry e
                 WHERE e.parent_id = $root AND e.deleted = 0
                UNION ALL
                SELECT e.id, tree.rel || '/' || e.name, e.type, e.size, e.mtime_utc, e.deleted
                  FROM entry e JOIN tree ON e.parent_id = tree.id
                 WHERE e.deleted = 0
            )
            SELECT rel, size, mtime_utc
              FROM tree
             WHERE type = 0 AND deleted = 0
             ORDER BY rel
             LIMIT $limit
            """;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$limit", limit);

        var files = new List<IndexedFile>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            files.Add(new IndexedFile(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        ct.ThrowIfCancellationRequested();
        return files;
    }
}
