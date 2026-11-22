using FileSync.Core;
using Microsoft.Win32.SafeHandles;

namespace FileSync.Storage;

/// <summary>按块读盘的结果。<c>Unavailable</c> 与 <c>Mismatch</c> 必须分开：
/// 前者是"这块现在不该给"（文件变了/越界），后者是"给了但字节不对"（磁盘/介质问题）。</summary>
public enum BlockReadStatus
{
    Ok,

    /// <summary>文件不在了。</summary>
    Missing,

    /// <summary>被其它程序独占（正常现象：Word 打开文档时就是这样）。</summary>
    Locked,

    /// <summary>请求的区间超出当前文件长度。</summary>
    OutOfRange,

    /// <summary>读到的字节 hash 与期望不符 —— 服务端索引过期或文件正在被改。</summary>
    Mismatch,
}

/// <summary>读块结果。<paramref name="Payload"/> 只在 <see cref="BlockReadStatus.Ok"/> 时非 null，调用方负责 Dispose。</summary>
public readonly record struct BlockReadResult(BlockReadStatus Status, BlockPayload? Payload);

/// <summary>
/// 服务端的"按块读盘"（STOR-M12）。这是 <c>BlockRequest</c> 落到文件系统的唯一入口。
///
/// 与 <see cref="BlockMapBuilder"/> 的分工：那个负责"整文件的块表"，这个负责"表里的某一块的字节"。
/// 两者都只在 Storage 层出现，Engine 只看得到 <see cref="BlockReadResult"/>。
///
/// 共享模式含 <c>Delete</c>（I2-01）：服务端读块时允许对端删除/改名，
/// 不要因为我们正在读就让别人删不掉文件。
/// </summary>
public static class BlockReader
{
    /// <summary>
    /// 读 <paramref name="offset"/> 起 <paramref name="length"/> 字节，并校验 hash。
    /// **hash 由本地重算**：期望值来自索引，实际值来自磁盘，两者不一致说明索引过期。
    /// </summary>
    public static ValueTask<BlockReadResult> ReadAsync(
        string fullPath,
        long offset,
        int length,
        BlockHash expected,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);

        if (length > BlockPayload.MaxBlockBytes)
        {
            return ValueTask.FromResult(new BlockReadResult(BlockReadStatus.OutOfRange, null));
        }

        ct.ThrowIfCancellationRequested();

        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ValueTask.FromResult(new BlockReadResult(BlockReadStatus.Missing, null));
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 0x20 or 0x21)
        {
            return ValueTask.FromResult(new BlockReadResult(BlockReadStatus.Locked, null));
        }

        using (handle)
        {
            var size = RandomAccess.GetLength(handle);
            if (offset > size || length > size - offset)
            {
                // 文件被截断/被替换：索引里的块表已经不适用。返回 OutOfRange 而不是短读，
                // 后者会让调用方把"半块"当成完整块。
                return ValueTask.FromResult(new BlockReadResult(BlockReadStatus.OutOfRange, null));
            }

            var buffer = BlockPayload.Rent(length);
            try
            {
                var read = ReadFull(handle, buffer.AsSpan(0, length), offset);
                if (read != length)
                {
                    ArrayPoolReturn(buffer);
                    return ValueTask.FromResult(new BlockReadResult(BlockReadStatus.OutOfRange, null));
                }

                var actual = BlockHasher.Compute(buffer.AsSpan(0, length));
                if (actual != expected)
                {
                    ArrayPoolReturn(buffer);
                    return ValueTask.FromResult(new BlockReadResult(BlockReadStatus.Mismatch, null));
                }

                return ValueTask.FromResult(new BlockReadResult(
                    BlockReadStatus.Ok,
                    new BlockPayload(buffer, length, actual)));
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 0x20 or 0x21)
            {
                ArrayPoolReturn(buffer);
                return ValueTask.FromResult(new BlockReadResult(BlockReadStatus.Locked, null));
            }
            catch
            {
                ArrayPoolReturn(buffer);
                throw;
            }
        }
    }

    /// <summary>归还一个自己租的缓冲。<see cref="BlockPayload"/> 的构造会接管它，所以失败路径必须自己还。</summary>
    private static void ArrayPoolReturn(byte[] buffer) => System.Buffers.ArrayPool<byte>.Shared.Return(buffer);

    /// <summary><see cref="RandomAccess.Read"/> 允许短读；直接用它会让 hash 算在半截数据上。</summary>
    private static int ReadFull(SafeFileHandle handle, Span<byte> destination, long offset)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = RandomAccess.Read(handle, destination[total..], offset + total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
