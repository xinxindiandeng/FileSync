using System.Buffers;
using System.Text;
using FileSync.Core;
using FileSync.Ipc;

namespace FileSync.Host;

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
    /// 读一页。<paramref name="totalBudget"/> 是本次预览的总量（<c>preview.maxBytes</c>），
    /// 本页长度取 <c>min(单页上限, 总量剩余, 文件剩余, 请求长度)</c>。
    /// </summary>
    public static async ValueTask<PreviewPageDto> ReadPageAsync(
        string fullPath,
        string relativePath,
        long offset,
        int requestedLength,
        int totalBudget,
        string expectedToken,
        CancellationToken ct)
    {
        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);

        var size = stream.Length;
        var mtime = File.GetLastWriteTimeUtc(fullPath);

        if (offset < 0 || offset > size)
        {
            throw new IpcFaultException("FS-4004", $"偏移 {offset} 超出文件范围（0–{size}）");
        }

        var token = await FingerprintAsync(stream, size, mtime.Ticks, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(expectedToken) && !string.Equals(expectedToken, token, StringComparison.Ordinal))
        {
            // 拼页的前提是"两页来自同一份内容"。文件在翻页之间被改了，继续拼出来的是两份文件的缝合体。
            throw new IpcFaultException("FS-4090", "文件在两页之间被修改，请重新预览");
        }

        var total = Math.Max(0, Math.Min((long)totalBudget, size));
        var effectiveOffset = Math.Min(offset, total);
        var remaining = total - effectiveOffset;
        var length = (int)Math.Min(remaining, PreviewPager.MaxPageBytes);
        if (requestedLength > 0)
        {
            length = Math.Min(length, requestedLength);
        }

        if (length <= 0)
        {
            return new PreviewPageDto(relativePath, size, new DateTimeOffset(mtime, TimeSpan.Zero),
                effectiveOffset, total, token, string.Empty, true, total < size, false, null);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            stream.Seek(effectiveOffset, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
            var window = buffer.AsSpan(0, length);

            // 二进制只在第一页判一次（后续页沿用界面已知结论：第一页是二进制就不会有下一页）。
            var binary = effectiveOffset == 0
                         && window[..Math.Min(length, SniffBytes)].IndexOf((byte)0) >= 0;
            if (binary)
            {
                return new PreviewPageDto(relativePath, size, new DateTimeOffset(mtime, TimeSpan.Zero),
                    effectiveOffset, size, token, null, true, false, true,
                    "二进制文件，不做文本预览");
            }

            var (consumed, atLineStart) = PreviewPager.Cut(window);
            var text = Encoding.UTF8.GetString(window[..consumed]);
            if (effectiveOffset == 0 && text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text[1..];
            }

            var next = effectiveOffset + consumed;
            return new PreviewPageDto(relativePath, size, new DateTimeOffset(mtime, TimeSpan.Zero),
                effectiveOffset, next, token, text, atLineStart, next >= total && total < size, false, null);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>大小 + 修改时间 + 首块内容。三者任一变化都算"换了一份文件"。</summary>
    private static async ValueTask<string> FingerprintAsync(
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

        return PreviewPager.Token(size, mtimeTicks, head.AsSpan(0, read));
    }
}
