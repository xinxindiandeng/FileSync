using System.Buffers;
using System.Text;
using FileSync.Core;
using FileSync.Ipc;

namespace FileSync.Host;

/// <summary>
/// 一页预览的读取参数。用 record 而不是七个位置参数：这里全是 <see cref="long"/> / <see cref="int"/>，
/// 传错一位编译器不会说话（offset 与 windowStart 写反过一次，界面表现是"点了跳到末尾没反应"）。
/// </summary>
internal readonly record struct PreviewReadRequest(
    string FullPath,
    string RelativePath,
    long Offset,
    int RequestedLength,
    int Budget,
    string ExpectedToken,
    bool AlignToLine,
    long WindowStart);

/// <summary>
/// 按页读取文本预览。**只有读盘与预算，没有业务判断**：
/// 路径校验在 <see cref="DaemonData"/>，切点在 <see cref="PreviewPager"/>。
/// <para>
/// 抽成独立类型是为了让它能被"真实文件探针"（<c>--preview-probe</c>）直接驱动 ——
/// 门禁验的是同一份代码，不是照着它另写一遍。
/// </para>
/// </summary>
internal static class PreviewReader
{
    /// <summary>二进制判定只看文件开头 8 KiB：整页扫 NUL 会把每个文本页都多读一遍。</summary>
    private const int SniffBytes = 8 * 1024;

    /// <summary>内容指纹只看开头 4 KiB：够发现"改了几行"，又不至于每页都哈希整个文件。</summary>
    private const int TokenHeadBytes = 4 * 1024;

    /// <summary>
    /// 起点对齐只在一个页预算内找换行：找不到就认账"这行比一页还长"，
    /// 退回字符边界原地开读。继续扫下去等于把一次跳转变成一次全文件扫描。
    /// </summary>
    private const int AlignProbeBytes = 64 * 1024;

