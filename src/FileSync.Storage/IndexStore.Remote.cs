using System.Globalization;
using FileSync.Core;
using Microsoft.Data.Sqlite;

namespace FileSync.Storage;

/// <summary>
/// 一条"从对端收下来的条目"。<paramref name="Version"/> 是**远端版本原样**，不要在这里递增：
/// 递增会让下一次比较从 Equal 变成 Greater，于是同一份内容被无限往返回传。
/// </summary>
public readonly record struct RemoteEntryWrite(
    string Path,
    int Type,
    long Size,
    long MtimeUtcTicks,
    byte[] Version,
    bool Deleted,
    IReadOnlyList<BlockRef> Blocks);

/// <summary>落库分项。<c>Unchanged</c> 是"第二次拉取 0 传输"的证词：版本相同就没动任何一行。</summary>
public readonly record struct RemoteApplyResult(int Added, int Updated, int Unchanged);

/// <summary>
/// 接收侧落库（STOR-M12 的另一半）：把拉下来的条目写进本地索引。
///
/// 三个必须一起提交的东西：**条目行、块表、父目录链**。分开提交的后果是
/// "文件行已存在但块表为空" —— 那在下次同步里看起来像"本地有这个文件，只是没块"，
/// 于是对端要重传整份，而用户什么都没改。
///
/// 目录链**自动补齐**：远端索引里有 <c>a/b/c.txt</c> 就必然有 <c>a</c>、<c>a/b</c> 两条目录条目，
/// 但如果扫描没跑到（或对端漏发），这里补建比失败更好 —— 少一条目录行不会伤害数据，
/// 缺一条父链却会让文件变成孤儿。
/// </summary>
public sealed partial class IndexStore
{
    private const int TypeDirectory = 1;

    public async ValueTask<RemoteApplyResult> ApplyRemoteAsync(
        string folderId,
        long rootEntryId,
        IReadOnlyList<RemoteEntryWrite> entries,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rootEntryId);
        ArgumentNullException.ThrowIfNull(entries);
        ct.ThrowIfCancellationRequested();

        if (entries.Count == 0)
        {
            return new RemoteApplyResult(0, 0, 0);
        }

        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = BeginImmediate();
            using var commands = new RemoteCommands(transaction, folderId, rootEntryId);

            var counts = new int[3];
            var passes = new[] { TypeDirectory, 0 };

            // 两趟：先目录再文件。目录必须先落地，否则文件的 parent 只能靠猜。
            foreach (var pass in passes)
            {
                for (var i = 0; i < entries.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();

                    var entry = entries[i];
                    var isDir = entry.Type == TypeDirectory;
                    if ((pass == TypeDirectory) != isDir)
                    {
                        continue;
                    }

                    var kind = commands.Apply(entry);
                    counts[(int)kind]++;
                }
            }

