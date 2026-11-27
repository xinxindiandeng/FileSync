using System.Buffers;
using FileSync.Ipc;

namespace FileSync.Host;

/// <summary>
/// 按行号定位：把"第 N 行"翻成字节偏移，剩下的交给 <see cref="PreviewReader"/>。
/// <para>
/// <b>零状态</b>：不建行索引、不缓存上次结果。行索引要落在磁盘（几百万行 = 几十 MB）
/// 或者内存（每个打开的文件一份），两种情况都比"顺序扫一遍"更糟 ——
/// 扫 9 MiB 是几十毫秒，而维护索引要在文件每次变化时失效，正确性成本远高于收益。
/// </para>
/// <para>
/// <b>诚实上界</b>：扫描最多 <see cref="MaxScanBytes"/>。超了报 FS-4091，而不是偷偷扫 4 GiB
/// 让界面看起来卡死。大文件仍可用"跳到末尾"（那是 O(1) 的字节偏移，不需要数行）。
/// </para>
/// </summary>
internal static class PreviewLocator
{
    /// <summary>一次定位最多扫 512 MiB。顺序读 512 MiB 在 SSD 上约 1 秒，已是界面能接受的上限。</summary>
    private const long MaxScanBytes = 512L * 1024 * 1024;

    private const int Chunk = 64 * 1024;

    public static async ValueTask<PreviewSeekDto> SeekAsync(
        string fullPath,
        string relativePath,
        long line,
        CancellationToken ct)
    {
        var target = Math.Max(1, line);

        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);

        var size = stream.Length;
        var mtime = File.GetLastWriteTimeUtc(fullPath);
        var token = await PreviewReader
            .FingerprintAsync(stream, size, mtime.Ticks, ct)
            .ConfigureAwait(false);

        if (size == 0 || target == 1)
        {
            return new PreviewSeekDto(relativePath, size, 0, 1, size > 0 || target == 1, token);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(Chunk);
        try
        {
            long pos = 0;            // 当前块在文件里的起点
            long lineNo = 1;         // 当前块起点所在行（1 基）
            long lastStart = 0;      // 当前行（最后一次换行之后）的起点
            long contentStart = 0;   // 最后一个**已结束**行的起点
            long scanned = 0;

            while (true)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(0, Chunk), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                var span = buffer.AsSpan(0, n);
                var idx = 0;
                while (idx < n)
                {
                    var nl = span[idx..].IndexOf((byte)'\n');
                    if (nl < 0)
                    {
                        break;
                    }

                    lineNo++;
                    var start = pos + idx + nl + 1;
                    if (lineNo == target)
                    {
                        return new PreviewSeekDto(relativePath, size, start, lineNo, true, token);
                    }

                    // 刚遇到换行 = 上一行到此结束，它的起点就是上一轮的 lastStart。
                    contentStart = lastStart;
                    lastStart = start;
                    idx += nl + 1;
                }

                pos += n;
                scanned += n;

                if (scanned >= MaxScanBytes && pos < size)
                {
                    throw new IpcFaultException("FS-4091",
                        $"文件超过 {MaxScanBytes / (1024 * 1024)} MiB，按行定位需完整扫描；请改用字节位置或跳到末尾");
                }
            }

            // 行数不够：回到最后一行，并把实际总行数带回去让界面说清。
            // 文件以换行结尾时 lastStart == size 是"末尾空段"，不能当成最后一行 ——
            // 否则用户会跳到一片空白，而文件明明有 20001 行内容。
            var hasTail = lastStart < size;
            return new PreviewSeekDto(
                relativePath,
                size,
                hasTail ? lastStart : contentStart,
                Math.Max(1, hasTail ? lineNo : lineNo - 1),
                false,
                token);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
