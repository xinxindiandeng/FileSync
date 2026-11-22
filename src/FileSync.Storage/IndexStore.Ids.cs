using System.Buffers.Binary;
using System.Globalization;
using FileSync.Core;

namespace FileSync.Storage;

/// <summary>
/// 条目 id 发号（STOR-M01 的一部分）：单调、可预留、绝不复用。
///
/// **为什么必须有这一段**：`entry.id` 是 <c>INTEGER PRIMARY KEY</c> 但没有 <c>AUTOINCREMENT</c>，
/// 谁都可能顺手写成"插入时不带 id，让 SQLite 自己分配"。那在单写者下也能跑，
/// 可一旦要"父目录 id 先于子行确定"（扫描落库正是如此），就必须由调用方先拿到 id。
/// 更糟的是 SQLite 在最大行被删后会复用该 rowid —— 而 id 被 block/journal/path_cache 引用。
///
/// 语义（三条，测试逐条锁死）：
/// 1. **预留即消耗**：预留 1000 个只用 3 个，剩下 997 个就是空洞，不回收。
/// 2. **不回退**：任何路径下 <c>next_entry_id</c> 只增不减。
/// 3. **库内自洽**：发号器落后于 <c>MAX(id)</c> 时（旧库升级、外部写入）以 <c>MAX(id)+1</c> 为准。
/// </summary>
public sealed partial class IndexStore
{
    /// <summary>一次性预留的 id 段长度。够覆盖一个中型目录，又不至于一次浪费太多号。</summary>
    public const int DefaultIdBlock = 1000;

    /// <summary>
    /// 预留 <paramref name="count"/> 个连续 id，返回段首。段内使用 <c>firstId + i</c>。
    ///
    /// 为什么在**独立事务**里预留、而不是等真正写入时再发号：
    /// 扫描落库时"子条目的 id"要先于"子条目的行"确定（父目录 id 已经写进子行的 parent_id）。
    /// 预留独立提交，意味着崩溃后最多浪费一段号，而不是让两条记录抢同一个 id。
    /// </summary>
    public long ReserveEntryIds(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        WriteGate.Wait();
        try
        {
            using var transaction = BeginImmediate();
            var start = AllocateId(transaction.Connection!, transaction, count);
            transaction.Commit();
            return start;
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            throw new StorageException($"预留 {count} 个条目 id 失败", ex);
        }
        finally
        {
            WriteGate.Release();
        }
    }

    /// <summary>
    /// 在**调用方已有的事务**里发号。给"根条目"这类"必须与 folder 行同生共死"的场景用：
    /// 单独开事务会让"folder 行已提交、根条目没建"变成一个真实可发生的中间态。
    /// </summary>
    internal static long AllocateId(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction,
        int count = 1)
    {
        // 先把发号器拉齐到 MAX(id)+1：旧库升级、或有人绕过本类直接插入时，这一步兜住。
        using (var align = connection.CreateCommand())
        {
            align.Transaction = transaction;
            align.CommandText = """
                UPDATE meta
                   SET value = (SELECT COALESCE(MAX(id), 0) + 1 FROM entry)
                 WHERE key = 'next_entry_id'
                   AND value < (SELECT COALESCE(MAX(id), 0) + 1 FROM entry)
                """;
            align.ExecuteNonQuery();
        }

        long start;
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT value FROM meta WHERE key = 'next_entry_id'";
            var scalar = read.ExecuteScalar();
            if (scalar is null)
            {
                // V4 之前建的库被绕过迁移直接打开才会走到这里；补一行而不是崩。
                using var seed = connection.CreateCommand();
                seed.Transaction = transaction;
                seed.CommandText = "INSERT OR IGNORE INTO meta(key, value) VALUES ('next_entry_id', 1)";
                seed.ExecuteNonQuery();
                start = 1;
            }
            else
            {
                start = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
            }
        }

        using (var advance = connection.CreateCommand())
        {
            advance.Transaction = transaction;
            advance.CommandText = "UPDATE meta SET value = $next WHERE key = 'next_entry_id'";
            advance.Parameters.AddWithValue("$next", start + count);
            advance.ExecuteNonQuery();
        }

        return start;
    }

    /// <summary>当前发号器位置（只读，诊断与测试用）。</summary>
    public long PeekNextEntryId()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var command = _write.CreateCommand();
        command.CommandText = "SELECT value FROM meta WHERE key = 'next_entry_id'";
        var scalar = command.ExecuteScalar();
        return scalar is null ? 1 : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// <c>fs_file_id</c> 的落库编码：**8 字节大端**。
///
/// 架构 §5.2 写的是 128 位（ReFS），而扫描器现在只给 64 位（<c>GetFileInformationByHandle</c> 的
/// <c>nFileIndexHigh/Low</c>）。先按 8 字节存，等换 <c>FILE_ID_INFO</c> 时改为 16 字节 ——
/// 这个类就是唯一的编码点，改一处即可，不许在别处 <c>BitConverter</c>。
/// </summary>
public static class FsFileIdCodec
{
    public const int Size = 8;

    /// <summary>0 表示平台没给 id（网络盘、无权限），落库为 NULL 而不是全零。</summary>
    public static byte[]? Pack(ulong fileId) => fileId == 0 ? null : PackExact(fileId);

    public static byte[] PackExact(ulong fileId)
    {
        var bytes = new byte[Size];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, fileId);
        return bytes;
    }

    public static ulong Unpack(ReadOnlySpan<byte> bytes) =>
        bytes.Length == Size ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : 0;
}
