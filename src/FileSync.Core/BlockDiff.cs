namespace FileSync.Core;

/// <summary>差异块的种类。Same 块也输出，界面才能知道"这段没改"，也才能算改动处的位置。</summary>
public enum DiffBlockKind
{
    Same,
    Changed,
}

/// <summary>
/// 一个差异块。<c>OldStart</c>/<c>NewStart</c> 是 0 基行下标，<c>*Count</c> 是行数；
/// Changed 块两侧行数通常不等（旧 3 行换成新 5 行），Same 块两侧必定相等。
/// </summary>
public readonly record struct DiffBlock(DiffBlockKind Kind, int OldStart, int OldCount, int NewStart, int NewCount);

/// <summary>算差异的规模上限。<b>全部是行数，不是字节数</b>：算法按行工作，按行设界才对得上代价。</summary>
/// <param name="MaxLines">两侧任一侧超过就不算（返回 <c>null</c>），由调用方如实说明"太大了"。</param>
/// <param name="DpMax">递归到"没有唯一行可作锚点"的段，段内行数不超过它才退化成 LCS 表。</param>
/// <param name="MaxDepth">递归深度上界。防止构造出的输入把递归拖成栈溢出。</param>
public readonly record struct DiffLimit(int MaxLines, int DpMax, int MaxDepth)
{
    /// <summary>默认值：20 万行 / 1500 行 DP / 深度 12。</summary>
    /// <remarks>
    /// 20 万行 ≈ 12 MB 的日志，行数组常驻约 15 MB —— 与 <c>preview.maxBytes</c> 上界（16 MiB）同量级。
    /// DP 上限 1500 是因为表是 <c>int[n+1, m+1]</c>：1500² × 4 ≈ 9 MB，再大就为了一段"全是重复行"的
    /// 碎片把内存吃掉一半。
    /// </remarks>
    public static DiffLimit Default => new(200_000, 1500, 12);
}

/// <summary>
/// 行级差异（patience 版）。与 <c>Ui.Core.Diffs.LineDiff</c> 的 O(n·m) LCS 表不同，
/// 这里要跑在服务端、要面对十几 MB 的文件，所以换成"唯一行做锚点 + 小段退 DP"。
/// <para>
/// <b>为什么不是朴素 LCS</b>：10 万行 × 10 万行的表是 400 亿格，直接不可行。而日志这类文件的
/// 绝大多数行（带时间戳、带行号前缀）在文件内是唯一的 —— 拿它们当锚点，一次 LIS 就能把两个文件
/// 切成几十个小段，每段各自几十行，DP 的代价可以忽略。
/// </para>
/// <para>
/// <b>为什么不是 Myers</b>：Myers 的回溯要存 O(D²) 的 trace，改动密集时内存反而比 LCS 更糟；
/// 而且要自己写线性空间的 bisect 版本才安全。patience 的代价是"结果不是最小编辑脚本"——
/// 对看差异的人来说，锚点对齐比"少两行标记"有用的多。
/// </para>
/// </summary>
public static class BlockDiff
{
    /// <summary>
    /// 计算两侧的行级差异。任一侧行数超过 <see cref="DiffLimit.MaxLines"/> 返回 <c>null</c>；
    /// 返回值里的 <see cref="DiffResult.GaveUp"/> 为真表示"某一段太碎/太深，整体标成了 Changed"，
    /// 结论仍然可用，但**不是最小差异** —— 调用方必须如实转述，不能当精确结果用。
    /// </summary>
    public static DiffResult? Compute(
        ReadOnlySpan<string> oldLines,
        ReadOnlySpan<string> newLines,
        DiffLimit limit)
    {
        if (LineCount(oldLines) > limit.MaxLines || LineCount(newLines) > limit.MaxLines)
        {
            return null;
        }

        var oldArray = oldLines.ToArray();
        var newArray = newLines.ToArray();
        var blocks = new List<DiffBlock>();
        var state = new State(oldArray, newArray, blocks, limit);
        state.Range(0, oldArray.Length, 0, newArray.Length, 0);
        return new DiffResult(blocks, oldArray.Length, newArray.Length, state.GaveUp);
    }

    /// <summary>把文本切成行。CRLF/CR 统一成 LF 之后再切，行内不保留 <c>\r</c>。</summary>
    public static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    /// <summary>
    /// 真实行数：以换行结尾的文本经 <c>Split('\n')</c> 会在末尾多出一个空串，它不是一行。
    /// 上界必须按真实行数判 —— 否则"20 万行且以换行结尾"（日志的常态）会被当成 200,001 行拒掉，
    /// 而文档承诺的上界正好是 20 万行。
    /// </summary>
    public static int LineCount(ReadOnlySpan<string> lines) =>
        lines.Length > 0 && lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;

