using FileSync.Core;
using Microsoft.Data.Sqlite;

namespace FileSync.Storage;

/// <summary>
/// 批量写入（STOR-M03，D1-08）：攒一批 → 一个 <c>BEGIN IMMEDIATE</c> → 逐行执行 → 一次提交。
/// 逐条提交会把 100 万文件变成 100 万次 fsync（架构 §10.4 的第二个瓶颈），所以这个类存在的
/// 唯一理由就是"别每行开一次事务"。
///
/// **文件夹作用域由构造函数绑定**（ADR-016）：一轮扫描只属于一个文件夹，
/// 让每行自带 folder_id 等于把"作用域"这个不变量的维护权交给 100 万个调用点。
///
/// 失败语义：提交失败时**缓冲不清空**，调用方可以原样重试；重试期间不分配新事务，
/// 因此不会出现"一半已提交、一半还在缓冲"的中间态。
///
/// 并发：与 JournalStore 共用 <see cref="IndexStore.WriteGate"/>，保证"单写连接"在跨组件时也成立；
/// 这里只是让误用不会变成两个线程同时用一条连接。
/// </summary>
public sealed class EntryBatchWriter
{
    /// <summary>一批的上限。太小 → fsync 次数回升；太大 → 崩溃时回滚的日志变长。</summary>
    private const int BatchSize = 5000;

    private const string InsertPrefix = """
        INSERT INTO entry(id, parent_id, name, type, size, mtime_utc, fs_file_id, version, deleted, seq, block_size, folder_id)
        VALUES($id, $parent, $name, $type, $size, $mtime, $fid, $ver, $deleted, $seq, $block, $folder)
        ON CONFLICT(id) DO UPDATE SET
          parent_id = excluded.parent_id,
          name      = excluded.name,
          type      = excluded.type,
          size      = excluded.size,
          mtime_utc = excluded.mtime_utc,
          fs_file_id = excluded.fs_file_id,
          version   = excluded.version,
          deleted   = excluded.deleted,
          block_size = excluded.block_size,
          -- 空作用域不许抹掉已有归属：未绑文件夹的写入（旧路径、测试、将来的 journal 回放）
          -- 只应"不知道",不该"撤销"别人已经写对的值。
          folder_id = CASE WHEN excluded.folder_id <> '' THEN excluded.folder_id ELSE entry.folder_id END
        """;

    /// <summary>同步相关变更：seq 前进到本批新分配的值。</summary>
    private const string UpsertAdvanceSql = InsertPrefix + ",\n  seq = excluded.seq";

    /// <summary>MetadataOnly：不写 seq 赋值，保留行上已有的游标（文档 CORE-M06 的硬约束）。</summary>
    private const string UpsertPreserveSql = InsertPrefix;

    private readonly IndexStore _store;
    private readonly List<PendingRow> _pending = new(BatchSize);

    /// <summary>缓冲行 + 是否推进 seq。MetadataOnly 事件用 <c>false</c>。</summary>
    /// <remarks>
    /// <c>PurgeBlocks</c>：条目**类型变了**（文件↔目录）或内容已被整体替换时，
    /// 旧的块行指向不再存在的文件区间，留着会让"本地已有该块"的判断直接读错数据。
    /// 删除与 upsert 必须在同一个事务里，否则崩溃会留下"目录行 + 文件的块"。
    /// </remarks>
    private readonly record struct PendingRow(EntryRow Row, bool AdvanceSeq, bool PurgeBlocks);

