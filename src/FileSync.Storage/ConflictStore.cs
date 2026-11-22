using FileSync.Core;
using Microsoft.Data.Sqlite;

namespace FileSync.Storage;

/// <summary>冲突裁决的三个选项（与 UI 的三个按钮一一对应）。</summary>
public enum ConflictChoice
{
    KeepLocal = 0,
    KeepRemote = 1,
    KeepBoth = 2,
}

/// <summary><c>conflict</c> 表的一行。</summary>
public sealed record ConflictRow(
    long Id,
    string FolderId,
    string Path,
    string LoserPath,
    long DetectedUtc,
    bool Resolved);

/// <summary>
/// 冲突持久化（STOR-M06 的落点、ENGN-M05/M07 的取数口）。
///
/// **只记录事实，不动文件**：真正把败方改名/保留副本是 Engine 的职责（它才持有路径与权限判断）。
/// 这个边界如果破了，Storage 就会开始依赖 PathGuard 与目录语义，回不到"只存索引"。
/// </summary>
public sealed class ConflictStore(IndexStore store)
{
    private readonly IndexStore _store = store ?? throw new ArgumentNullException(nameof(store));

    private const string Columns =
        "SELECT id, folder_id, path, loser_path, detected_utc, resolved FROM conflict";

    /// <summary>记录一次冲突，返回自增 id。同一 (folder, path) 重复记录不去重：每次并发都是独立事件。</summary>
    public async ValueTask<long> RecordAsync(
        string folderId,
        string path,
        string loserPath,
        long detectedUtc,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(loserPath);

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _store.BeginImmediate();
            using var command = _store.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO conflict(folder_id, path, loser_path, detected_utc, resolved)
                VALUES($folder, $path, $loser, $detected, 0);
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$folder", folderId);
            command.Parameters.AddWithValue("$path", path);
            command.Parameters.AddWithValue("$loser", loserPath);
            command.Parameters.AddWithValue("$detected", detectedUtc);

            var id = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            transaction.Commit();
            return id;
        }
        catch (SqliteException ex)
        {
            throw new StorageException("冲突记录失败", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>列出冲突。<paramref name="folderId"/> 为 null 表示全部文件夹。</summary>
    public ValueTask<IReadOnlyList<ConflictRow>> ListAsync(string? folderId, bool includeResolved, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var command = _store.Connection.CreateCommand();
        var conditions = new List<string>();
        if (!string.IsNullOrWhiteSpace(folderId))
        {
            conditions.Add("folder_id = $folder");
            command.Parameters.AddWithValue("$folder", folderId);
        }

        if (!includeResolved)
        {
            conditions.Add("resolved = 0");
        }

        command.CommandText = Columns
            + (conditions.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", conditions))
            + " ORDER BY detected_utc DESC, id DESC";

        var rows = new List<ConflictRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new ConflictRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetInt64(5) != 0));
        }

        return ValueTask.FromResult<IReadOnlyList<ConflictRow>>(rows);
    }

    /// <summary>
    /// 标记为已解决。冲突不存在或已解决返回 false —— 调用方据此告诉用户"状态已变，请刷新"，
    /// 而不是假装成功（P3：每个动作都要有确定回答）。
    /// </summary>
    public async ValueTask<bool> ResolveAsync(long conflictId, ConflictChoice choice, CancellationToken ct)
    {
        _ = choice; // 选择本身由 Engine 执行（保留哪个文件）；存储只记"已裁决"。

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _store.BeginImmediate();
            using var command = _store.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE conflict SET resolved = 1 WHERE id = $id AND resolved = 0";
            command.Parameters.AddWithValue("$id", conflictId);

            var affected = command.ExecuteNonQuery();
            transaction.Commit();
            return affected > 0;
        }
        catch (SqliteException ex)
        {
            throw new StorageException("冲突裁决落库失败", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }
}