    private sealed class State(string[] a, string[] b, List<DiffBlock> blocks, DiffLimit limit)
    {
        public bool GaveUp { get; private set; }

        /// <summary>
        /// 处理 [aLo,aHi) 与 [bLo,bHi)。
        /// <para>
        /// 顺序必须是"剥前缀 → 剥后缀 → 处理中段 → 补后缀"：后缀的相同行要排在改动块**之后**，
        /// 先 emit 就会把它们错放到改动前面（界面上表现为"改动块跑到文件末尾去了"）。
        /// </para>
        /// </summary>
        public void Range(int aLo, int aHi, int bLo, int bHi, int depth)
        {
            var aBegin = aLo;
            var bBegin = bLo;
            while (aLo < aHi && bLo < bHi && Equal(a[aLo], b[bLo]))
            {
                aLo++;
                bLo++;
            }

            AppendSame(aBegin, bBegin, aLo - aBegin);

            var aTail = aHi;
            var bTail = bHi;
            while (aHi > aLo && bHi > bLo && Equal(a[aHi - 1], b[bHi - 1]))
            {
                aHi--;
                bHi--;
            }

            var suffix = aTail - aHi;
            var aCount = aHi - aLo;
            var bCount = bHi - bLo;

            if (aCount == 0)
            {
                AppendChanged(aLo, 0, bLo, bCount);
            }
            else if (bCount == 0)
            {
                AppendChanged(aLo, aCount, bLo, 0);
            }
            else if (depth >= limit.MaxDepth)
            {
                GaveUp = true;
                AppendChanged(aLo, aCount, bLo, bCount);
            }
            else
            {
                var anchors = UniqueAnchors(aLo, aHi, bLo, bHi);
                if (anchors.Count == 0)
                {
                    if (aCount <= limit.DpMax && bCount <= limit.DpMax)
                    {
                        Dp(aLo, aHi, bLo, bHi);
                    }
                    else
                    {
                        // 中段又长、又没有一行是唯一的（整份重写、或全是重复行）：
                        // 如实标成"整段换了"，而不是编一个假的逐行对应关系。
                        GaveUp = true;
                        AppendChanged(aLo, aCount, bLo, bCount);
                    }
                }
                else
                {
                    var pa = aLo;
                    var pb = bLo;
                    foreach (var (ai, bi) in anchors)
                    {
                        Range(pa, ai, pb, bi, depth + 1);
                        AppendSame(ai, bi, 1);
                        pa = ai + 1;
                        pb = bi + 1;
                    }

                    Range(pa, aHi, pb, bHi, depth + 1);
                }
            }

            AppendSame(aHi, bHi, suffix);
        }

        /// <summary>
        /// 找两侧都只出现一次的相同行，按"在旧侧的顺序"求最长递增子序列。
        /// <para>
        /// 候选天然按新侧下标升序，所以对新侧下标求 LIS 不需要额外排序；反过来求的话要按旧侧
        /// 排序再对新侧求 LIS，两版结果一样，但会让候选顺序与遍历顺序脱节，回溯更容易写错。
        /// </para>
        /// </summary>
        private List<(int A, int B)> UniqueAnchors(int aLo, int aHi, int bLo, int bHi)
        {
            var countA = new Dictionary<string, int>(aHi - aLo, StringComparer.Ordinal);
            var indexA = new Dictionary<string, int>(aHi - aLo, StringComparer.Ordinal);
            for (var i = aLo; i < aHi; i++)
            {
                var line = a[i];
                if (countA.TryGetValue(line, out var c))
                {
                    countA[line] = c + 1;
                }
                else
                {
                    countA[line] = 1;
                    indexA[line] = i;
                }
            }

            var countB = new Dictionary<string, int>(bHi - bLo, StringComparer.Ordinal);
            for (var j = bLo; j < bHi; j++)
            {
                var line = b[j];
                countB[line] = countB.TryGetValue(line, out var c) ? c + 1 : 1;
            }

            var candA = new List<int>();
            var candB = new List<int>();
            for (var j = bLo; j < bHi; j++)
            {
                var line = b[j];
                if (countB[line] == 1 && countA.TryGetValue(line, out var ca) && ca == 1)
                {
                    candA.Add(indexA[line]);
                    candB.Add(j);
                }
            }

            var k = candA.Count;
            if (k == 0)
            {
                return [];
            }

            // 严格递增 LIS：tails[len] 存"长度为 len+1 的递增子序列的最小结尾"。
            var tails = new int[k];
            var tailsAt = new int[k];
            var prev = new int[k];
            var len = 0;
            for (var i = 0; i < k; i++)
            {
                var v = candA[i];
                int lo = 0, hi = len;
                while (lo < hi)
                {
                    var mid = (lo + hi) >> 1;
                    if (tails[mid] < v)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }

                prev[i] = lo > 0 ? tailsAt[lo - 1] : -1;
                tails[lo] = v;
                tailsAt[lo] = i;
                if (lo == len)
                {
                    len++;
                }
            }

            var anchors = new List<(int, int)>(len);
            for (var p = tailsAt[len - 1]; p >= 0; p = prev[p])
            {
                anchors.Add((candA[p], candB[p]));
            }

            anchors.Reverse();
            return anchors;
        }