            transaction.Commit();
            return new RemoteApplyResult(counts[0], counts[1], counts[2]);
        }
        catch (SqliteException ex)
        {
            throw new StorageException($"写入远端条目失败（{entries.Count} 条未提交）", ex);
        }
        finally
        {
            WriteGate.Release();
        }
    }

    /// <summary>落库结果的分类，下标与 <see cref="RemoteApplyResult"/> 的参数顺序一致。</summary>
    private enum ApplyKind
    {
        Added = 0,
        Updated = 1,
        Unchanged = 2,
    }

    /// <summary>
    /// 一次事务内的全部命令与缓存。做成对象是为了让 <see cref="Apply"/> 不必带十几个参数 ——
    /// 参数一多，调用点就没人能看出哪个是 parent、哪个是 id。
    /// </summary>
    private sealed class RemoteCommands : IDisposable
    {
        private readonly SqliteTransaction _transaction;
        private readonly string _folderId;
        private readonly Dictionary<string, long> _dirs = new(StringComparer.OrdinalIgnoreCase);
        private readonly SqliteCommand _find;
        private readonly SqliteCommand _insert;
        private readonly SqliteCommand _update;
        private readonly SqliteCommand _clearBlocks;
        private readonly SqliteCommand _addBlock;
        private readonly long _rootEntryId;
        private long _nextSeq;

        public RemoteCommands(SqliteTransaction transaction, string folderId, long rootEntryId)
        {
            _transaction = transaction;
            _folderId = folderId;
            _rootEntryId = rootEntryId;

            var connection = transaction.Connection!;
            _dirs[string.Empty] = _rootEntryId;
            _nextSeq = ReadMaxSeq(connection, transaction) + 1;

            _find = Create(connection, "SELECT id, size, version, deleted, type FROM entry WHERE parent_id = $p AND name = $n");
            _find.Parameters.Add("$p", SqliteType.Integer);
            _find.Parameters.Add("$n", SqliteType.Text);

            _insert = Create(connection, """
                INSERT INTO entry(id, parent_id, name, type, size, mtime_utc, fs_file_id, version, deleted, seq, block_size, folder_id)
                VALUES($id, $parent, $name, $type, $size, $mtime, NULL, $ver, $deleted, $seq, 0, $folder)
                """);
            _insert.Parameters.Add("$id", SqliteType.Integer);
            _insert.Parameters.Add("$parent", SqliteType.Integer);
            _insert.Parameters.Add("$name", SqliteType.Text);
            _insert.Parameters.Add("$type", SqliteType.Integer);
            _insert.Parameters.Add("$size", SqliteType.Integer);
            _insert.Parameters.Add("$mtime", SqliteType.Integer);
            _insert.Parameters.Add("$ver", SqliteType.Blob);
            _insert.Parameters.Add("$deleted", SqliteType.Integer);
            _insert.Parameters.Add("$seq", SqliteType.Integer);
            _insert.Parameters.Add("$folder", SqliteType.Text).Value = folderId;

            _update = Create(connection, """
                UPDATE entry
                   SET type = $type, size = $size, mtime_utc = $mtime, version = $ver,
                       deleted = $deleted, seq = $seq, block_size = 0, stale = 0, folder_id = $folder
                 WHERE id = $id
                """);
            _update.Parameters.Add("$id", SqliteType.Integer);
            _update.Parameters.Add("$type", SqliteType.Integer);
            _update.Parameters.Add("$size", SqliteType.Integer);
            _update.Parameters.Add("$mtime", SqliteType.Integer);
            _update.Parameters.Add("$ver", SqliteType.Blob);
            _update.Parameters.Add("$deleted", SqliteType.Integer);
            _update.Parameters.Add("$seq", SqliteType.Integer);
            _update.Parameters.Add("$folder", SqliteType.Text).Value = folderId;

            _clearBlocks = Create(connection, "DELETE FROM block WHERE entry_id = $id");
            _clearBlocks.Parameters.Add("$id", SqliteType.Integer);

            _addBlock = Create(connection, "INSERT INTO block(entry_id, idx, off, len, hash) VALUES($id, $idx, $off, $len, $hash)");
            _addBlock.Parameters.Add("$id", SqliteType.Integer);
            _addBlock.Parameters.Add("$idx", SqliteType.Integer);
            _addBlock.Parameters.Add("$off", SqliteType.Integer);
            _addBlock.Parameters.Add("$len", SqliteType.Integer);
            _addBlock.Parameters.Add("$hash", SqliteType.Blob);
        }

        /// <summary>应用一条远端条目。路径非法返回 <see cref="ApplyKind.Unchanged"/> 且不写任何行。</summary>
        public ApplyKind Apply(in RemoteEntryWrite entry)
        {
            if (!TrySplit(entry.Path, out var parentPath, out var name))
            {
                return ApplyKind.Unchanged;
            }

            var parentId = parentPath.Length == 0 ? _rootEntryId : ResolveParent(parentPath);

            if (parentId <= 0)
            {
                return ApplyKind.Unchanged;
            }

            var existing = Find(parentId, name);
            if (existing is { } row)
            {
                if (row.Type == entry.Type
                    && row.Size == entry.Size
                    && row.Deleted == entry.Deleted
                    && row.Version.AsSpan().SequenceEqual(entry.Version))
                {
                    if (entry.Type == TypeDirectory)
                    {
                        _dirs[Normalize(entry.Path)] = row.Id;
                    }

                    return ApplyKind.Unchanged;
                }

                Update(row.Id, entry);
                ReplaceBlocks(row.Id, entry.Blocks);
                if (entry.Type == TypeDirectory)
                {
                    _dirs[Normalize(entry.Path)] = row.Id;
                }

                return ApplyKind.Updated;
            }

            var id = AllocateId(_transaction.Connection!, _transaction, 1);
            Insert(id, parentId, name, entry);
            ReplaceBlocks(id, entry.Blocks);
            if (entry.Type == TypeDirectory)
            {
                _dirs[Normalize(entry.Path)] = id;
            }

            return ApplyKind.Added;
        }

        public void Dispose()
        {
            _find.Dispose();
            _insert.Dispose();
            _update.Dispose();
            _clearBlocks.Dispose();
            _addBlock.Dispose();
        }

        /// <summary>逐段向下补目录，返回最末一级父目录的 id。缺谁建谁。</summary>
        private long ResolveParent(string parentPath)
        {
            if (_dirs.TryGetValue(parentPath, out var cached))
            {
                return cached;
            }

            var current = _rootEntryId;
            var start = 0;
            while (start < parentPath.Length)
            {
                var end = parentPath.IndexOf('/', start);
                if (end < 0)
                {
                    end = parentPath.Length;
                }

                var segment = parentPath[start..end];
                var key = start == 0 ? segment : parentPath[..end];

                if (!_dirs.TryGetValue(key, out var id))
                {
                    var found = Find(current, segment);
                    if (found is { } row)
                    {
                        id = row.Id;
                    }
                    else
                    {
                        id = AllocateId(_transaction.Connection!, _transaction, 1);
                        Insert(id, current, segment, new RemoteEntryWrite(
                            key, TypeDirectory, 0, 0, FileVersion.Encode(new FileVersion(VersionVector.Empty, 0)), false, []));
                    }

                    _dirs[key] = id;
                }

                current = id;
                start = end + 1;
            }

            return current;
        }

        private (long Id, int Type, long Size, byte[] Version, bool Deleted)? Find(long parentId, string name)
        {
            _find.Parameters[0].Value = parentId;
            _find.Parameters[1].Value = name;

            using var reader = _find.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            return (reader.GetInt64(0), reader.GetInt32(4), reader.GetInt64(1), (byte[])reader.GetValue(2), reader.GetInt64(3) != 0);
        }

        private void Insert(long id, long parentId, string name, in RemoteEntryWrite entry)
        {
            var p = _insert.Parameters;
            p[0].Value = id;
            p[1].Value = parentId;
            p[2].Value = name;
            p[3].Value = entry.Type;
            p[4].Value = entry.Size;
            p[5].Value = entry.MtimeUtcTicks;
            p[6].Value = entry.Version;
            p[7].Value = entry.Deleted ? 1 : 0;
            p[8].Value = _nextSeq++;
            _insert.ExecuteNonQuery();
        }

        private void Update(long id, in RemoteEntryWrite entry)
        {
            var p = _update.Parameters;
            p[0].Value = id;
            p[1].Value = entry.Type;
            p[2].Value = entry.Size;
            p[3].Value = entry.MtimeUtcTicks;
            p[4].Value = entry.Version;
            p[5].Value = entry.Deleted ? 1 : 0;
            p[6].Value = _nextSeq++;
            _update.ExecuteNonQuery();
        }

        private void ReplaceBlocks(long entryId, IReadOnlyList<BlockRef> blocks)
        {
            _clearBlocks.Parameters[0].Value = entryId;
            _clearBlocks.ExecuteNonQuery();

            if (blocks.Count == 0)
            {
                return;
            }

            var p = _addBlock.Parameters;
            p[0].Value = entryId;
            Span<byte> digest = stackalloc byte[BlockHash.SizeBytes];

            for (var i = 0; i < blocks.Count; i++)
            {
                p[1].Value = i;
                p[2].Value = blocks[i].Offset;
                p[3].Value = blocks[i].Size;
                blocks[i].Hash.WriteTo(digest);
                p[4].Value = digest.ToArray();
                _addBlock.ExecuteNonQuery();
            }
        }

        private static bool TrySplit(string path, out string parentPath, out string name)
        {
            Span<char> scratch = stackalloc char[PathGuard.MaxTotalChars];
            if (!PathGuard.TryNormalize(path, scratch, out var written))
            {
                parentPath = string.Empty;
                name = string.Empty;
                return false;
            }

            var normalized = scratch[..written];
            var slash = normalized.LastIndexOf('/');
            parentPath = slash < 0 ? string.Empty : normalized[..slash].ToString();
            name = (slash < 0 ? normalized : normalized[(slash + 1)..]).ToString();
            return name.Length > 0;
        }

        private static string Normalize(string path)
        {
            Span<char> scratch = stackalloc char[PathGuard.MaxTotalChars];
            return PathGuard.TryNormalize(path, scratch, out var written) ? scratch[..written].ToString() : path;
        }

        private SqliteCommand Create(SqliteConnection connection, string sql)
        {
            var command = connection.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = sql;
            return command;
        }

        private static long ReadMaxSeq(SqliteConnection connection, SqliteTransaction transaction)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM entry";
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }
}
