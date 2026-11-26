namespace FileSync.Ui.Core.Diffs;

/// <summary>差异行的种类。Same 也要输出，才能在统一视图里保持行号位置。</summary>
public enum DiffKind
{
    Same,
    Added,
    Removed,
}

/// <summary>一行差异。<see cref="Text"/> 不含前缀，前缀由视图按 Kind 渲染。</summary>
public sealed record DiffLine(DiffKind Kind, string Text);

/// <summary>
/// 行级差异（LCS）。TKCode.Arc 1.3.0 只有只读的 CodeBlock、没有 DiffEditor，
/// 所以差异视图自己算：结果交给视图逐行着色，不依赖任何第三方 diff 组件。
/// </summary>
public static class LineDiff
{
    /// <summary>单侧行数上限。DP 表是 O(n·m)，1000 行 ≈ 4 MB，够用且不会把界面卡死。</summary>
    public const int MaxLines = 1000;

    /// <summary>计算差异；任一侧超过 <see cref="MaxLines"/> 返回 null，由调用方提示"文件过大"。</summary>
    public static IReadOnlyList<DiffLine>? Compute(string left, string right)
    {
        var a = Split(left);
        var b = Split(right);
        if (a.Length > MaxLines || b.Length > MaxLines)
        {
            return null;
        }

        // dp[i, j] = a[i..] 与 b[j..] 的 LCS 长度，从后往前填，回溯时就能贪心选边。
        var dp = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        {
            for (var j = b.Length - 1; j >= 0; j--)
            {
                dp[i, j] = string.Equals(a[i], b[j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var lines = new List<DiffLine>(a.Length + b.Length);
        int x = 0, y = 0;
        while (x < a.Length && y < b.Length)
        {
            if (string.Equals(a[x], b[y], StringComparison.Ordinal))
            {
                lines.Add(new DiffLine(DiffKind.Same, a[x]));
                x++;
                y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                lines.Add(new DiffLine(DiffKind.Removed, a[x]));
                x++;
            }
            else
            {
                lines.Add(new DiffLine(DiffKind.Added, b[y]));
                y++;
            }
        }

        while (x < a.Length)
        {
            lines.Add(new DiffLine(DiffKind.Removed, a[x++]));
        }

        while (y < b.Length)
        {
            lines.Add(new DiffLine(DiffKind.Added, b[y++]));
        }

        return lines;
    }

    private static string[] Split(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
}
