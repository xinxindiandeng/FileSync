using System.Buffers;
using FileSync.Core;
using Microsoft.Win32.SafeHandles;

namespace FileSync.Storage;

/// <summary>
/// 一个文件的块表。它是"Engine 零 I/O"的接缝：<c>ENGN</c> 只拿这个对象，
/// 永远看不到 <see cref="SafeFileHandle"/>。
/// </summary>
public sealed class BlockMap
{
    public required IReadOnlyList<BlockRef> Blocks { get; init; }

    /// <summary>写入 <c>entry.block_size</c>；CDC 参数一变版本就变，旧块表不可混用。</summary>
    public required int CdcVersion { get; init; }

    public required long Size { get; init; }

    public bool IsEmpty => Blocks.Count == 0;

    /// <summary>文件不存在。用单例是为了让调用方能 <see cref="IsMissing"/> 判断，不必比较内容。</summary>
    public static BlockMap Missing { get; } = new() { Blocks = [], CdcVersion = 0, Size = 0 };

    /// <summary>文件被其它程序独占打开。与"空文件"必须区分。</summary>
    public static BlockMap Locked { get; } = new() { Blocks = [], CdcVersion = 0, Size = 0 };

    /// <summary>是否为 <see cref="Missing"/> 单例。</summary>
    public bool IsMissing => ReferenceEquals(this, Missing);

    /// <summary>是否为 <see cref="Locked"/> 单例。</summary>
    public bool IsLocked => ReferenceEquals(this, Locked);
}

/// <summary>
/// 块映射构建（STOR-M06）：读文件 → FastCDC 切点 → SHA-256 → 纯数据。
///
/// 流式做法：每次只读一个 <c>Max</c> 大小的窗口，窗口起点始终是上一个切点；
/// <see cref="FastCdc.Split"/> 的契约就是"输入从上一个切点开始"，因此不需要把整个文件读进内存。
/// 代价是窗口尾部未切的部分会在下一次读取时重扫一遍，最坏约 <c>Max / Average</c> 倍扫描量
/// （默认档 4 倍），但 SHA-256 只对每个块算一次。ponytail: 若基准显示扫描成为瓶颈，
/// 再把 FastCdc 改成可中途暂停的增量状态机，接口不变。
///
/// 文件在读取期间被截断时按已读到的前缀产出 —— 这与"读到一半文件变了"是同一类问题，
/// 由上层用 mtime/FileId 复核（<c>ChangedDuringRead</c>）后再决定是否重建。
/// </summary>
public static class BlockMapBuilder
{
    /// <summary>
    /// 单个窗口最多能切出多少块。四档参数里 <c>Max / Min</c> 最大是 16，留一倍余量。
    /// </summary>
    private const int MaxCutsPerWindow = 32;

