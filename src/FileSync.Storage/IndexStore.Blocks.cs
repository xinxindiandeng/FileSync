using FileSync.Core;
using Microsoft.Data.Sqlite;

namespace FileSync.Storage;

/// <summary>
/// 块表读写（STOR-M12）。
///
/// 为什么块表要单独一段而不是塞进 <see cref="EntryBatchWriter"/>：
/// 块表**不随扫描生成**（扫描是 stat 级，算块哈希要读全文件），它是"要传这个文件时才有"的东西。
/// 把两条生命周期放进同一个批写器，会让"扫描一个 100 万文件的目录"顺手把 100 万 × N 个块行写进去。
///
/// `entry.block_size` 兼任**块表版本位**（ADR-019）：
/// * <c>0</c> = 还没有块表（或整文件单块策略）；
/// * <c>&gt;0</c> = 这张块表由 <see cref="CdcParams.Version"/> 为这个值的参数算出。
/// 参数档位随文件大小变化，所以"块表版本 != 当前档位"就等于"块表过期"，
/// 读取方据此重建，不需要额外的时间戳或代数。
/// </summary>
public sealed partial class IndexStore
{
    private const string BlockColumns = "SELECT off, len, hash FROM block WHERE entry_id = $id ORDER BY idx";

    /// <summary>读一个条目的块表（按块序）。空表返回空列表 —— 与"条目不存在"无法区分，调用方自己先查条目。</summary>
    public async ValueTask<IReadOnlyList<BlockRef>> GetBlocksAsync(long entryId, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var command = _write.CreateCommand();
            command.CommandText = BlockColumns;
            command.Parameters.AddWithValue("$id", entryId);

            var blocks = new List<BlockRef>();
            using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var hash = (byte[])reader.GetValue(2);
                if (hash.Length != BlockHash.SizeBytes)
                {
                    // 列里存了非 32 字节：索引已损坏。跳过而不是抛，避免"一个坏块让整个文件夹不可用"。
                    continue;
                }

                blocks.Add(new BlockRef(reader.GetInt64(0), reader.GetInt32(1), BlockHash.From(hash)));
            }

            return blocks;
        }
        finally
        {
            WriteGate.Release();
        }
    }

    /// <summary>
    /// 整表替换一个条目的块表，并同时写 <c>entry.block_size</c>（版本位）。
    ///
    /// 为什么是"整表替换"而不是增量：一次内容变更几乎必然改变块边界，增量合并只会留下
    /// 指向已不存在区间的旧行；而且块表最多几百行，DELETE + INSERT 比 diff 便宜。
    /// 删除与插入在同一个事务里 —— 否则崩溃会留下"一半新一半旧"的块表，而它看起来完全合法。
    ///
    /// 只改 <c>block_size</c>，**不动 version / seq**：块表是读侧缓存，不是内容变更。
    /// </summary>
    public async ValueTask ReplaceBlocksAsync(
        long entryId,
        IReadOnlyList<BlockRef> blocks,
        int cdcVersion,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentOutOfRangeException.ThrowIfNegative(cdcVersion);
        ct.ThrowIfCancellationRequested();

        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = BeginImmediate();
            var connection = transaction.Connection!;

            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM block WHERE entry_id = $id";
                delete.Parameters.AddWithValue("$id", entryId);
                delete.ExecuteNonQuery();
            }

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO block(entry_id, idx, off, len, hash) VALUES($id, $idx, $off, $len, $hash)";
                var id = insert.Parameters.Add("$id", SqliteType.Integer);
                var idx = insert.Parameters.Add("$idx", SqliteType.Integer);
                var off = insert.Parameters.Add("$off", SqliteType.Integer);
                var len = insert.Parameters.Add("$len", SqliteType.Integer);
                var hash = insert.Parameters.Add("$hash", SqliteType.Blob);

                id.Value = entryId;
                Span<byte> digest = stackalloc byte[BlockHash.SizeBytes];

                for (var i = 0; i < blocks.Count; i++)
                {
                    var block = blocks[i];
                    idx.Value = i;
                    off.Value = block.Offset;
                    len.Value = block.Size;
                    block.Hash.WriteTo(digest);
                    hash.Value = digest.ToArray();
                    insert.ExecuteNonQuery();
                }
            }

            using (var version = connection.CreateCommand())
            {
                version.Transaction = transaction;
                version.CommandText = "UPDATE entry SET block_size = $v WHERE id = $id";
                version.Parameters.AddWithValue("$v", cdcVersion);
                version.Parameters.AddWithValue("$id", entryId);
                version.ExecuteNonQuery();
            }

            transaction.Commit();
        }
        catch (SqliteException ex)
        {
            throw new StorageException($"写块表失败（entry={entryId}）", ex);
        }
        finally
        {
            WriteGate.Release();
        }
    }

    /// <summary>块表行数与字节合计。诊断用：能证明"这张表到底建了没有"。</summary>
    public ValueTask<(int Count, long Bytes)> GetBlockTableStatsAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = "SELECT COUNT(*), COALESCE(SUM(len), 0) FROM block";
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return ValueTask.FromResult((0, 0L));
        }

        return ValueTask.FromResult((reader.GetInt32(0), reader.GetInt64(1)));
    }
}
