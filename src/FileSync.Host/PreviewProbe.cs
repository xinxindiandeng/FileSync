using System.Text;
using System.Text.Json;
using FileSync.Core;
using FileSync.Ipc;

namespace FileSync.Host;

/// <summary>预览探针的入参。定位二选一：<see cref="Line"/> &gt; 0 走按行定位，<see cref="At"/> ≥ 0 直接给字节位置。</summary>
internal readonly record struct PreviewProbeRequest(
    string Path,
    int MaxBytes,
    long Line,
    long At,
    bool Mutate);

/// <summary>
/// 分页预览的真实文件探针（<c>--preview-probe &lt;文件&gt;</c>）。
/// <para>
/// 门禁 <c>check-preview.sh</c> 用它验证几件在单元测试里验不出来的事：
/// ① 真实 9 MiB 文件逐页读完，<b>消费字节数恰好等于本段应有的字节数</b>（拼得回去）；
/// ② 每一页单独序列化成信封后仍 &lt; 1 MiB（帧预算不是算出来的，是量出来的）；
/// ③ 两页之间改文件 → 第二页必须被判"内容已变"（<c>FS-4090</c>），而不是把两份内容缝在一起；
/// ④ 按行定位得到的偏移与该行真实起始字节一致，且首页落在行首（<c>--line</c> / <c>--at</c>）。
/// </para>
/// 走的是 <see cref="PreviewReader"/> / <see cref="PreviewLocator"/> 本身，不是照着它另写一份逻辑。
/// </summary>
internal static class PreviewProbe
{
    public static async Task<int> RunAsync(PreviewProbeRequest request, bool json, CancellationToken ct)
    {
        var full = Path.GetFullPath(request.Path);
        if (!File.Exists(full))
        {
            ConsoleOut.Error($"找不到文件：{request.Path}");
            return 2;
        }

        var maxBytes = request.MaxBytes < PreviewSection.MinBytes
            ? PreviewSection.DefaultBytes
            : request.MaxBytes;

        var seekLine = 0L;
        var seekExact = false;
        var offset = 0L;
        var token = string.Empty;
        var located = request.Line > 0 || request.At >= 0;

        var windowStart = offset;
        var firstOffset = offset;
        var pages = 0;
        var bytes = 0L;
        var maxFrame = 0;
        var brokenLines = 0;
        var faults = 0;
        var stale = false;
        var truncated = false;
        var firstAtLineStart = true;

        try
        {
            // 定位放在同一个 try 里：定位失败（FS-4091 超扫描上界 / FS-4004 越界）与分页失败
            // 对这个探针是同一件事 —— 都没拿到内容，都要 exit 1。分成两个错误分支只会让
            // "没定位到"被记成"分页失败"，诊断指向错误的位置。
            if (request.Line > 0)
            {
                var seek = await PreviewLocator
                    .SeekAsync(full, "probe", request.Line, ct)
                    .ConfigureAwait(false);
                offset = seek.Offset;
                seekLine = seek.Line;
                seekExact = seek.Exact;
                token = seek.Token;
            }
            else if (request.At >= 0)
            {
                offset = request.At;
            }

            windowStart = offset;
            firstOffset = offset;
            while (true)
            {
                PreviewPageDto page;
                try
                {
                    page = await PreviewReader
                        .ReadPageAsync(
                            new PreviewReadRequest(
                                full, "probe", offset, 0, maxBytes, token,
                                AlignToLine: pages == 0 && offset > 0,
                                WindowStart: windowStart),
                            ct)
                        .ConfigureAwait(false);
                }
                catch (IpcFaultException ex) when (ex.Code == "FS-4090")
                {
                    stale = true;
                    break;
                }

                if (pages == 0)
                {
                    firstOffset = page.Offset; // 对齐后的真实起点
                    firstAtLineStart = page.AtLineStart;
                }

                // 严格解码：任何半个字符都会在这里抛，而不是变成 U+FFFD 混过去。
                if (page.Text is not null)
                {
                    _ = new UTF8Encoding(false, true).GetByteCount(page.Text);
                }

                token = page.Token;
                maxFrame = Math.Max(maxFrame, FrameSize(page));
                pages++;
                if (page.Offset > windowStart && !page.AtLineStart)
                {
                    brokenLines++;
                }

                if (page.Next <= page.Offset && page.Offset < page.Size)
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

                if (request.Mutate && !located && pages == 1)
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
            ConsoleOut.Error($"预览失败：{ex.Code} {ex.Message}");
        }

        var size = new FileInfo(full).Length;

        // 本段应有的字节数：从真实起点算到窗口末端（= min(起点 + 预算, 文件大小)）。
        // 定位后 windowStart == firstOffset，与"从 0 开始"是同一个公式，不需要分支。
        var expected = Math.Max(0, Math.Min(firstOffset + (long)maxBytes, size) - firstOffset);
        var ok = faults == 0 && (request.Mutate && !located ? stale : bytes == expected)
                 && maxFrame < IpcProtocol.MaxFrameBytes;

        if (json)
        {
            // 手写而不是匿名类型序列化：Host 走 NativeAOT，反射式序列化会触发 IL2026/IL3050。
            // 这里全是不需要转义的 ASCII 数字与布尔。
            ConsoleOut.Line(
                $"{{\"ok\":{(ok ? "true" : "false")},\"size\":{size},\"pages\":{pages},\"bytes\":{bytes},"
                + $"\"expected\":{expected},\"offset\":{firstOffset},"
                + $"\"atLineStart\":{(firstAtLineStart ? "true" : "false")},"
                + $"\"maxFrame\":{maxFrame},\"brokenLines\":{brokenLines},"
                + $"\"seekLine\":{seekLine},\"seekExact\":{(seekExact ? "true" : "false")},"
                + $"\"truncated\":{(truncated ? "true" : "false")},\"stale\":{(stale ? "true" : "false")}}}");
        }
        else
        {
            ConsoleOut.Line(
                $"pages={pages} bytes={bytes}/{expected} offset={firstOffset} maxFrame={maxFrame} "
                + $"truncated={truncated} stale={stale} ok={ok}");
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
