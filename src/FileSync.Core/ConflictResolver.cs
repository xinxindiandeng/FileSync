namespace FileSync.Core;

/// <summary>
/// 冲突一侧：版本 + 设备 + 是否本地 + 原文件名。
/// <para>
/// 文档中的 <c>ConflictSide</c> 没有 Name，但 <c>ConflictDecision</c> 又要求返回败方的完整冲突文件名；
/// 裁决结果只能由调用方传入的名字派生，因此在最小范围内补了 Name（两侧必须是同一逻辑文件的同一个名字）。
/// </para>
/// <c>IsLocal</c> 只用于 mtime/device 都相同的最终兜底，保证镜像对称。
/// <c>Size</c> 与 <c>DeviceLabel</c> 是**证据字段**，不参与裁决：前者供冲突卡展示，后者是可读设备 ID。
/// 给默认值是为了让裁决测试不必为与裁决无关的字段编造数据。
/// </summary>
public readonly record struct ConflictSide(
    FileVersion Version,
    ulong Device,
    bool IsLocal,
    string Name,
    long Size = -1,
    string? DeviceLabel = null);

/// <summary>
/// 裁决结果。<see cref="ALocalKeepsName"/> 表示第一个参数保留原名（false 表示第二个参数保留），
/// <see cref="ConflictFileName"/> 是败方的新文件名。两项都只依赖败方的 mtime+device，
/// 因此两端各自计算结果镜像一致（P0-4）。
/// </summary>
public readonly record struct ConflictDecision(bool ALocalKeepsName, string ConflictFileName);

/// <summary>
/// 对称冲突裁决：给定两侧 (version, mtime, device)，独立算出同一个结果。
/// 这是唯一必须用属性测试守住对称性的地方（ADR-001）。
/// </summary>
public static class ConflictResolver
{
    /// <summary>
    /// 裁决顺序不可调换：
    /// <list type="number">
    /// <item>版本必须是 Concurrent，否则调用方本就不该来裁决 → 抛异常；</item>
    /// <item>**权威方**：配置了主端、且并发双方里恰好有一方是主端 → 主端保留原名（§12.4）；</item>
    /// <item>mtime 大者保留原名；</item>
    /// <item>mtime 相等 → Device 大者保留（不是"本地优先"，那会破坏对称性）；</item>
    /// <item>仍相等（同一设备）→ 本地侧保留，作为确定性兜底；</item>
    /// <item>连 IsLocal 都相同 → 无法区分，抛异常，绝不随机。</item>
    /// </list>
    ///
    /// **主端只在第 2 步说话**：走到这里已经保证两侧版本并发（第 1 步），
    /// 所以"主端胜"覆盖不到"因果上更新的版本"。这是 <c>primary</c> 的唯一边界 ——
    /// 若它连因果都覆盖，从端离线期间的修改会被静默丢弃（§12.4）。
    /// </summary>
    public static ConflictDecision Resolve(in ConflictSide a, in ConflictSide b, in AuthorityPolicy policy = default)
    {
        var relation = a.Version.Vector.Compare(b.Version.Vector);
        if (relation != VersionRelation.Concurrent)
        {
            throw new InvalidOperationException($"只有 Concurrent 版本才需要裁决，实际为 {relation}");
        }

        bool aKeeps;
        var aIsPrimary = policy.HasPrimary && policy.Mode != AuthorityMode.Peer && a.Device == policy.Primary.Short;
        var bIsPrimary = policy.HasPrimary && policy.Mode != AuthorityMode.Peer && b.Device == policy.Primary.Short;

        if (aIsPrimary != bIsPrimary)
        {
            // 只有"恰好一方是主端"才判主端胜。两侧都不是主端（主端是第三台设备）
            // 或两侧都是主端（配置指向了本机又被对端复用）都退回常规裁决，绝不猜。
            aKeeps = aIsPrimary;
        }
        else if (a.Version.MtimeUtcTicks != b.Version.MtimeUtcTicks)
        {
            aKeeps = a.Version.MtimeUtcTicks > b.Version.MtimeUtcTicks;
        }
        else if (a.Device != b.Device)
        {
            aKeeps = a.Device > b.Device;
        }
        else if (a.IsLocal != b.IsLocal)
        {
            aKeeps = a.IsLocal;
        }
        else
        {
            throw new InvalidOperationException("两侧版本并发且 mtime/设备完全相同，无法裁决");
        }

        var loser = aKeeps ? b : a;
        var conflictName = ConflictNaming.Build(loser.Name, loser.Version.MtimeUtcTicks, loser.Device);
        return new ConflictDecision(aKeeps, conflictName);
    }
}
