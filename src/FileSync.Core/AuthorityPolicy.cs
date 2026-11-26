using System.Globalization;

namespace FileSync.Core;

/// <summary>文件夹的权威模式（开发文档 §12.4）。</summary>
public enum AuthorityMode
{
    /// <summary>默认：对等，无主。并发时双保留。</summary>
    Peer = 0,

    /// <summary>主端固定：并发时主端胜，但**不覆盖因果**。</summary>
    Primary = 1,

    /// <summary>发布目录：从端禁推、禁删。</summary>
    Mirror = 2,

    /// <summary>只收不发：从端禁推、禁删。</summary>
    Backup = 3,
}

/// <summary>
/// 解析后的权威策略。<see cref="Primary"/> 只在 <see cref="AuthorityMode.Primary"/> /
/// <see cref="AuthorityMode.Mirror"/> / <see cref="AuthorityMode.Backup"/> 下有值；
/// 未知时保持 <c>default</c>，所有"是否允许"判定都会保守地返回 false。
/// </summary>
public readonly record struct AuthorityPolicy(AuthorityMode Mode, DeviceId Primary)
{
    /// <summary>对等模式（无主）。</summary>
    public static AuthorityPolicy Peer => new(AuthorityMode.Peer, default);

    /// <summary>是否配置了合法的主端。</summary>
    public bool HasPrimary => Primary != default;

    /// <summary>
    /// 写回配置时的规范文本。与 <see cref="Authority.Parse"/> 互逆：
    /// 配置里同时出现 <c>Primary</c> 与 <c>primary</c> 只会让 diff 变成噪音（同 <c>FolderMode</c> 的约定）。
    /// </summary>
    public string ToConfigString() => Mode switch
    {
        AuthorityMode.Primary => "primary",
        AuthorityMode.Mirror => "mirror",
        AuthorityMode.Backup => "backup",
        _ => "peer",
    };

    /// <summary>主端的 16 位十六进制短 id（配置字段与 UI 都用这个形态）；无主端时为空串。</summary>
    public string PrimaryText => HasPrimary ? Primary.Short.ToString("x16", CultureInfo.InvariantCulture) : string.Empty;
}

/// <summary>裁决结论。Left/Right 指 <c>Decide(a, b)</c> 里的第一/第二个参数。</summary>
public enum AuthorityVerdictKind
{
    /// <summary>无差异（版本相同）。调用方应在更早一步用 hash 判等，走到这里说明版本一致。</summary>
    None = 0,

    /// <summary>第一个参数胜。</summary>
    Left = 1,

    /// <summary>第二个参数胜。</summary>
    Right = 2,

    /// <summary>并发且无权威方：必须双保留 + 冲突名。</summary>
    Conflict = 3,
}

/// <summary>裁决结论（开发文档 §2.8 的签名）。Kind 之外的字段留给将来的"胜方设备"扩展。</summary>
public readonly record struct AuthorityVerdict(AuthorityVerdictKind Kind)
{
    public bool IsConflict => Kind == AuthorityVerdictKind.Conflict;

    public static AuthorityVerdict None => new(AuthorityVerdictKind.None);

    public static AuthorityVerdict Left => new(AuthorityVerdictKind.Left);

    public static AuthorityVerdict Right => new(AuthorityVerdictKind.Right);

    public static AuthorityVerdict Conflict => new(AuthorityVerdictKind.Conflict);
}

