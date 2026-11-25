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

    /// <summary>
    /// 构建期间文件被改动（大小或 mtime 变了）。**这不是错误**：日志在被追加、下载还没结束，
    /// 都是正常现象。它只说"这一份块表对应的是过去的某个瞬间"，所以**不能落库** ——
    /// 落库就等于把一次瞬时快照当成长期事实，而读侧会按错误的块边界去取数据。
    /// </summary>
    public static BlockMap Changing { get; } = new() { Blocks = [], CdcVersion = 0, Size = 0 };

    /// <summary>是否为 <see cref="Missing"/> 单例。</summary>
    public bool IsMissing => ReferenceEquals(this, Missing);

    /// <summary>是否为 <see cref="Locked"/> 单例。</summary>
    public bool IsLocked => ReferenceEquals(this, Locked);

    /// <summary>是否为 <see cref="Changing"/> 单例。</summary>
    public bool IsChanging => ReferenceEquals(this, Changing);

    /// <summary>三种"没拿到可用块表"的形态：都不落库，但原因不同（消失 / 被占用 / 正在变）。</summary>
    public bool IsUnusable => IsMissing || IsLocked || IsChanging;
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
/// 文件在读取期间被截断或被改写时：**读到的前缀**照常算成块，但 <see cref="BuildAsync"/>
/// 会在返回前复核大小与 mtime，变了就返回 <see cref="BlockMap.Changing"/>（不落库、下一轮重建）。
/// 这条判据不是"锦上添花"：`BlockReader` 取块时会按块表里的 hash 复核内容，
/// 一份"对应的过去瞬间"的块表不会传错数据，但会让每次取块都判 Mismatch —— 失败而不是成功。
/// </summary>
public static class BlockMapBuilder
{
    /// <summary>
    /// 单个窗口最多能切出多少块。四档参数里 <c>Max / Min</c> 最大是 16，留一倍余量。
    /// </summary>
    private const int MaxCutsPerWindow = 32;

    /// <summary>
    /// 主路径：按路径读。文件消失 → <see cref="BlockMap.Missing"/>；
    /// 被独占 → <see cref="BlockMap.Locked"/>；**读的过程中被改了** → <see cref="BlockMap.Changing"/>；
    /// 其它 I/O 失败照常抛，由上层按 <see cref="Errors"/> 归类。
    ///
    /// 共享模式是 <c>ReadWrite | Delete</c>（I2-01），与 <see cref="BlockReader"/> 一致。
    /// 以前这里只给 <c>Read</c>：另一个进程以写方式打开（日志、正在下载的文件）就会拿到
    /// <c>ERROR_SHARING_VIOLATION</c>，于是那个文件**永远**被判成 <see cref="Locked"/>、永不入索引。
    /// 放开写共享之后，"读到一半内容变了"由 <see cref="IsStable"/> 兜住 ——
    /// 靠**复核**发现变化，而不是靠**拒绝**避免变化。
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
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.Asynchronous);

            // mtime 取在"开句柄之后、读之前"：开句柄这个动作本身不改 mtime，
            // 但它保证我们比较的是同一个文件对象对应的目录项。
            var size = RandomAccess.GetLength(handle);
            var mtime = LastWriteUtc(fullPath);

            var map = await BuildFromHandleAsync(handle, size, ct).ConfigureAwait(false);

            // 读后复核：大小或 mtime 变了 = 这份块表对应的是"过去的某个瞬间"。
            // 返回 Changing 而不抛：调用方据此**不落库**，下一轮重建即可。
            if (!IsStable(size, mtime, RandomAccess.GetLength(handle), LastWriteUtc(fullPath)))
            {
                return BlockMap.Changing;
            }

            return map;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return BlockMap.Missing;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 0x20 or 0x21)
        {
            // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION（对方用了 FileShare.None）
            return BlockMap.Locked;
        }
    }

    /// <summary>
    /// 读前读后是否一致。抽成纯函数是为了能被自检直接钉住 —— 真去构造"读到一半被写"的竞态
    /// 只能靠睡等，那种用例迟早变成偶发红。
    ///
    /// 两个判据缺一不可：**大小**变说明被追加/截断；**mtime** 变说明内容被原地改写
    /// （日志轮转、编辑器保存都这么干，大小可能一字节都不变）。
    /// </summary>
    public static bool IsStable(long sizeBefore, DateTime mtimeBefore, long sizeAfter, DateTime mtimeAfter) =>
        sizeBefore == sizeAfter && mtimeBefore == mtimeAfter;

    /// <summary>取最后写时间；文件在两次 stat 之间消失 → <see cref="DateTime.MinValue"/>（必然判为不稳定）。</summary>
    private static DateTime LastWriteUtc(string fullPath)
    {
        try
        {
            return File.GetLastWriteTimeUtc(fullPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return DateTime.MinValue;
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
