using FileSync.Core;
using Microsoft.Data.Sqlite;

namespace FileSync.Storage;

/// <summary>
/// 一个同步文件夹的配置行。`RootEntryId` 指向该文件夹在 <c>entry</c> 里的根条目 ——
/// 目录树以它为锚，`(parent_id, name)` 的唯一性因此天然按文件夹隔离，不需要给 entry 加 folder_id。
/// </summary>
public sealed record FolderRow(
    string Id,
    string Label,
    string LocalPath,
    int Type,
    int BlockPolicy,
    byte[] IndexId,
    bool Paused,
    long RootEntryId);

/// <summary>
/// 文件夹配置（STOR-M09）。表在 V1 就建好了，这里补上访问层：读写、暂停、以及**根条目的创建**。
///
/// 根条目约定（`(parent_id = 0, name = folder.Id)`）是本设计里最不起眼却最关键的一条：
/// 没有它，两个文件夹里同名的 <c>a.txt</c> 会撞 <c>UNIQUE(parent_id, name)</c>；
/// 有了它，每棵树有自己的根 id，子树查询（递归 CTE）自然被隔开。
/// </summary>
public sealed class FolderStore
{
    /// <summary>根条目按"目录"记（见 <see cref="EntryType"/>）。</summary>
    public const int TypeDirectory = EntryType.Directory;

    private readonly IndexStore _store;

