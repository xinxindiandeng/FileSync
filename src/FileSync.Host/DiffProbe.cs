using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FileSync.Core;
using FileSync.Ipc;

namespace FileSync.Host;

/// <summary>
/// 分段对比的真实文件探针（离线命令，只读）。
/// <para>
/// 验的不是"diff 函数返回了几块"，而是三件只能量出来的事：
/// ① 逐页翻完，所有改动块**一个不多一个不少**（<c>sent == totalHunks</c>，<c>next</c> 单调前进）；
/// ② 每个块的文本**逐行等于**源文件对应行（行号算错、块错位都会在这里露出来）；
/// ③ 每一页序列化后仍 &lt; 1 MiB（预算算得对不对，只有真序列化一次才知道）。
/// </para>
/// <para>用法：<c>fsyncd --diff-probe &lt;旧文件&gt; --new &lt;新文件&gt; [--max-bytes N] [--json]</c></para>
/// </summary>
internal static class DiffProbe
{
    public static async ValueTask<int> RunAsync(
        string oldPath, string newPath, int budget, bool json, CancellationToken ct)
    {
        if (!File.Exists(oldPath) || !File.Exists(newPath))
        {
            ConsoleOut.Error("diff-probe：两侧文件都必须存在");
            return 2;
        }

        // 上界实测：探针自己报耗时与内存，门禁据此判断"20 万行到底撑不撑得住"。
        // 时间点从读文件算起（含 I/O），diffMs 单独量 BlockDiff.Compute —— 那是零状态设计里
        // 每翻一页都要重付的那笔钱，也是文档里唯一没测过的数字。
        var allocStart = GC.GetTotalAllocatedBytes(precise: false);
        var clock = Stopwatch.StartNew();

        var oldText = await File.ReadAllTextAsync(oldPath, Encoding.UTF8, ct).ConfigureAwait(false);
        var newText = await File.ReadAllTextAsync(newPath, Encoding.UTF8, ct).ConfigureAwait(false);
        var oldLines = BlockDiff.SplitLines(oldText);
        var newLines = BlockDiff.SplitLines(newText);

        var diffClock = Stopwatch.StartNew();
        var diff = BlockDiff.Compute(oldLines, newLines, DiffLimit.Default);
        diffClock.Stop();
        if (diff is null)
        {
            ConsoleOut.Error($"diff-probe：行数超过上限（{DiffLimit.Default.MaxLines}）");
            return 2;
        }

        // 探针走的是生产路径：先切片再分页，和 DaemonData 用同一组上限。
        var blocks = DiffPager.Changed(diff.Blocks);
        var changed = DiffPager.Segments(oldLines, newLines, blocks, budget);
        var problems = new List<string>();
        var pages = 0;
        var sent = 0;
        var from = 0;
        var maxFrame = 0;
        var maxHunkBytes = 0;
        var clipped = 0;

        while (from < changed.Count)
        {
            var page = DiffPager.Page(oldLines, newLines, changed, from, int.MaxValue, budget);
            if (page.Hunks.Count == 0)
            {
                problems.Add($"第 {pages + 1} 页是空的（next={page.Next}），翻页会卡死");
                break;
            }

            foreach (var hunk in page.Hunks)
            {
                if (hunk.OldCount > DiffPager.MaxSegmentLines || hunk.NewCount > DiffPager.MaxSegmentLines)
                {
                    problems.Add($"片段超过单段行数上界：旧 {hunk.OldCount} / 新 {hunk.NewCount}"
                        + $"（上界 {DiffPager.MaxSegmentLines}）");
                }

                var partOld = Part(hunk.OldText, hunk.OldCount);
                var partNew = Part(hunk.NewText, hunk.NewCount);
                Check(partOld, oldLines, hunk.OldLine, hunk.OldCount, "旧", hunk.Clipped, problems);
                Check(partNew, newLines, hunk.NewLine, hunk.NewCount, "新", hunk.Clipped, problems);
                maxHunkBytes = Math.Max(maxHunkBytes,
                    Encoding.UTF8.GetByteCount(hunk.OldText) + Encoding.UTF8.GetByteCount(hunk.NewText));
                if (hunk.Clipped)
                {
                    clipped++;
                }
            }

            // 拿真实序列化量一次帧大小：估算"大概装得下"和"确实装得下"是两件事。
            var response = new FileHunksDto(
                "probe", null, oldLines.Length, newLines.Length, diff.ChangedLines,
                changed.Count, page.Next, page.Hunks.ToArray(), diff.GaveUp, false, null);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(response, IpcJsonContext.Relaxed.FileHunksDto);
            maxFrame = Math.Max(maxFrame, bytes.Length);
            if (bytes.Length > IpcProtocol.MaxFrameBytes)
            {
                problems.Add($"第 {pages + 1} 页序列化后 {bytes.Length:N0} B，超过帧上限 {IpcProtocol.MaxFrameBytes:N0} B");
            }

            sent += page.Hunks.Count;
            from = page.Next;
            pages++;

            if (pages > 10_000)
            {
                problems.Add("翻页没有终止（next 不前进）");
                break;
            }
        }

        if (sent != changed.Count)
        {
            problems.Add($"块数对不上：发出 {sent}，实际 {changed.Count}");
        }

        clock.Stop();
        var elapsedMs = clock.ElapsedMilliseconds;
        var diffMs = diffClock.ElapsedMilliseconds;
        var allocMb = (GC.GetTotalAllocatedBytes(precise: false) - allocStart) / (1024 * 1024);
        var peakMb = Process.GetCurrentProcess().PeakWorkingSet64 / (1024 * 1024);

        var ok = problems.Count == 0;
        if (json)
        {
            var sb = new StringBuilder();
            sb.Append('{')
                .Append("\"ok\":").Append(ok ? "true" : "false")
                .Append(",\"oldLines\":").Append(BlockDiff.LineCount(oldLines))
                .Append(",\"newLines\":").Append(BlockDiff.LineCount(newLines))
                .Append(",\"changedLines\":").Append(diff.ChangedLines)
                .Append(",\"blocks\":").Append(blocks.Count)
                .Append(",\"totalHunks\":").Append(changed.Count)
                .Append(",\"sent\":").Append(sent)
                .Append(",\"pages\":").Append(pages)
                .Append(",\"budget\":").Append(budget)
                .Append(",\"maxFrame\":").Append(maxFrame)
                .Append(",\"maxHunkBytes\":").Append(maxHunkBytes)
                .Append(",\"clipped\":").Append(clipped)
                .Append(",\"elapsedMs\":").Append(elapsedMs)
                .Append(",\"diffMs\":").Append(diffMs)
                .Append(",\"allocMB\":").Append(allocMb)
                .Append(",\"peakMB\":").Append(peakMb)
                .Append(",\"gaveUp\":").Append(diff.GaveUp ? "true" : "false")
                .Append('}');
            ConsoleOut.Line(sb.ToString());
        }
        else
        {
            ConsoleOut.Line($"改 {blocks.Count} 处 → {changed.Count} 段 / {diff.ChangedLines} 行；{pages} 页，"
                + $"最大帧 {maxFrame:N0} B，最大块 {maxHunkBytes:N0} B；"
                + $"耗时 {elapsedMs} ms（diff {diffMs} ms），分配 {allocMb} MB，峰值 {peakMb} MB"
                + (diff.GaveUp ? "（有段落退化成整段替换）" : string.Empty));
        }

        // 一块错位会连累后面所有块，几百条同类明细只会把门禁输出淹掉：给前 10 条就够定位了。
        var shown = 0;
        foreach (var problem in problems)
        {
            if (shown++ == 10)
            {
                ConsoleOut.Error($"  FAIL  …另有 {problems.Count - 10} 条同类问题（首条已足够定位）");
                break;
            }

            ConsoleOut.Error($"  FAIL  {problem}");
        }

        return ok ? 0 : 1;

        static string[] Part(string text, int count) => count <= 0 ? [] : text.Split('\n');

        /// <summary>
        /// 块的每一行都必须等于源文件里对应的那一行 —— 行号整体错位、块错切都在这里失败。
        /// 截断块只保证"给了的行都对"，行数少于声明可以；没截断就必须一行不差。
        /// </summary>
        static void Check(
            string[] part, string[] source, int firstLine, int declared, string side,
            bool isClipped, List<string> problems)
        {
            if (!isClipped && part.Length != declared)
            {
                problems.Add($"{side}侧块行数不符：声明 {declared}，实际 {part.Length}（第 {firstLine} 行起）");
                return;
            }

            if (isClipped && part.Length > declared)
            {
                problems.Add($"{side}侧截断块比声明的还多行：{part.Length} > {declared}");
                return;
            }

            var start = firstLine - 1;
            if (start < 0 || start + part.Length > source.Length)
            {
                problems.Add($"{side}侧块越界：从第 {firstLine} 行起 {part.Length} 行，文件只有 {source.Length} 行");
                return;
            }

            for (var i = 0; i < part.Length; i++)
            {
                if (!string.Equals(part[i], source[start + i], StringComparison.Ordinal))
                {
                    problems.Add($"{side}侧第 {firstLine + i} 行对不上");
                    return;
                }
            }
        }
    }
}
