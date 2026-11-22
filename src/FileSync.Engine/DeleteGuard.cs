namespace FileSync.Engine;

/// <summary>删除保护阈值。<see cref="MinAbsolute"/> 是"小目录也要拦"的底线，<see cref="Ratio"/> 是比例线。</summary>
public readonly record struct DeletePolicy(int MinAbsolute = 10, double Ratio = 0.05)
{
    /// <summary>
    /// 文档默认值：绝对线 10 条、比例线 5%。
    ///
    /// **必须写实参**：<c>new DeletePolicy()</c> 在 struct 上走的是"隐式无参构造 = 全零"，
    /// 主构造函数的可选默认值根本不会生效 —— 实测过一次：拿到 <c>(0, 0)</c>，
    /// 阈值退化成 1，于是"删 40 个"被判成需要确认（保护还在，但阈值全错）。
    /// </summary>
    public static DeletePolicy Default => new(10, 0.05);

    /// <summary>
    /// 归一：<see cref="MinAbsolute"/> 至少 1（0 会让阈值恒为 0，等于没有保护）；
    /// <see cref="Ratio"/> 限定在 [0,1]，<b>非有限值一律当 0</b>。
    ///
    /// 为什么 NaN 不能当 1：NaN 与任何数比较都是 false，"超阈值"会静默失效 ——
    /// 一份写坏的配置就能把保护关掉。当 0 则是"阈值退回到绝对底线"，错也错在更保守的一侧。
    /// </summary>
    public DeletePolicy Normalized
    {
        get
        {
            var min = Math.Max(MinAbsolute, 1);
            var ratio = double.IsFinite(Ratio) ? Math.Clamp(Ratio, 0d, 1d) : 0d;
            return new DeletePolicy(min, ratio);
        }
    }

    /// <summary>本轮允许"直接放行"的删除条数上限：<c>max(MinAbsolute, ceil(total * Ratio))</c>。</summary>
    public int Threshold(int totalEntries)
    {
        var policy = Normalized;
        var total = Math.Max(totalEntries, 0);

        // 先按 6 位小数取整再向上取整：0.05 在 double 里是 0.05000000000000000277，
        // 1000 × 它 = 50.000000000000007，直接 Ceiling 会得到 51 —— 阈值差 1 条，
        // 表现成"删 50 条要确认、删 51 条反而放行"这种说不通的边界。
        var scaled = (int)Math.Ceiling(Math.Round(total * policy.Ratio, 6));
        return Math.Max(policy.MinAbsolute, scaled);
    }
}

/// <summary>删除判定结果。<see cref="Reject"/> 表示"输入不可信，一律不动"，与"需要确认"是两件事。</summary>
public enum DeleteDecision
{
    /// <summary>在阈值内，直接放行。</summary>
    Allow = 0,

    /// <summary>超阈值：需要用户确认（CLI 的 <c>--allow-deletes</c> / UI 的二次确认）。</summary>
    RequireConfirmation = 1,

    /// <summary>账目自相矛盾（要删的比索引里的还多、总数为 0 却要删）：拒绝，且不允许用确认绕过。</summary>
    Reject = 2,
}

/// <summary>
/// ENGN-M06 删除保护（评审 G5）。作用只有一个：**防止一次误删通过同步扩散成"全设备清空"**。
///
/// 为什么阈值不能照抄架构 §6.7 的 <c>max(100, 5%)</c>：10 个文件的目录里阈值是 100，
/// 意味着"删光 10 个"永远不触发 —— 而"小目录被对端误删"正是最伤的场景（没有历史版本时无法恢复）。
/// 所以补一条小目录规则：总数 &lt; 50 时，删超过一半就要确认。
///
/// **批准是一次性的**：确认过后只放行"这一轮的这一个数量"，下次删除重新判定。
/// 做成常驻开关等于把保护关掉 —— 用户确认的是"这次删这些"，不是"以后随便删"。
/// </summary>
public sealed class DeleteGuard(DeletePolicy? policy = null)
{
    private const int SmallFolderEntries = 50;

    private readonly Dictionary<string, int> _approvals = new(StringComparer.Ordinal);

    public DeletePolicy Policy { get; } = (policy ?? DeletePolicy.Default).Normalized;

    /// <summary>
    /// 纯函数判定。输入非法或自相矛盾一律 <see cref="DeleteDecision.Reject"/>：
    /// 这类情况只可能来自"索引与磁盘不一致"或调用方算错，任何自动放行都是在赌。
    /// </summary>
    public static DeleteDecision Evaluate(int pendingDeletes, int totalEntries, DeletePolicy policy)
    {
        if (pendingDeletes < 0 || totalEntries < 0)
        {
            return DeleteDecision.Reject;
        }

        if (pendingDeletes == 0)
        {
            return DeleteDecision.Allow;
        }

        // 要删的比索引里总共的还多，或索引里一条都没有却要删：账目矛盾。
        if (totalEntries == 0 || pendingDeletes > totalEntries)
        {
            return DeleteDecision.Reject;
        }

        var normalized = policy.Normalized;

        // 小目录：删超过一半就要确认（`total / 2` 与文档公式逐字一致，便于对照）。
        if (totalEntries < SmallFolderEntries && pendingDeletes > totalEntries / 2)
        {
            return DeleteDecision.RequireConfirmation;
        }

        return pendingDeletes > normalized.Threshold(totalEntries)
            ? DeleteDecision.RequireConfirmation
            : DeleteDecision.Allow;
    }

    /// <summary>带批准记录的判定：已有一次性批准且数量够 → 放行。</summary>
    public DeleteDecision Check(string folderId, int pendingDeletes, int totalEntries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);

        var decision = Evaluate(pendingDeletes, totalEntries, Policy);
        if (decision != DeleteDecision.RequireConfirmation)
        {
            return decision;
        }

        return PeekApproval(folderId) >= pendingDeletes
            ? DeleteDecision.Allow
            : decision;
    }

    /// <summary>记下"用户确认删除 <paramref name="count"/> 条"。数量非正直接忽略（确认空集没有意义）。</summary>
    public void RecordApproval(string folderId, int count)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        if (count <= 0)
        {
            _approvals.Remove(folderId);
            return;
        }

        _approvals[folderId] = count;
    }

    /// <summary>当前未消费的批准数量（0 = 没有批准）。</summary>
    public int PeekApproval(string folderId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        return _approvals.TryGetValue(folderId, out var count) ? count : 0;
    }

    /// <summary>
    /// 消费批准：数量够就清空并返回 <c>true</c>。清空而不是扣减 ——
    /// "确认 10 条、实际删 6 条"之后剩下的 4 条不该留到下一轮，下一轮是新的判定。
    /// </summary>
    public bool TryConsumeApproval(string folderId, int count)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        if (count <= 0 || PeekApproval(folderId) < count)
        {
            return false;
        }

        _approvals.Remove(folderId);
        return true;
    }
}
