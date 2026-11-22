using System.Globalization;
using FileSync.Core;
using Microsoft.Data.Sqlite;

namespace FileSync.Storage;

/// <summary>
/// 墓碑写入（STOR-M02 的删除面）。**墓碑是索引事实，不是磁盘动作** ——
/// 谁负责把本地文件删掉、谁负责先把内容放进版本库，都是引擎的事（<c>ENGN-M04/M05</c>）。
///
/// 三条必须一起成立的规则：
/// <list type="number">
/// <item><b>版本必须前进</b>。墓碑版本若不比被它覆盖的版本新，对端算出来的关系是
/// <c>Equal</c>，删除就永远传不出去；反过来也不能乱抬（把对端的并发修改判成"旧"）。</item>
/// <item><b>块表必须清空</b>。留着块的墓碑会让 <c>NeedCalculator</c> 抛
/// "已删除但仍带块"（它把这种行当作索引自相矛盾），而且块哈希会污染本地复用。</item>
/// <item><b>幂等</b>。同一行重复标记返回 <c>false</c> 且不推进 <c>seq</c>：
/// 重复标记推进 seq 会让对端每轮都以为有新变化。</item>
/// </list>
/// </summary>
public sealed partial class IndexStore
{
    /// <summary>
    /// 把一条活条目改成墓碑。返回 <c>false</c> 表示"本来就已经是墓碑或行不存在"（幂等，不是错误）。
    /// </summary>
    /// <param name="entryId">条目 id（由 <c>IndexSnapshot</c> 或扫描侧解析出来）。</param>
    /// <param name="version">墓碑版本，已编码字节；调用方负责 <c>Increment(device)</c>。</param>
    public async ValueTask<bool> MarkDeletedAsync(
        long entryId,
        byte[] version,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(entryId);
        ArgumentNullException.ThrowIfNull(version);
        if (version.Length == 0)
        {
            throw new ArgumentException("墓碑版本不能为空：空版本解不出来，对端只会当成损坏条目", nameof(version));
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = BeginImmediate();
            var changed = MarkOne(transaction, entryId, version);
            if (changed == 0)
            {
                // 没有行可改：要么已经是墓碑，要么 id 不存在。两种情况都不该推进 seq。
                transaction.Rollback();
                return false;
            }

            transaction.Commit();
            return true;
        }
        catch (SqliteException ex)
        {
            throw new StorageException($"写墓碑失败（entry {entryId}）", ex);
        }
        finally
        {
            WriteGate.Release();
        }
    }

    /// <summary>
    /// 把一个条目连同整棵子树写成墓碑（目录被删时必须用这个）。
    ///
    /// 为什么必须递归：只有目录行变墓碑时，子行的 <c>deleted</c> 仍是 0。对方按子树删掉了磁盘上的
    /// 内容，但它的索引里那些子行还"活着"，下一轮推送时会把它们当成"新增"发回来 ——
    /// 用户看到的是"删了一个目录，里面的文件一个个自己长回来"。
    ///
    /// 一个事务内完成：中途失败就整棵子树保持原样，不会出现"父目录是墓碑、子文件还活着"的中间态。
    /// 返回写入的墓碑数（含根）。
    /// </summary>
    public async ValueTask<int> MarkDeletedSubtreeAsync(long rootEntryId, ulong device, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rootEntryId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = BeginImmediate();

            var pending = new Queue<long>();
            pending.Enqueue(rootEntryId);
            var written = 0;

            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var id = pending.Dequeue();

                var row = ReadRow(transaction, id);
                if (row is not { } current)
                {
                    continue;
                }

                if (!current.Deleted && MarkOne(transaction, id, Bumped(current.Version, device)) > 0)
                {
                    written++;
                }

                // 子项一律入队：不管父行这次有没有改（可能已经是墓碑），子行都可能是活的。
                foreach (var child in ReadChildren(transaction, id))
                {
                    if (child.Deleted)
                    {
                        continue;
                    }

                    pending.Enqueue(child.Id);
                }
            }

