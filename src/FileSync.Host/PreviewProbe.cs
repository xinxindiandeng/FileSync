using System.Text;
using System.Text.Json;
using FileSync.Core;
using FileSync.Ipc;

namespace FileSync.Host;

/// <summary>
/// 分页预览的真实文件探针（<c>--preview-probe &lt;文件&gt;</c>）。
/// <para>
/// 门禁 <c>check-preview.sh</c> 用它验证三件在单元测试里验不出来的事：
/// ① 真实 8 MiB 文件逐页读完，<b>消费字节数恰好等于文件大小</b>（拼得回去）；
/// ② 每一页单独序列化成信封后仍 &lt; 1 MiB（帧预算不是算出来的，是量出来的）；
/// ③ 两页之间改文件 → 第二页必须被判"内容已变"（<c>FS-4090</c>），而不是把两份内容缝在一起。
/// </para>
/// 走的是 <see cref="PreviewReader"/> 本身，不是照着它另写一份逻辑。
/// </summary>
internal static class PreviewProbe
{
    public static async Task<int> RunAsync(
        string path,
        int maxBytes,
        bool mutate,
        bool json,
        CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            ConsoleOut.Error($"找不到文件：{path}");
            return 2;
        }

        if (maxBytes < PreviewSection.MinBytes)
        {
            maxBytes = PreviewSection.DefaultBytes;
        }

        var offset = 0L;
        var pages = 0;
        var bytes = 0L;
        var maxFrame = 0;
        var brokenLines = 0;
        var faults = 0;
        var stale = false;
        var truncated = false;
        var token = string.Empty;

        try
        {
            while (true)
            {
                PreviewPageDto page;
                try
                {
                    page = await PreviewReader
                        .ReadPageAsync(full, "probe", offset, 0, maxBytes, token, ct)
                        .ConfigureAwait(false);
                }
                catch (IpcFaultException ex) when (ex.Code == "FS-4090")
                {
                    stale = true;
                    break;
                }

                // 严格解码：任何半个字符都会在这里抛，而不是变成 U+FFFD 混过去。
                if (page.Text is not null)
                {
                    _ = new UTF8Encoding(false, true).GetByteCount(page.Text);
                }

                token = page.Token;
                maxFrame = Math.Max(maxFrame, FrameSize(page));
                pages++;
                if (page.Offset > 0 && !page.AtLineStart)
                {
                    brokenLines++;
                }

                if (page.Next <= page.Offset)
                {
                    // 不前进就是死循环。这一步必须显式判死，否则门禁会挂到超时。
                    ConsoleOut.Error($"分页没有前进：offset={page.Offset} next={page.Next}");
                    return 1;
                }

                bytes += page.Next - page.Offset;
                offset = page.Next;
                truncated |= page.Truncated;

                if (offset >= page.Size || page.Truncated || page.Binary)
                {
                    break;
                }

                if (mutate && pages == 1)
                {
                    // 模拟"用户翻页时文件被同步任务覆盖"：改大小 + 改内容。
                    await File.AppendAllTextAsync(full, "tampered-by-probe\n", ct).ConfigureAwait(false);
                }

                if (pages > 10_000)
                {
                    ConsoleOut.Error("页数超过 10000，疑似切点没有前进");
                    return 1;
                }
            }
        }
        catch (IpcFaultException ex)
        {
            faults++;
            ConsoleOut.Error($"分页失败：{ex.Code} {ex.Message}");
        }

        var size = new FileInfo(full).Length;

        // 命中总量上限时"读到的字节数"本来就不等于文件大小 —— 那是配置说了算，不是缺陷。
        var expected = truncated ? Math.Min(maxBytes, size) : size;
        var ok = faults == 0 && (mutate ? stale : bytes == expected) && maxFrame < IpcProtocol.MaxFrameBytes;

        if (json)
        {
            // 手写而不是匿名类型序列化：Host 走 NativeAOT，反射式序列化会触发 IL2026/IL3050。
            // 这里全是不需要转义的 ASCII 数字与布尔。
            ConsoleOut.Line(
                $"{{\"ok\":{(ok ? "true" : "false")},\"size\":{size},\"pages\":{pages},\"bytes\":{bytes},"
                + $"\"maxFrame\":{maxFrame},\"brokenLines\":{brokenLines},"
                + $"\"truncated\":{(truncated ? "true" : "false")},\"stale\":{(stale ? "true" : "false")}}}");
        }
        else
        {
            ConsoleOut.Line($"pages={pages} bytes={bytes}/{size} maxFrame={maxFrame} truncated={truncated} stale={stale} ok={ok}");
        }

        return ok ? 0 : 1;
    }

    /// <summary>量出"这一页真的发出去会占多少字节"：走与生产相同的序列化路径。</summary>
    private static int FrameSize(PreviewPageDto page)
    {
        var envelope = Envelope.Reply(1, NdjsonCodec.ToElement(page, IpcJsonContext.Relaxed.PreviewPageDto));
        return JsonSerializer.SerializeToUtf8Bytes(envelope, IpcJsonContext.Relaxed.Envelope).Length;
    }
}
