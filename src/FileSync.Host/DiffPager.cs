using System.Text;
using FileSync.Core;
using FileSync.Ipc;

namespace FileSync.Host;

/// <summary>一次分页的结果：这一页的改动块、下一次该从哪开始、以及这页的文本字节数。</summary>
internal readonly record struct DiffPage(IReadOnlyList<DiffHunkDto> Hunks, int Next, int Bytes);

/// <summary>
/// 把"全部改动块"切成按字节预算的一页页。
/// <para>
/// 独立成类型是为了让真实文件探针（<c>--diff-probe</c>）能直接驱动它 ——
/// 门禁要验的是"一次响应装得进一个帧"，而这件事只有把文本真的拼出来、序列化一次才量得准。
/// 如果这段逻辑留在 <see cref="DaemonData"/> 里，探针就只能照着它另写一遍，验的成了副本。
/// </para>
/// </summary>
internal static class DiffPager
{
    /// <summary>
    /// 一个片段单侧最多多少行（**上限**，不是固定值）。真正切多细由预算推：见 <see cref="Segments"/>。
    /// </summary>
    public const int MaxSegmentLines = 2000;

    /// <summary>
    /// 一个片段至少多少行。防止"预算极小 + 单行极长"把一块切成上百段 ——
    /// 那时候段数已经失去参考意义，宁可让 <see cref="Page"/> 的截断兜底。
    /// </summary>
    public const int MinSegmentLines = 32;

    /// <summary>只挑出改动块。相同的块不发给界面：它不占预算，也不显示。</summary>
    public static List<DiffBlock> Changed(IReadOnlyList<DiffBlock> blocks)
    {
        var list = new List<DiffBlock>();
        foreach (var block in blocks)
        {
            if (block.Kind == DiffBlockKind.Changed)
            {
                list.Add(block);
            }
        }

        return list;
    }

    /// <summary>
    /// 把改动块按**预算**切成连续片段，让每一段自己就能装进一帧。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 为什么必须切：整段重写（重新生成的文件、<c>gave_up</c> 的碎片段）会产出几万行的单块。
    /// 不切的话 <see cref="Page"/> 只能"给前面一部分 + <c>clipped</c>"——内容看不全，
    /// 而且块头只出现一次，读者滚到第 1 万行时没有行号参照。
    /// </para>
    /// <para>
    /// 段大小不能写死：写 2000 行的话，默认 256 KiB 预算是够的（2000 × 2 × 约 53 B ≈ 212 KB），
    /// 但用户把 <c>preview.maxBytes</c> 调到 64 KiB 之后每段又开始被截断 —— 等于白切。
    /// 所以按「这一块每行平均占多少字节」反推：<c>maxLines = budget / 每行字节</c>，
    /// 再夹在 [<see cref="MinSegmentLines"/>, <see cref="MaxSegmentLines"/>] 之间。
    /// 同一个块、同一份预算算出来的段边界是确定的，翻页不会漂移。
    /// </para>
    /// <para>
    /// 切出来的片段在协议上就是普通 hunk：行号连续、内容不重不漏，客户端不需要知道它是切出来的。
    /// 代价是 <see cref="FileHunksDto.TotalHunks"/> 的语义从「改动处数」变成「片段数」——
    /// 一处大改动会显示成多段，界面文案跟着改成「段」。
    /// </para>
    /// <para>
    /// 按比例切（<c>count * k / pieces</c>）而不是"每段固定行数"：后者在两侧行数不等时
    /// （旧 1 行 → 新 5000 行）会把旧行全塞进第一段、后面全是纯新增，行号对得上但语义更难读。
    /// </para>
    /// </remarks>
    public static List<DiffBlock> Segments(
        string[] oldLines,
        string[] newLines,
        IReadOnlyList<DiffBlock> changed,
        int budget)
    {
        var list = new List<DiffBlock>(changed.Count);
        foreach (var block in changed)
        {
            var rows = Math.Max(block.OldCount, block.NewCount);
            var pieces = 1;
            if (rows > 0)
            {
                var bytes = Encoding.UTF8.GetByteCount(JoinLines(oldLines, block.OldStart, block.OldCount))
                    + Encoding.UTF8.GetByteCount(JoinLines(newLines, block.NewStart, block.NewCount));
                // 向上取整：这里若向下取整，每行平均会少算 1 B，段就被算大 1~2 行，
                // 于是"刚好装下"变成"刚好超 30 字节"—— 整块退回截断，切了等于白切。
                var perRow = Math.Max(1, (bytes + rows - 1) / rows);
                var maxLines = Math.Clamp(budget / perRow, MinSegmentLines, MaxSegmentLines);
                pieces = Math.Clamp((rows + maxLines - 1) / maxLines, 1, rows);
            }

            if (pieces == 1)
            {
                list.Add(block);
                continue;
            }

            for (var k = 0; k < pieces; k++)
            {
                // 各段加起来精确等于原块行数：上界用 (k+1)/pieces 的整数除法，不用累加余数。
                var oldFrom = block.OldCount * k / pieces;
                var oldTo = block.OldCount * (k + 1) / pieces;
                var newFrom = block.NewCount * k / pieces;
                var newTo = block.NewCount * (k + 1) / pieces;
                list.Add(new DiffBlock(
                    DiffBlockKind.Changed,
                    block.OldStart + oldFrom, oldTo - oldFrom,
                    block.NewStart + newFrom, newTo - newFrom));
            }
        }

        return list;
    }

