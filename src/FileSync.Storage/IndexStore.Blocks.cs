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
///
/// **为什么要"批"这一组方法**：冷启动时块表是一条一条算出来的，但落库不该是一条一条提交 ——
/// 5 万个文件就是 5 万次 <c>BEGIN IMMEDIATE</c> + 提交，冷启动时间几乎全花在事务边界上。
/// 批量版本只改"什么时候提交"，不改任何一行的写法（同一个 <see cref="WriteBlocks"/>）。
/// </summary>
public sealed partial class IndexStore
{
    private const string BlockColumns = "SELECT off, len, hash FROM block WHERE entry_id = $id ORDER BY idx";

    private int _blockTableCommits;

    /// <summary>
    /// 块表提交次数（进程内累计）。**诊断用**：冷启动门禁靠它证明"每 200 个文件一个事务"真的发生了，
    /// 而不是只相信耗时数字。它不是业务状态，也不落库。
    /// </summary>
    public int BlockTableCommits => Volatile.Read(ref _blockTableCommits);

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
                AppendBlock(blocks, reader);
            }

            return blocks;
        }
        finally
        {
            WriteGate.Release();
        }
    }

    /// <summary>
    /// 一次读多个条目的块表，按 <c>entry_id</c> 分组返回。
    ///
    /// 存在的唯一理由是**冷启动**：5 万个文件各走一遍"拿锁 → 建命令 → 执行 → 放锁"，
    /// 开销比读本身还大；这里把锁与预编译都摊到一次，循环里只做"绑 id + 走一遍主键索引"。
    ///
    /// 为什么不拼一条 <c>IN (...)</c>：静态门禁禁止插值 SQL，而"注入面为零"也救不了它 ——
    /// 规则要能被机器机械判定，一旦开了"我这条安全"的口子，下一条就没人守了。
    /// 代价是 N 次点查而不是一条范围查：<c>block</c> 是 <c>WITHOUT ROWID</c> 且主键 <c>(entry_id, idx)</c>，
    /// 每次执行就是一次 B 树定位，微秒级，实测 5 万文件仍在预算内。
    ///
    /// **没有块行的条目不会出现在结果里** —— "查不到"与"空块表"必须由调用方区分
    /// （前者是缓存未命中，后者可能是合法的空文件）。
    /// </summary>
    public async ValueTask<Dictionary<long, List<BlockRef>>> GetBlocksManyAsync(
        IReadOnlyList<long> entryIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entryIds);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        var result = new Dictionary<long, List<BlockRef>>(entryIds.Count);
        if (entryIds.Count == 0)
        {
            return result;
        }

        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var command = _write.CreateCommand();
            command.CommandText = BlockColumns;
            var id = command.Parameters.Add("$id", SqliteType.Integer);
            command.Prepare();

            foreach (var entryId in entryIds)
            {
                ct.ThrowIfCancellationRequested();

                id.Value = entryId;
                List<BlockRef>? blocks = null;
                using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        blocks ??= result[entryId] = [];
                        AppendBlock(blocks, reader);
                    }
                }
            }
        }
        finally
        {
            WriteGate.Release();
        }

        return result;
    }

    /// <summary>
    /// 整表替换一个条目的块表，并同时写 <c>entry.block_size</c>（版本位）。
    ///
    /// 为什么是"整表替换"而不是增量：一次内容变更几乎必然改变块边界，增量合并只会留下
    /// 指向已不存在区间的旧行；而且块表最多几百行，DELETE + INSERT 比 diff 便宜。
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
            using var writer = new BlockTableWriter(transaction);
            writer.Replace(entryId, blocks, cdcVersion);
            transaction.Commit();
            Interlocked.Increment(ref _blockTableCommits);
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

    /// <summary>
    /// 一批块表在**同一个事务**里落库，返回写入的条目数。
    ///
    /// 与逐个调用 <see cref="ReplaceBlocksAsync"/> 的差别只有事务边界：一条 <c>BEGIN IMMEDIATE</c>
    /// 覆盖整批。崩溃语义不变 —— 要么整批可见，要么整批不可见；块表是缓存，两种结果都自愈
    /// （版本位与块行同进同退，所以不会出现"版本位说新、块行是旧"的混合态）。
    ///
    /// 事务**不按条目数收尾，也不按块行数收尾**：调用方负责给一个块行数可控的批
    /// （冷启动按 200 文件）；这里不猜，因为块表密度差别太大（一个 4 KiB 文件 1 行，一个 100 MB 文件 25 行）。
    /// </summary>
    public async ValueTask<int> ReplaceBlocksBatchAsync(
        IReadOnlyList<(long EntryId, BlockMap Map)> items,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        ct.ThrowIfCancellationRequested();

        if (items.Count == 0)
        {
            return 0;
        }

        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = BeginImmediate();
            using var writer = new BlockTableWriter(transaction);
            foreach (var (entryId, map) in items)
            {
                writer.Replace(entryId, map.Blocks, map.CdcVersion);
            }

            transaction.Commit();
            Interlocked.Increment(ref _blockTableCommits);
            return items.Count;
        }
        catch (SqliteException ex)
        {
            throw new StorageException($"批量写块表失败（{items.Count} 个条目）", ex);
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

    /// <summary>把一行读成 <see cref="BlockRef"/>；哈希长度不对就跳过（一个坏块不该让整个文件夹不可用）。</summary>
    private static void AppendBlock(List<BlockRef> blocks, SqliteDataReader reader)
    {
        var hash = (byte[])reader.GetValue(2);
        if (hash.Length != BlockHash.SizeBytes)
        {
            // 列里存了非 32 字节：索引已损坏。跳过而不是抛，避免"一个坏块让整个文件夹不可用"。
            return;
        }

        blocks.Add(new BlockRef(reader.GetInt64(0), reader.GetInt32(1), BlockHash.From(hash)));
    }

    /// <summary>
    /// 一段事务内的块表写入器：三条命令各建一次、参数复用，整批只 prepare 一次。
    /// 单条与批量两个入口共用它 —— 两份 SQL 拷贝迟早漂移（改一处忘了另一处）。
    /// </summary>
    private sealed class BlockTableWriter : IDisposable
    {
        private readonly SqliteCommand _delete;
        private readonly SqliteCommand _insert;
        private readonly SqliteCommand _version;
        private readonly byte[] _digest = new byte[BlockHash.SizeBytes];

        private readonly SqliteParameter _dbId;
        private readonly SqliteParameter _insertId;
        private readonly SqliteParameter _index;
        private readonly SqliteParameter _offset;
        private readonly SqliteParameter _length;
        private readonly SqliteParameter _hash;
        private readonly SqliteParameter _versionValue;
        private readonly SqliteParameter _versionId;

        public BlockTableWriter(SqliteTransaction transaction)
        {
            var connection = transaction.Connection!;

            _delete = connection.CreateCommand();
            _delete.Transaction = transaction;
            _delete.CommandText = "DELETE FROM block WHERE entry_id = $id";
            _delete.Parameters.Add("$id", SqliteType.Integer);
            _delete.Prepare();

            _insert = connection.CreateCommand();
            _insert.Transaction = transaction;
            _insert.CommandText = "INSERT INTO block(entry_id, idx, off, len, hash) VALUES($id, $idx, $off, $len, $hash)";
            _insert.Parameters.Add("$id", SqliteType.Integer);
            _insert.Parameters.Add("$idx", SqliteType.Integer);
            _insert.Parameters.Add("$off", SqliteType.Integer);
            _insert.Parameters.Add("$len", SqliteType.Integer);
            _insert.Parameters.Add("$hash", SqliteType.Blob);
            _insert.Prepare();

            _version = connection.CreateCommand();
            _version.Transaction = transaction;

            // `stale = 0` 跟着版本位一起写：这个方法只在"块表**刚被成功构建**"时被调用
            // （读不到的文件由调用方挡在 Persist 之前），所以"块表能写进来"本身就是
            // "这个文件现在可读"的证据。让 stale 自己找地方清，是这类标记最常见的腐烂方式 ——
            // 而它上一次腐烂的形态就是：从来没有代码读它，也从来没有代码清它。
            _version.CommandText = "UPDATE entry SET block_size = $v, stale = 0 WHERE id = $id";
            _version.Parameters.Add("$v", SqliteType.Integer);
            _version.Parameters.Add("$id", SqliteType.Integer);
            _version.Prepare();

            _dbId = _delete.Parameters["$id"];
            _insertId = _insert.Parameters["$id"];
            _index = _insert.Parameters["$idx"];
            _offset = _insert.Parameters["$off"];
            _length = _insert.Parameters["$len"];
            _hash = _insert.Parameters["$hash"];
            _versionValue = _version.Parameters["$v"];
            _versionId = _version.Parameters["$id"];
        }

        /// <summary>先删后插再写版本位：三件事必须同批可见，否则会留下"看着合法的半张表"。</summary>
        public void Replace(long entryId, IReadOnlyList<BlockRef> blocks, int cdcVersion)
        {
            _dbId.Value = entryId;
            _delete.ExecuteNonQuery();

            _insertId.Value = entryId;
            for (var i = 0; i < blocks.Count; i++)
            {
                var block = blocks[i];
                _index.Value = i;
                _offset.Value = block.Offset;
                _length.Value = block.Size;
                block.Hash.WriteTo(_digest);
                _hash.Value = _digest;
                _insert.ExecuteNonQuery();
            }

            _versionValue.Value = cdcVersion;
            _versionId.Value = entryId;
            _version.ExecuteNonQuery();
        }

        public void Dispose()
        {
            _delete.Dispose();
            _insert.Dispose();
            _version.Dispose();
        }
    }
}
