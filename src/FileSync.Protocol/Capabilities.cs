using System.Numerics;

namespace FileSync.Protocol;

/// <summary>协议能力。数值只用于位集合，不参与线上编码（线上是字符串 token）。</summary>
public enum Capability
{
    CdcV1,
    ZstdBlocks,
    VersionStore,
    Relay,
    E2eRelay,

    /// <summary>
    /// 服务端在**每次块请求**上按 ≤1 s 的 TTL 复核共享授权。
    /// 客户端据此决定能不能复用一条连接做多次远端预览：缺这一位说明对端只在握手时
    /// 判一次，复用会把吊销窗口拉长到会话寿命 —— 那就退回每次重拨。
    /// </summary>
    SessionRevalidate,

    /// <summary>
    /// 服务端接受 <c>IndexWatch</c> 长轮询（索引一变就回，最长挂 <c>wait_ms</c>）。
    /// 客户端据此决定 --watch 用"等通知"还是退回固定间隔轮询：缺这一位的对端会静默忽略
    /// 未知帧，客户端只能等到超时，等于把延迟又拖回一个间隔。
    /// </summary>
    IndexWatch,
}

/// <summary>能力协商结论。只有三种结果，任何分支都不得自行发明第四种（P1-08）。</summary>
public enum CapabilityDecision
{
    Enable,
    DegradeToFixedBlock,
    RejectConnection,
}

/// <summary>
/// 能力集合（PROTO-M03）。7 个能力用位集合表示——比 HashSet 少分配，
/// 交集就是一次按位与；解析时未知 token 一律忽略（向前兼容，P1-03）。
///
/// token 表是全仓唯一来源：Hello 的 <c>capabilities</c> 字段也从这里生成，
/// 避免收端解析表与发端字符串各写一份。
/// </summary>
public sealed class CapabilitySet
{
    private readonly int _bits;

    private CapabilitySet(int bits) => _bits = bits;

    public static CapabilitySet Empty { get; } = new(0);

    public int Count => BitOperations.PopCount((uint)_bits);

    /// <summary>按 token 解析。大小写敏感、kebab-case；未知 token 静默丢弃。</summary>
    public static CapabilitySet Parse(IEnumerable<string> tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);

        var bits = 0;
        foreach (var token in tokens)
        {
            var capability = token switch
            {
                "cdc-v1" => Capability.CdcV1,
                "zstd" => Capability.ZstdBlocks,
                "versions" => Capability.VersionStore,
                "relay" => Capability.Relay,
                "e2e-relay" => Capability.E2eRelay,
                "session-revalidate" => Capability.SessionRevalidate,
                "index-watch" => Capability.IndexWatch,
                _ => (Capability?)null,
            };

            if (capability is { } c)
            {
                bits |= 1 << (int)c;
            }
        }

        return new CapabilitySet(bits);
    }

    public bool Contains(Capability capability) => (_bits & (1 << (int)capability)) != 0;

    /// <summary>双方都声明才保留。</summary>
    public CapabilitySet Intersect(CapabilitySet other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new CapabilitySet(_bits & other._bits);
    }

    /// <summary>生成 Hello 用的 token 列表（顺序固定，便于 golden 比对）。</summary>
    public IReadOnlyList<string> ToTokens()
    {
        List<string>? tokens = null;
        foreach (var capability in Enum.GetValues<Capability>())
        {
            if (!Contains(capability))
            {
                continue;
            }

            (tokens ??= []).Add(capability switch
            {
                Capability.CdcV1 => "cdc-v1",
                Capability.ZstdBlocks => "zstd",
                Capability.VersionStore => "versions",
                Capability.Relay => "relay",
                Capability.E2eRelay => "e2e-relay",
                Capability.SessionRevalidate => "session-revalidate",
                Capability.IndexWatch => "index-watch",

                // 不能写 `_ =>`：新增能力时会静默拿到别人的 token，线上表现成"声明了 A、对端看见 B"。
                _ => throw new InvalidOperationException($"能力 {capability} 缺少线上 token"),
            });
        }

        return tokens ?? (IReadOnlyList<string>)Array.Empty<string>();
    }
}

/// <summary>
/// 降级决策表（评审小问题 ⑥）。全仓只允许在这里判断能力后果——
/// 各模块自己写"如果不支持就……"迟早会与这张表分叉。
/// </summary>
public static class CapabilityPolicy
{
    public static CapabilityDecision Decide(Capability capability, bool local, bool remote) =>
        (capability, local, remote) switch
        {
            // E2eRelay 是唯一不降级的能力：一方要求、另一方没有 → 宁可不连。
            (Capability.E2eRelay, true, true) => CapabilityDecision.Enable,
            (Capability.E2eRelay, false, false) => CapabilityDecision.DegradeToFixedBlock, // 双方都不需要 → 直连
            (Capability.E2eRelay, _, _) => CapabilityDecision.RejectConnection,

            // 其余能力：双方支持才启用；否则回落到安全默认（固定块/不压缩/仅本地/直连）。
            (_, true, true) => CapabilityDecision.Enable,
            _ => CapabilityDecision.DegradeToFixedBlock,
        };
}