    /// <summary>
    /// 主路径：按路径读。文件消失 → <see cref="BlockMap.Missing"/>；
    /// 被独占 → <see cref="BlockMap.Locked"/>；其它 I/O 失败照常抛，由上层按 <see cref="Errors"/> 归类。
    /// 共享模式含 <c>Delete</c>（I2-01）：读取期间允许对端删除/改名，不制造虚假占用。
    ///
    /// ⚠ 这个方法**必须 `await` 到底**再离开 `using`：它以前是"返回一个已完成 ValueTask"，
    /// 于是 `using var handle` 在读取全部发生在同一次调用内时才碰巧安全。读取改成异步之后，
    /// 直接 `return BuildFromHandleAsync(...)` 会在 ValueTask 还没完成时就释放句柄
    /// （use-after-dispose），症状是随机的 <c>ObjectDisposedException</c> 或读到 0 字节。
    /// </summary>
    public static async ValueTask<BlockMap> BuildAsync(string fullPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        ct.ThrowIfCancellationRequested();

        if (!File.Exists(fullPath))
        {
            return BlockMap.Missing;
        }

        try
        {
            using var handle = File.OpenHandle(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            return await BuildFromHandleAsync(handle, RandomAccess.GetLength(handle), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return BlockMap.Missing;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 0x20 or 0x21)
        {
            // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
            return BlockMap.Locked;
        }
    }

    /// <summary>
    /// 主路径的真实实现：句柄已由 <c>PathRealizer</c> 复核过（STOR-M07），这里不再碰路径。
    /// <paramref name="size"/> 由调用方给出，避免"打开后又 stat 一次"的 TOCTOU 窗口。
    ///
    /// 读用 <see cref="RandomAccess.ReadAsync"/>：冷启动会 4 路并发构建，
    /// 同步读会把 4 个线程池线程按在盘上；异步读让"4 路并发"真的是 I/O 并发而不是 4 个阻塞线程。
    /// CPU 部分（FastCDC 切点 + SHA-256）仍是同步的 —— 它本来就是 CPU 工作。
    /// </summary>
    public static async ValueTask<BlockMap> BuildFromHandleAsync(SafeFileHandle handle, long size, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        ct.ThrowIfCancellationRequested();

        var parameters = CdcParams.ForFileSize(size);
        if (size == 0)
        {
            return new BlockMap { Blocks = [], CdcVersion = parameters.Version, Size = 0 };
        }

        // 窗口不超过 Max；小文件（版本 1 的 Max = int.MaxValue）自然退化成"整文件一个窗口"。
        var window = (int)Math.Min(parameters.Max, size);
        var buffer = ArrayPool<byte>.Shared.Rent(window);
        var cuts = new int[MaxCutsPerWindow];
        var blocks = new List<BlockRef>();

        using var hasher = new BlockHasher();

        try
        {
            var offset = 0L;
            while (offset < size)
            {
                ct.ThrowIfCancellationRequested();

                var wanted = (int)Math.Min(window, size - offset);
                var available = await ReadFullAsync(handle, buffer, wanted, offset, ct).ConfigureAwait(false);
                if (available == 0)
                {
                    break; // 读取期间被截断：按已读到的前缀产出
                }

                // Span 只在 await 之后取（Y1-09：不跨 await 持 Span）。
                var span = buffer.AsSpan(0, available);
                var cutCount = FastCdc.Split(span, parameters, cuts);

                var consumed = 0;
                for (var i = 0; i < cutCount; i++)
                {
                    AddBlock(blocks, span, consumed, cuts[i] - consumed, offset + consumed, hasher);
                    consumed = cuts[i];
                }

                if (offset + available == size)
                {
                    // 文件末尾：CDC 不为末尾产切点，剩余不足 Max 的残块整体作为最后一块。
                    AddBlock(blocks, span, consumed, available - consumed, offset + consumed, hasher);
                    offset += available;
                    break;
                }

                if (cutCount == 0)
                {
                    // 短读（文件被截断）且没有切点：把拿到的部分收尾，避免原地死循环。
                    AddBlock(blocks, span, consumed, available - consumed, offset + consumed, hasher);
                    offset += available;
                    break;
                }

                offset += consumed;
            }
        }
        finally
        {
            // 缓冲区无论成功失败都归还（M1-01）。
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new BlockMap
        {
            Blocks = blocks,
            CdcVersion = parameters.Version,
            Size = size,
        };
    }

    /// <summary>把一个块区间算成 <see cref="BlockRef"/>。空区间不产出条目。</summary>
    private static void AddBlock(
        List<BlockRef> blocks,
        ReadOnlySpan<byte> buffer,
        int start,
        int length,
        long fileOffset,
        BlockHasher hasher)
    {
        if (length <= 0)
        {
            return;
        }

        hasher.Append(buffer.Slice(start, length));
        var hash = hasher.Finish();
        hasher.Reset(); // 复用同一个实例，避免每块一次 SHA-256 上下文分配
        blocks.Add(new BlockRef(fileOffset, length, hash));
    }

    /// <summary>
    /// 读满目标缓冲区；只有遇到 EOF 才返回不足量。
    /// <see cref="RandomAccess.ReadAsync"/> 允许短读，直接用它会让切点计算拿错数据。
    /// 参数用 <c>(buffer, 起, 长)</c> 而不是 <c>Memory</c>：调用方手里只有 <c>byte[]</c>，
    /// 在这里切一次比在每个调用点切一次更难写错（Span 不能跨 await，返回后由调用方重新切）。
    /// </summary>
    private static async ValueTask<int> ReadFullAsync(
        SafeFileHandle handle,
        byte[] buffer,
        int count,
        long offset,
        CancellationToken ct)
    {
        var total = 0;
        while (total < count)
        {
            var read = await RandomAccess
                .ReadAsync(handle, buffer.AsMemory(total, count - total), offset + total, ct)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