    public FolderStore(IndexStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>
    /// 新增或更新文件夹配置，并保证根条目存在。**整个动作一个事务**：
    /// "folder 行已提交、根条目没建"是个能被 UI 读到、又能让扫描器直接崩的中间态。
    /// </summary>
    public async ValueTask<FolderRow> UpsertAsync(
        string id,
        string label,
        string localPath,
        int type,
        int blockPolicy,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        ArgumentNullException.ThrowIfNull(label);

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _store.BeginImmediate();
            var connection = transaction.Connection!;

            var existing = ReadFolder(connection, transaction, id);
            var indexId = existing?.IndexId ?? Guid.NewGuid().ToByteArray();

            using (var upsert = connection.CreateCommand())
            {
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO folder(id, label, local_path, type, block_policy, index_id, paused, root_entry_id)
                    VALUES ($id, $label, $path, $type, $policy, $index, 0, 0)
                    ON CONFLICT(id) DO UPDATE SET
                      label = excluded.label,
                      local_path = excluded.local_path,
                      type = excluded.type,
                      block_policy = excluded.block_policy
                    """;
                upsert.Parameters.AddWithValue("$id", id);
                upsert.Parameters.AddWithValue("$label", label);
                upsert.Parameters.AddWithValue("$path", localPath);
                upsert.Parameters.AddWithValue("$type", type);
                upsert.Parameters.AddWithValue("$policy", blockPolicy);
                upsert.Parameters.AddWithValue("$index", indexId);
                upsert.ExecuteNonQuery();
            }

            var rootId = EnsureRoot(connection, transaction, id);

            using (var link = connection.CreateCommand())
            {
                link.Transaction = transaction;
                // 第二句是自愈：V5 之前建的库、或指针被手工改过的库，根条目的 folder_id 可能是空。
                // 根条目的作用域按定义就是它所属的文件夹，不需要问任何人。
                link.CommandText = """
                    UPDATE folder SET root_entry_id = $root WHERE id = $id;
                    UPDATE entry SET folder_id = $id WHERE id = $root AND folder_id <> $id;
                    """;
                link.Parameters.AddWithValue("$root", rootId);
                link.Parameters.AddWithValue("$id", id);
                link.ExecuteNonQuery();
            }

            transaction.Commit();

            return new FolderRow(
                id,
                label,
                localPath,
                type,
                blockPolicy,
                indexId,
                existing?.Paused ?? false,
                rootId);
        }
        catch (SqliteException ex)
        {
            throw new StorageException($"写入文件夹配置失败：{PathGuard.SanitizeForLog(id)}", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    public async ValueTask<FolderRow?> GetAsync(string id, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var command = _store.Connection.CreateCommand();
            command.CommandText = SelectFolder + " WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);

            using var reader = command.ExecuteReader();
            return reader.Read() ? ToFolder(reader) : null;
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>全部文件夹，按 label 排序 —— UI 与 CLI 都直接按这个顺序展示。</summary>
    public async ValueTask<IReadOnlyList<FolderRow>> ListAsync(CancellationToken ct)
    {
        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var command = _store.Connection.CreateCommand();
            command.CommandText = SelectFolder + " ORDER BY label, id";

            var rows = new List<FolderRow>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(ToFolder(reader));
            }

            return rows;
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>暂停/恢复。**不改根条目**：暂停只影响调度，不应让索引看起来"没了"。</summary>
    public async ValueTask<bool> SetPausedAsync(string id, bool paused, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var command = _store.Connection.CreateCommand();
            command.CommandText = "UPDATE folder SET paused = $paused WHERE id = $id";
            command.Parameters.AddWithValue("$paused", paused ? 1 : 0);
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteNonQuery() > 0;
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>
    /// 删除一个文件夹及其全部索引数据（目录树、块、journal、冲突、失败项、对端进度）。
    /// 只清索引，**不碰磁盘文件**——"移除同步"不该被解释成"删数据"。
    /// 孤儿块/路径缓存按"不在 entry 里"全局清，一次顺手带走历史遗留。
    /// </summary>
    public async ValueTask<bool> DeleteAsync(string id, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _store.BeginImmediate();
            var connection = transaction.Connection!;

            using var entries = connection.CreateCommand();
            entries.Transaction = transaction;
            entries.CommandText = "DELETE FROM entry WHERE folder_id = $id";
            entries.Parameters.AddWithValue("$id", id);
            entries.ExecuteNonQuery();

            // ponytail: 每条 DELETE 单独发命令——多语句批里参数绑定不可靠，不值得赌。
            // path_cache 在 V7 已删除（见 IndexStore.V7Schema），不在清理清单里。
            string[] cleanupStatements =
            [
                "DELETE FROM block WHERE entry_id NOT IN (SELECT id FROM entry)",
                "DELETE FROM journal WHERE folder_id = $id",
                "DELETE FROM conflict WHERE folder_id = $id",
                "DELETE FROM file_failure WHERE folder_id = $id",
                "DELETE FROM peer_folder_state WHERE folder_id = $id",
                "DELETE FROM folder WHERE id = $id",
            ];
            foreach (var statement in cleanupStatements)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = statement;
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }

            transaction.Commit();
            return true;
        }
        catch (SqliteException ex)
        {
            throw new StorageException($"删除文件夹索引失败：{PathGuard.SanitizeForLog(id)}", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    private const string SelectFolder =
        "SELECT id, label, local_path, type, block_policy, index_id, paused, root_entry_id FROM folder";

    /// <summary>
    /// 根条目：先看 folder 上的指针，再按约定名兜底（旧库、或指针被写坏）。
    /// 都没有才分配新 id 并插入 —— 发号用调用方的事务，保证与 folder 行同生共死。
    /// </summary>
    private static long EnsureRoot(SqliteConnection connection, SqliteTransaction transaction, string folderId)
    {
        using (var byPointer = connection.CreateCommand())
        {
            byPointer.Transaction = transaction;
            byPointer.CommandText = "SELECT root_entry_id FROM folder WHERE id = $id";
            byPointer.Parameters.AddWithValue("$id", folderId);
            if (byPointer.ExecuteScalar() is { } value)
            {
                var pointed = Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
                if (pointed != 0)
                {
                    return pointed;
                }
            }
        }

        using (var byName = connection.CreateCommand())
        {
            byName.Transaction = transaction;
            byName.CommandText = "SELECT id FROM entry WHERE parent_id = 0 AND name = $name LIMIT 1";
            byName.Parameters.AddWithValue("$name", folderId);
            if (byName.ExecuteScalar() is { } found)
            {
                return Convert.ToInt64(found, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        var id = IndexStore.AllocateId(connection, transaction);

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO entry(id, parent_id, name, type, size, mtime_utc, fs_file_id, version, deleted, seq, block_size, folder_id)
            VALUES ($id, 0, $name, $type, 0, 0, NULL, $ver, 0, 0, 0, $folder)
            """;
        insert.Parameters.AddWithValue("$id", id);
        insert.Parameters.AddWithValue("$name", folderId);
        insert.Parameters.AddWithValue("$type", TypeDirectory);
        insert.Parameters.AddWithValue("$ver", FileVersion.Encode(new FileVersion(VersionVector.Empty, 0)));
        insert.Parameters.AddWithValue("$folder", folderId);
        insert.ExecuteNonQuery();

        return id;
    }

    private static FolderRow? ReadFolder(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SelectFolder + " WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ToFolder(reader) : null;
    }

    private static FolderRow ToFolder(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetInt32(3),
        reader.GetInt32(4),
        (byte[])reader.GetValue(5),
        reader.GetInt64(6) != 0,
        reader.GetInt64(7));
}
