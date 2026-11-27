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
        var (oldText, oldClipped) = TakeLines(oldLines, block.OldStart, block.OldCount, half);
        var (newText, newClipped) = TakeLines(newLines, block.NewStart, block.NewCount, half);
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