    /// <summary>
    /// 从 <paramref name="from"/> 起取改动块，直到字节数触到 <paramref name="budget"/> 或取满 <paramref name="want"/>。
    /// </summary>
    /// <remarks>
    /// <b>单块超预算时也要给一块</b>（按行截断 + <see cref="DiffHunkDto.Clipped"/>）：
    /// 否则 <c>next</c> 永远不前进，界面点「下一处」会停在原地，看起来像卡死。
    /// </remarks>
    public static DiffPage Page(
        string[] oldLines,
        string[] newLines,
        IReadOnlyList<DiffBlock> changed,
        int from,
        int want,
        int budget)
    {
        var start = Math.Clamp(from, 0, changed.Count);
        var limit = want > 0 ? want : int.MaxValue;
        var hunks = new List<DiffHunkDto>();
        var used = 0;
        var next = start;

        while (next < changed.Count && hunks.Count < limit)
        {
            var block = changed[next];
            var oldText = JoinLines(oldLines, block.OldStart, block.OldCount);
            var newText = JoinLines(newLines, block.NewStart, block.NewCount);
            var cost = Encoding.UTF8.GetByteCount(oldText) + Encoding.UTF8.GetByteCount(newText);

            var clipped = false;
            if (used + cost > budget)
            {
                if (hunks.Count > 0)
                {
                    break;
                }

                (oldText, newText, clipped) = Clip(oldLines, newLines, block, budget);
                cost = Encoding.UTF8.GetByteCount(oldText) + Encoding.UTF8.GetByteCount(newText);
            }

            hunks.Add(new DiffHunkDto(
                block.OldStart + 1, block.OldCount, block.NewStart + 1, block.NewCount,
                oldText, newText, clipped));
            used += cost;
            next++;
        }

        return new DiffPage(hunks, next, used);
    }

    private static string JoinLines(string[] lines, int start, int count)
    {
        if (count <= 0)
        {
            return string.Empty;
        }

        if (count == 1)
        {
            return lines[start];
        }

        var sb = new StringBuilder(count * 32);
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append(lines[start + i]);
        }

        return sb.ToString();
    }

    private static (string Old, string New, bool Clipped) Clip(
        string[] oldLines, string[] newLines, DiffBlock block, int budget)
    {
        var half = Math.Max(2 * 1024, budget / 2);

        // 预算按两侧实际内容分：纯新增/纯删除把**全部**预算给有内容的那侧。
        // 固定对半分会让「旧 0 行 → 新 5000 行」只拿到半份预算，页数白翻一倍，
        // 而且刚好卡在边界上时立刻退回截断。
        var oldBudget = block.NewCount == 0 ? budget : half;
        var newBudget = block.OldCount == 0 ? budget : half;
        var (oldText, oldClipped) = TakeLines(oldLines, block.OldStart, block.OldCount, oldBudget);
        var (newText, newClipped) = TakeLines(newLines, block.NewStart, block.NewCount, newBudget);
        return (oldText, newText, oldClipped || newClipped);
    }

    /// <summary>按行取，凑到 <paramref name="maxBytes"/> 附近为止。**第一行永远给**：给空块比给一行更没用。</summary>
    private static (string Text, bool Clipped) TakeLines(string[] lines, int start, int count, int maxBytes)
    {
        if (count <= 0)
        {
            return (string.Empty, false);
        }

        var sb = new StringBuilder(Math.Min(maxBytes, count * 32));
        var bytes = 0;
        for (var i = 0; i < count; i++)
        {
            var line = lines[start + i];
            var cost = Encoding.UTF8.GetByteCount(line) + 1;
            if (i > 0 && bytes + cost > maxBytes)
            {
                return (sb.ToString(), true);
            }

            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append(line);
            bytes += cost;
        }

        return (sb.ToString(), false);
    }
}
