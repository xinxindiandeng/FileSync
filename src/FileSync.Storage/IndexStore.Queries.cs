using System.Buffers.Binary;
using FileSync.Core;
using Microsoft.Data.Sqlite;

namespace FileSync.Storage;

/// <summary>
/// <c>entry</c> 表的一行。名字与父 ID 分离存储（路径不入库），这是 USN 重命名 O(1) 的前提。
/// <see cref="Version"/> 保留编码后的原始字节：查询层不做解码，避免把"索引损坏"变成每次查询都可能抛异常。
/// <see cref="Seq"/> 是本地 delta 游标，**由写入层分配**（<c>EntryBatchWriter</c>），查询读回；
/// 调用方传入的值只用于测试/导入，正常写路径会被覆盖 —— 扫描器产出的 <c>RawEntry</c> 里根本没有 seq。
/// </summary>
public sealed record EntryRow(
    long Id,
    long ParentId,
    string Name,
    int Type,
    long Size,
    long MtimeUtc,
    byte[]? FsFileId,
    byte[] Version,
    bool Deleted,
    long Seq,
    int BlockSize);

/// <summary>
/// hash 前缀命中的一个块。8B 前缀只是索引，调用方必须复核 <see cref="Hash"/> 的全部 32 字节。
/// Offset/Length 让"本地已有相同块"时可以直接从旧文件按区间读，不必再查一次块表。
/// </summary>
public readonly record struct BlockLocation(
    long EntryId,
    int BlockIndex,
    long Offset,
    int Length,
    BlockHash Hash);

/// <summary>
/// STOR-M02 索引查询。全部 SELECT 显式列名（D1-05），列序与 <see cref="ToEntry"/> 的序号一一对应；
/// 任何一处改列，另一处必须同步改 —— 这是刻意的：让"少读一列"在编译期看不出来，但在自检里立刻炸。
///
/// 查询与写共用一个连接。引擎的执行顺序是"扫描 → 批量写 → 提交 → 再查询"，
/// 不允许在批事务中途查询（否则会看到未提交的行）；M03 落地时把这条约束写进 EntryBatchWriter。
/// </summary>
public sealed partial class IndexStore
{
    /// <summary>entry 的列序；拼接在 FROM 前面使用。</summary>
    private const string EntryColumns =
        "SELECT id, parent_id, name, type, size, mtime_utc, fs_file_id, version, deleted, seq, block_size";

    /// <summary>热路径（每个 USN 事件一次）：按父 + 名精确定位。</summary>
    public ValueTask<EntryRow?> GetByParentName(long parentId, ReadOnlySpan<char> name, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = EntryColumns + " FROM entry WHERE parent_id = $parent AND name = $name LIMIT 1";
        command.Parameters.AddWithValue("$parent", parentId);
        command.Parameters.AddWithValue("$name", name.ToString());

        using var reader = command.ExecuteReader();
        return ValueTask.FromResult(reader.Read() ? ToEntry(reader) : null);
    }

    public ValueTask<EntryRow?> GetById(long id, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = EntryColumns + " FROM entry WHERE id = $id LIMIT 1";
        command.Parameters.AddWithValue("$id", id);

        using var reader = command.ExecuteReader();
        return ValueTask.FromResult(reader.Read() ? ToEntry(reader) : null);
    }

    /// <summary>
    /// 按 USN FileId 找条目。**只是 rename/move 的提示**：FileId 会被复用，
    /// 调用方必须再叠加 size + 块表确认（评审小问题 ③），不能直接据此认定"同一个文件"。
    /// </summary>
    public ValueTask<EntryRow?> GetByFileId(ReadOnlySpan<byte> fsFileId, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = EntryColumns + " FROM entry WHERE fs_file_id = $fid LIMIT 1";
        command.Parameters.AddWithValue("$fid", fsFileId.ToArray());

        using var reader = command.ExecuteReader();
        return ValueTask.FromResult(reader.Read() ? ToEntry(reader) : null);
    }

    /// <summary>
    /// 增量拉取：<c>seq &gt; fromSeq</c> 升序。limit 为负按 0 处理 ——
    /// SQLite 的 <c>LIMIT -1</c> 表示"不限"，不能把参数错误放大成全表扫描。
    /// </summary>
    public ValueTask<IReadOnlyList<EntryRow>> GetDelta(long fromSeq, int limit, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        var take = Math.Max(limit, 0);
        var rows = new List<EntryRow>(Math.Min(take, 5000));

        using var command = _write.CreateCommand();
        command.CommandText = EntryColumns + " FROM entry WHERE seq > $seq ORDER BY seq LIMIT $limit";
        command.Parameters.AddWithValue("$seq", fromSeq);
        command.Parameters.AddWithValue("$limit", take);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(ToEntry(reader));
        }

        return ValueTask.FromResult<IReadOnlyList<EntryRow>>(rows);
    }

    /// <summary>直接子项。递归删目录时每一层各查一次，不在这里做递归（层次由引擎控制）。</summary>
    public ValueTask<IReadOnlyList<EntryRow>> GetChildren(
        long parentId,
        bool includeDeleted,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = EntryColumns
            + " FROM entry WHERE parent_id = $parent"
            + (includeDeleted ? string.Empty : " AND deleted = 0")
            + " ORDER BY name";
        command.Parameters.AddWithValue("$parent", parentId);

        var rows = new List<EntryRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(ToEntry(reader));
        }

        return ValueTask.FromResult<IReadOnlyList<EntryRow>>(rows);
    }

    /// <summary>
    /// 8B hash 前缀预筛（<c>ix_block_hash8</c>）。命中结果里仍可能包含完整 32B 不同的块，
    /// 去重前必须逐条比对 <see cref="BlockLocation.Hash"/>。
    /// </summary>
    public ValueTask<IReadOnlyList<BlockLocation>> FindByHashPrefix(ulong prefix64, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        // 索引建在 substr(hash,1,8) 上，即原始字节序的前 8 字节；Prefix64 是它们的无符号大端值。
        Span<byte> prefix = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(prefix, prefix64);

        using var command = _write.CreateCommand();
        command.CommandText =
            "SELECT entry_id, idx, off, len, hash FROM block WHERE substr(hash,1,8) = $prefix";
        command.Parameters.AddWithValue("$prefix", prefix.ToArray());

        var hits = new List<BlockLocation>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            hits.Add(new BlockLocation(
                reader.GetInt64(0),
                reader.GetInt32(1),
                reader.GetInt64(2),
                reader.GetInt32(3),
                BlockHash.From((byte[])reader.GetValue(4))));
        }

        return ValueTask.FromResult<IReadOnlyList<BlockLocation>>(hits);
    }

    /// <summary>按 <see cref="EntryColumns"/> 的固定列序构行；改列必须同步改这里。</summary>
    private static EntryRow ToEntry(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetInt64(1),
        reader.GetString(2),
        reader.GetInt32(3),
        reader.GetInt64(4),
        reader.GetInt64(5),
        reader.IsDBNull(6) ? null : (byte[])reader.GetValue(6),
        (byte[])reader.GetValue(7),
        reader.GetInt64(8) != 0,
        reader.GetInt64(9),
        reader.GetInt32(10));
}