    /// <summary>
    /// 读一页。
    /// <para>
    /// <b>窗口</b>（<see cref="PreviewReadRequest.WindowStart"/>）是这次预览的起点，<paramref name="req"/>
    /// 的 <c>Budget</c>（<c>preview.maxBytes</c>）从窗口起点往后算：窗口末端 = min(窗口起点 + 预算, 文件大小)。
    /// 这样"从第 0 字节读"与升级前完全一致，而"跳到 8 MB 处"能读到 8 MB 之后的那一段 ——
    /// 旧代码把 offset 夹到 min(预算, 大小)，跳过去只会得到空页。
    /// </para>
    /// <para>预算按**窗口**算而不是按页算，是为了让"一次预览最多占多少内存"仍然有上界：
    /// 每页都重新给预算的话，点 20 次「继续加载」就累加到 5 MB，预算名存实亡。</para>
    /// </summary>
    public static async ValueTask<PreviewPageDto> ReadPageAsync(
        PreviewReadRequest req,
        CancellationToken ct)
    {
        await using var stream = new FileStream(req.FullPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);

        var size = stream.Length;
        var mtime = File.GetLastWriteTimeUtc(req.FullPath);

        if (req.Offset < 0 || req.Offset > size)
        {
            throw new IpcFaultException("FS-4004", $"偏移 {req.Offset} 超出文件范围（0–{size}）");
        }

        var token = await FingerprintAsync(stream, size, mtime.Ticks, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(req.ExpectedToken)
            && !string.Equals(req.ExpectedToken, token, StringComparison.Ordinal))
        {
            // 拼页的前提是"两页来自同一份内容"。文件在翻页之间被改了，继续拼出来的是两份文件的缝合体。
            throw new IpcFaultException("FS-4090", "文件在两页之间被修改，请重新预览");
        }

        // 先对齐再算窗口：对齐后起点变了下游都要用新值（否则下一跳会退回半个字符）。
        var start = req.Offset;
        var startAtLineStart = true;
        if (start > 0 && start < size)
        {
            if (req.AlignToLine)
            {
                (start, startAtLineStart) = await AlignStartAsync(stream, start, size, ct).ConfigureAwait(false);
            }
            else
            {
                // 续读页也要回答"本页首字节是不是行首"，而且必须由**文件里前一个字节**来答：
                // 上一页是怎么切的、有没有对齐，这一页不该依赖客户端传什么。
                startAtLineStart = await IsAtLineStartAsync(stream, start, ct).ConfigureAwait(false);
            }
        }

        var windowStart = req.WindowStart >= 0 ? Math.Min(req.WindowStart, start) : 0;
        var windowEnd = Math.Min(windowStart + Math.Max(0, req.Budget), size);
        if (windowEnd < start)
        {
            // 窗口起点被传到了本页之后（客户端算错），按"只剩这一页"处理，而不是给负长度。
            windowEnd = Math.Min(start + Math.Max(0, req.Budget), size);
        }

        var remaining = windowEnd - start;
        var length = (int)Math.Min(remaining, PreviewPager.MaxPageBytes);
        if (req.RequestedLength > 0)
        {
            length = Math.Min(length, req.RequestedLength);
        }

        if (length <= 0)
        {
            return new PreviewPageDto(req.RelativePath, size, new DateTimeOffset(mtime, TimeSpan.Zero),
                start, size, token, string.Empty, true, false, false, null);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            stream.Seek(start, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
            var window = buffer.AsSpan(0, length);

            // 二进制只在第一页判一次（后续页沿用界面已知结论：第一页是二进制就不会有下一页）。
            var binary = req.Offset == 0
                         && window[..Math.Min(length, SniffBytes)].IndexOf((byte)0) >= 0;
            if (binary)
            {
                return new PreviewPageDto(req.RelativePath, size, new DateTimeOffset(mtime, TimeSpan.Zero),
                    start, size, token, null, true, false, true,
                    "二进制文件，不做文本预览");
            }

            var (consumed, _) = PreviewPager.Cut(window);
            var text = Encoding.UTF8.GetString(window[..consumed]);
            if (start == 0 && text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text[1..];
            }

            var next = start + consumed;
            return new PreviewPageDto(req.RelativePath, size, new DateTimeOffset(mtime, TimeSpan.Zero),
                start, next, token, text, startAtLineStart, next >= windowEnd && windowEnd < size, false, null);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>读一个字节回答"这个位置是不是行首"。比让客户端传"上一页怎么切的"更可靠。</summary>
    private static async ValueTask<bool> IsAtLineStartAsync(FileStream stream, long start, CancellationToken ct)
    {
        if (start <= 0)
        {
            return true;
        }

        var one = new byte[1];
        stream.Seek(start - 1, SeekOrigin.Begin);
        var n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
        return n == 1 && one[0] == (byte)'\n';
    }

    /// <summary>
    /// 把起点推到下一行行首。第 0 个探测字节是 <c>start-1</c>：它是换行说明起点本来就在行首，
    /// 少这一次判断就会把"跳到末尾"整体错开一行。
    /// </summary>
    private static async ValueTask<(long Start, bool AtLineStart)> AlignStartAsync(
        FileStream stream, long start, long size, CancellationToken ct)
    {
        var probe = ArrayPool<byte>.Shared.Rent(1 + AlignProbeBytes);
        try
        {
            var want = (int)Math.Min(1 + AlignProbeBytes, size - start + 1);
            stream.Seek(start - 1, SeekOrigin.Begin);

            var read = 0;
            while (read < want)
            {
                var n = await stream.ReadAsync(probe.AsMemory(read, want - read), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            if (read == 0)
            {
                return (start, true);
            }

            if (probe[0] == (byte)'\n')
            {
                return (start, true);
            }

            var skipped = PreviewPager.AlignToLineStart(probe.AsSpan(1, read - 1), alreadyAtLineStart: false);
            return skipped < 0 ? (start, false) : (start + skipped, true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(probe);
        }
    }

    /// <summary>
    /// 大小 + 修改时间 + 首块内容。三者任一变化都算"换了一份文件"。
    /// <para>
    /// 用完了把流位置拨回 0：这是"借用"调用方的流，不能把它的读位置留在 4 KiB 处 ——
    /// <see cref="PreviewLocator"/> 紧接着从当前位置往下数行，被留在末尾就等于整个文件都不存在
    /// （症状是"第 2 行定位到第 1 行"，看起来像行号算错）。
    /// </para>
    /// </summary>
    internal static async ValueTask<string> FingerprintAsync(
        FileStream stream, long size, long mtimeTicks, CancellationToken ct)
    {
        var head = new byte[TokenHeadBytes];
        var read = 0;
        stream.Seek(0, SeekOrigin.Begin);
        while (read < head.Length)
        {
            var n = await stream.ReadAsync(head.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        stream.Seek(0, SeekOrigin.Begin);
        return PreviewPager.Token(size, mtimeTicks, head.AsSpan(0, read));
    }
}