            transaction.Commit();
            return written;
        }
        catch (SqliteException ex)
        {
            throw new StorageException($"写子树墓碑失败（root {rootEntryId}）", ex);
        }
        finally
        {
            WriteGate.Release();
        }
    }

    /// <summary>
    /// 一个文件夹里的墓碑数。用于状态查询与"墓碑是否需要 GC"（ADR-010 的落点），
    /// 也用于门禁断言"删完之后索引里确实留下了墓碑，而不是把行抹掉"。
    /// </summary>
    public ValueTask<long> CountTombstonesAsync(string folderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM entry WHERE folder_id = $folder AND deleted = 1";
        command.Parameters.AddWithValue("$folder", folderId);

        var count = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        return ValueTask.FromResult(count);
    }

    /// <summary>单行改墓碑 + 清块表。返回受影响行数（0 = 已经是墓碑或不存在）。</summary>
    private int MarkOne(SqliteTransaction transaction, long entryId, byte[] version)
    {
        var seq = NextSeq(transaction);

        int changed;
        using (var update = _write.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE entry
                   SET deleted = 1, version = $ver, seq = $seq, block_size = 0, stale = 0, blocked = 0
                 WHERE id = $id AND deleted = 0
                """;
            update.Parameters.Add("$ver", SqliteType.Blob).Value = version;
            update.Parameters.Add("$seq", SqliteType.Integer).Value = seq;
            update.Parameters.Add("$id", SqliteType.Integer).Value = entryId;
            changed = update.ExecuteNonQuery();
        }

        if (changed == 0)
        {
            return 0;
        }

        using (var clear = _write.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM block WHERE entry_id = $id";
            clear.Parameters.Add("$id", SqliteType.Integer).Value = entryId;
            clear.ExecuteNonQuery();
        }

        return changed;
    }

    /// <summary>把一行的版本抬一格，mtime 原样保留（墓碑不关心时间，但也不该把它清零）。</summary>
    private static byte[] Bumped(byte[] rawVersion, ulong device)
    {
        if (FileVersion.TryDecode(rawVersion, out var version))
        {
            return FileVersion.Encode(new FileVersion(version.Vector.Increment(device), version.MtimeUtcTicks));
        }

        // 版本字节解不出来（历史脏数据）：仍然写墓碑，但版本从空向量起步。
        // 宁可让对端把这条当"新删除"，也不要因为解不开就放弃删除 —— 那会留下永远复活的行。
        return FileVersion.Encode(new FileVersion(VersionVector.Empty.Increment(device), 0));
    }

    private (long Id, bool Deleted, byte[] Version)? ReadRow(SqliteTransaction transaction, long id)
    {
        using var command = _write.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id, deleted, version FROM entry WHERE id = $id LIMIT 1";
        command.Parameters.Add("$id", SqliteType.Integer).Value = id;

        using var reader = command.ExecuteReader();
        return reader.Read()
            ? (reader.GetInt64(0), reader.GetInt64(1) != 0, (byte[])reader.GetValue(2))
            : null;
    }

    private List<(long Id, bool Deleted)> ReadChildren(SqliteTransaction transaction, long parentId)
    {
        using var command = _write.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id, deleted FROM entry WHERE parent_id = $parent";
        command.Parameters.Add("$parent", SqliteType.Integer).Value = parentId;

        var rows = new List<(long Id, bool Deleted)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add((reader.GetInt64(0), reader.GetInt64(1) != 0));
        }

        return rows;
    }

    /// <summary>全库下一个 seq。与 <c>RemoteCommands</c> 的口径一致（<c>MAX+1</c>，全库单调）。</summary>
    private long NextSeq(SqliteTransaction transaction)
    {
        using var command = _write.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(seq), 0) + 1 FROM entry";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