/// <summary>
/// CORE-M08 权威策略。纯函数、无 I/O、无时间 —— 这三条是它能被属性测试穷举的前提。
///
/// **`primary` 只覆盖并发，不覆盖因果**（§12.2 第 4 行优先级）：
/// 从端离线期间产生的更新版本更高，它必须赢，否则离线工作直接丢失。
/// 这条是本项目最容易被"优化"掉的一条，单测名里专门写了
/// <c>PrimaryDoesNotOverrideCausality</c>。
/// </summary>
public static class Authority
{
    /// <summary>把配置文本解析成策略。非法输入返回 false，不抛异常（用户输入）。</summary>
    /// <param name="mode">`peer` / `primary:&lt;id&gt;` / `mirror` / `backup`，大小写不敏感。</param>
    /// <param name="primary">分离出来的主端 id（仅当 mode 文本里带 <c>primary:</c> 时非空）。</param>
    public static bool Parse(ReadOnlySpan<char> mode, ReadOnlySpan<char> primary, out AuthorityPolicy policy)
    {
        policy = AuthorityPolicy.Peer;

        var text = mode.Trim();
        if (text.IsEmpty)
        {
            return false;
        }

        // `primary:<id>` 允许把 id 写在 mode 里，也允许单独放在 primary 参数（两种配置写法都要能用）。
        var colon = text.IndexOf(':');
        if (colon >= 0)
        {
            var head = text[..colon];
            var tail = text[(colon + 1)..];
            if (!head.Equals("primary", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!TryParseDevice(tail, out var fromMode))
            {
                return false;
            }

            policy = new AuthorityPolicy(AuthorityMode.Primary, fromMode);
            return true;
        }

        if (text.Equals("peer", StringComparison.OrdinalIgnoreCase))
        {
            policy = AuthorityPolicy.Peer;
            return true;
        }

        if (text.Equals("mirror", StringComparison.OrdinalIgnoreCase))
        {
            // mirror 的权威端是"发布方"，配对后由配置补上；此时先留 default，
            // 所有判定保守返回 false（从端禁推禁删正是我们想要的默认）。
            if (!primary.IsEmpty && !TryParseDevice(primary, out var mirrorPrimary))
            {
                return false;
            }

            policy = new AuthorityPolicy(
                AuthorityMode.Mirror,
                primary.IsEmpty ? default : ParseDeviceOrThrow(primary));
            return true;
        }

        if (text.Equals("backup", StringComparison.OrdinalIgnoreCase))
        {
            if (!primary.IsEmpty && !TryParseDevice(primary, out var backupPrimary))
            {
                return false;
            }

            policy = new AuthorityPolicy(
                AuthorityMode.Backup,
                primary.IsEmpty ? default : ParseDeviceOrThrow(primary));
            return true;
        }

        // 也接受显式 `primary:<id>` 被拆成 mode=primary + primary=<id> 的写法。
        if (text.Equals("primary", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseDevice(primary, out var p))
            {
                return false;
            }

            policy = new AuthorityPolicy(AuthorityMode.Primary, p);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 并发/因果裁决。**对称**：<c>Decide(a,b) ≡ Mirror(Decide(b,a))</c>。
    /// 调用前提：两侧 hash 不同（hash 相同应在 §12.3 第 1 步就结束）。
    /// </summary>
    public static AuthorityVerdict Decide(in ConflictSide a, in ConflictSide b, in AuthorityPolicy p)
    {
        var relation = a.Version.Vector.Compare(b.Version.Vector);

        switch (relation)
        {
            case VersionRelation.Equal:
                return AuthorityVerdict.None;
            case VersionRelation.Greater:
                // 因果优先：任何模式都不能把"更旧的版本"判赢。
                return AuthorityVerdict.Left;
            case VersionRelation.Less:
                return AuthorityVerdict.Right;
        }

        // 并发：只有这里才看权威方。
        if (p.Mode == AuthorityMode.Peer)
        {
            return AuthorityVerdict.Conflict;
        }

        if (!p.HasPrimary)
        {
            // 没有配主端就退化为冲突（§2.8 失败语义），绝不猜一个赢家。
            return AuthorityVerdict.Conflict;
        }

        if (a.Device == p.Primary.Short)
        {
            return AuthorityVerdict.Left;
        }

        if (b.Device == p.Primary.Short)
        {
            return AuthorityVerdict.Right;
        }

        return AuthorityVerdict.Conflict;
    }

    /// <summary>本机是否允许向对端推送。<c>mirror</c>/<c>backup</c> 的从端恒 false。</summary>
    public static bool CanPush(in AuthorityPolicy p, in DeviceId self) => p.Mode switch
    {
        AuthorityMode.Peer => true,
        AuthorityMode.Primary => true,
        // 主端可推；未配置主端 → 保守 false（宁可少推，不可把发布目录写脏）。
        AuthorityMode.Mirror or AuthorityMode.Backup => p.HasPrimary && self.Short == p.Primary.Short,
        _ => false,
    };

    /// <summary>本机是否允许把删除意图传播出去。从端禁删，防"本地误删被同步成事实"。</summary>
    public static bool AllowDelete(in AuthorityPolicy p, in DeviceId self) => p.Mode switch
    {
        AuthorityMode.Peer => true,
        AuthorityMode.Primary => true,
        AuthorityMode.Mirror or AuthorityMode.Backup => p.HasPrimary && self.Short == p.Primary.Short,
        _ => false,
    };

    /// <summary>
    /// 解析设备 id：优先 52 字符 Base32（与配对码一致），其次 16 位十六进制短 id
    /// （UI 上展示的 <c>Short</c>，便于手写配置）。
    /// </summary>
    public static bool TryParseDevice(ReadOnlySpan<char> text, out DeviceId id)
    {
        id = default;
        var trimmed = text.Trim();
        if (trimmed.IsEmpty)
        {
            return false;
        }

        if (DeviceId.TryParse(trimmed, out id))
        {
            return true;
        }

        if (trimmed.Length == 16
            && ulong.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var shortId))
        {
            id = new DeviceId(shortId, 0, 0, 0);
            return true;
        }

        return false;
    }

    private static DeviceId ParseDeviceOrThrow(ReadOnlySpan<char> text)
    {
        // 调用点已经 TryParse 成功，这里只是避免再写一遍解析逻辑。
        _ = TryParseDevice(text, out var id);
        return id;
    }
}