    public EntryBatchWriter(IndexStore store, string folderId = "")
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        FolderId = folderId ?? string.Empty;
    }

    /// <summary>
    /// 本写入器所属的文件夹（<c>entry.folder_id</c>）。空串表示"未绑定"：
    /// 行照写，但按文件夹统计时不计入任何一个文件夹 —— 这比默认塞进第一个文件夹诚实。
    /// </summary>
    public string FolderId { get; }

    /// <summary>缓冲中的行数。达标会自动提交；失败后它会保留，便于诊断。</summary>
    public int PendingCount => _pending.Count;

    /// <summary>
    /// 追加一行（同步相关变更，seq 前进）。满 5000 条立即提交；
    /// 提交异常向上抛 <see cref="StorageException"/>，行仍在缓冲里。
    /// </summary>
    public ValueTask Add(EntryRow row, CancellationToken ct) => Add(row, advanceSeq: true, purgeBlocks: false, ct);

    /// <summary>
    /// MetadataOnly 走 <paramref name="advanceSeq"/>=<c>false</c>：行照写，但不改 seq
    /// （文档 CORE-M06：一次 <c>attrib</c> 全盘扫描不能把 delta 游标冲掉）。
    /// 插入新行时仍会分配 seq —— 新文件本身是同步相关的。
    /// </summary>
    public ValueTask Add(EntryRow row, bool advanceSeq, CancellationToken ct) =>
        Add(row, advanceSeq, purgeBlocks: false, ct);

    /// <summary>
    /// 带"先清块"的写入。<paramref name="purgeBlocks"/>=<c>true</c> 时在同一事务里先
    /// <c>DELETE FROM block WHERE entry_id = ?</c> 再 upsert 行 —— 类型变化（文件↔目录）必须用它，
    /// 否则一个变成目录的条目会留着旧文件的块区间。
    /// </summary>
    public async ValueTask Add(EntryRow row, bool advanceSeq, bool purgeBlocks, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _pending.Add(new PendingRow(row, advanceSeq, purgeBlocks));
            if (_pending.Count >= BatchSize)
            {
                Commit(ct);
            }
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>把剩余行提交掉。无待写行时是 no-op（幂等）。</summary>
    public async ValueTask FlushAsync(CancellationToken ct)
    {
        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Commit(ct);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>
    /// 单事务提交整个缓冲。复用同一条 <see cref="SqliteCommand"/> 与参数槽：SQLite 只做一次语句编译，
    /// 100 万行不会变成 100 万次 prepare。
    ///
    /// seq 在这里分配：<c>MAX(seq)</c> 与插入在同一个 <c>BEGIN IMMEDIATE</c> 里，
    /// 所以"行可见"与"seq 已占号"永远同时发生 —— 这是在写入层而不是扫描器里发号的全部理由。
    /// </summary>
    private void Commit(CancellationToken ct)
    {
        if (_pending.Count == 0)
        {
            return;
        }

        var committed = false;
        try
        {
            using var transaction = _store.BeginImmediate();
            var connection = transaction.Connection!;

            var nextSeq = ReadMaxSeq(connection, transaction);
            using var advanceCommand = Prepare(connection, transaction, UpsertAdvanceSql);
            using var preserveCommand = Prepare(connection, transaction, UpsertPreserveSql);
            using var purgeCommand = Prepare(connection, transaction, "DELETE FROM block WHERE entry_id = $id");
            var purgeId = purgeCommand.Parameters.Add("$id", SqliteType.Integer);
            var advanceSlots = GetSlots(advanceCommand);
            var preserveSlots = GetSlots(preserveCommand);

            for (var i = 0; i < _pending.Count; i++)
            {
                // 取消时整个事务回滚，缓冲原样保留，重试从第一行开始。
                if ((i & 255) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                var pending = _pending[i];
                var row = pending.Row;
                var command = pending.AdvanceSeq ? advanceCommand : preserveCommand;
                var slots = pending.AdvanceSeq ? advanceSlots : preserveSlots;

                if (pending.PurgeBlocks)
                {
                    purgeId.Value = row.Id;
                    purgeCommand.ExecuteNonQuery();
                }

                slots[0].Value = row.Id;
                slots[1].Value = row.ParentId;
                slots[2].Value = row.Name;
                slots[3].Value = row.Type;
                slots[4].Value = row.Size;
                slots[5].Value = row.MtimeUtc;
                slots[6].Value = (object?)row.FsFileId ?? DBNull.Value;
                slots[7].Value = row.Version;
                slots[8].Value = row.Deleted ? 1 : 0;
                // 不推进的行也占一个号：宁可留空洞，也不要回退或复用游标。
                slots[9].Value = ++nextSeq;
                slots[10].Value = row.BlockSize;
                slots[11].Value = FolderId;
                command.ExecuteNonQuery();
            }

            transaction.Commit();
            committed = true;
        }
        catch (SqliteException ex)
        {
            throw new StorageException($"批量写入失败（{_pending.Count} 行未提交，缓冲已保留）", ex);
        }
        finally
        {
            // 只有提交成功才清空：异常路径下 transaction 的 Dispose 已负责回滚。
            if (committed)
            {
                _pending.Clear();
            }
        }
    }

    private static SqliteCommand Prepare(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    /// <summary>参数按固定序号取用，避免每行做 12 次按名查找。命名只为了 SQL 可读。</summary>
    private static SqliteParameter[] GetSlots(SqliteCommand command)
    {
        var slots = new SqliteParameter[12];
        slots[0] = command.Parameters.Add("$id", SqliteType.Integer);
        slots[1] = command.Parameters.Add("$parent", SqliteType.Integer);
        slots[2] = command.Parameters.Add("$name", SqliteType.Text);
        slots[3] = command.Parameters.Add("$type", SqliteType.Integer);
        slots[4] = command.Parameters.Add("$size", SqliteType.Integer);
        slots[5] = command.Parameters.Add("$mtime", SqliteType.Integer);
        slots[6] = command.Parameters.Add("$fid", SqliteType.Blob);
        slots[7] = command.Parameters.Add("$ver", SqliteType.Blob);
        slots[8] = command.Parameters.Add("$deleted", SqliteType.Integer);
        slots[9] = command.Parameters.Add("$seq", SqliteType.Integer);
        slots[10] = command.Parameters.Add("$block", SqliteType.Integer);
        slots[11] = command.Parameters.Add("$folder", SqliteType.Text);
        return slots;
    }

    private static long ReadMaxSeq(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Prepare(connection, transaction, "SELECT COALESCE(MAX(seq), 0) FROM entry");
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