        /// <summary>小段退化成 LCS 表。段内行数由调用方保证不超过 <see cref="DiffLimit.DpMax"/>。</summary>
        private void Dp(int aLo, int aHi, int bLo, int bHi)
        {
            var n = aHi - aLo;
            var m = bHi - bLo;
            var dp = new int[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
            {
                for (var j = m - 1; j >= 0; j--)
                {
                    dp[i, j] = Equal(a[aLo + i], b[bLo + j])
                        ? dp[i + 1, j + 1] + 1
                        : Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }

            // pending 记"连续被删/被加"的起点：LCS 回溯产出的是 Removed/Added 交错的单行，
            // 相邻的必须并成一个 Changed 块，否则界面会看到"删一行、加一行"交替上百次。
            int x = 0, y = 0, pendA = -1, pendB = -1;
            while (x < n && y < m)
            {
                if (Equal(a[aLo + x], b[bLo + y]))
                {
                    Flush();
                    AppendSame(aLo + x, bLo + y, 1);
                    x++;
                    y++;
                }
                else if (dp[x + 1, y] >= dp[x, y + 1])
                {
                    if (pendA < 0)
                    {
                        pendA = x;
                        pendB = y;
                    }

                    x++;
                }
                else
                {
                    if (pendA < 0)
                    {
                        pendA = x;
                        pendB = y;
                    }

                    y++;
                }
            }

            while (x < n)
            {
                if (pendA < 0)
                {
                    pendA = x;
                    pendB = y;
                }

                x++;
            }

            while (y < m)
            {
                if (pendA < 0)
                {
                    pendA = x;
                    pendB = y;
                }

                y++;
            }

            Flush();
            return;

            void Flush()
            {
                if (pendA < 0)
                {
                    return;
                }

                AppendChanged(aLo + pendA, x - pendA, bLo + pendB, y - pendB);
                pendA = -1;
                pendB = -1;
            }
        }

        private void AppendSame(int aStart, int bStart, int count)
        {
            if (count <= 0)
            {
                return;
            }

            if (blocks.Count > 0)
            {
                var last = blocks[^1];
                if (last.Kind == DiffBlockKind.Same
                    && last.OldStart + last.OldCount == aStart
                    && last.NewStart + last.NewCount == bStart)
                {
                    blocks[^1] = last with { OldCount = last.OldCount + count, NewCount = last.NewCount + count };
                    return;
                }
            }

            blocks.Add(new DiffBlock(DiffBlockKind.Same, aStart, count, bStart, count));
        }

        private void AppendChanged(int aStart, int aCount, int bStart, int bCount)
        {
            if (aCount <= 0 && bCount <= 0)
            {
                return;
            }

            if (blocks.Count > 0)
            {
                var last = blocks[^1];
                if (last.Kind == DiffBlockKind.Changed
                    && last.OldStart + last.OldCount == aStart
                    && last.NewStart + last.NewCount == bStart)
                {
                    blocks[^1] = last with
                    {
                        OldCount = last.OldCount + aCount,
                        NewCount = last.NewCount + bCount,
                    };
                    return;
                }
            }

            blocks.Add(new DiffBlock(DiffBlockKind.Changed, aStart, aCount, bStart, bCount));
        }

        private static bool Equal(string x, string y) => string.Equals(x, y, StringComparison.Ordinal);
    }
}

/// <summary>差异结果。<see cref="GaveUp"/> 见 <see cref="BlockDiff.Compute"/> 的说明。</summary>
public sealed record DiffResult(IReadOnlyList<DiffBlock> Blocks, int OldLines, int NewLines, bool GaveUp)
{
    /// <summary>改动块数量（一处改动 = 一个 Changed 块）。</summary>
    public int ChangedBlocks
    {
        get
        {
            var n = 0;
            foreach (var block in Blocks)
            {
                if (block.Kind == DiffBlockKind.Changed)
                {
                    n++;
                }
            }

            return n;
        }
    }

    /// <summary>改动行数 = 两侧改动行之和。用来回答"这份文件改了多少"。</summary>
    public int ChangedLines
    {
        get
        {
            var n = 0;
            foreach (var block in Blocks)
            {
                if (block.Kind == DiffBlockKind.Changed)
                {
                    n += block.OldCount + block.NewCount;
                }
            }

            return n;
        }
    }
}
