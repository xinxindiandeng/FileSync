using System.Collections.Immutable;

namespace FileSync.Core;

/// <summary>
/// 一个同步文件夹**对外**的访问级别（谁能在对端看到并读取这个目录）。
///
/// 与 <see cref="AuthorityMode"/>、<see cref="FolderMode"/> 都无关：那两条轴说的是
/// "两边怎么同步"，这一条说的是"别人能看见什么"。三件事混成一个键，就会出现
/// "我只是不想让人浏览，结果连同步也停了"这类自相矛盾的配置。
///
/// **只有两档，没有 <c>full</c>**：当前协议只有读方向（索引 + 块），
/// 写/删方向还没进协议。加一个不生效的 <c>full</c> 就是又一次
/// `<c>AuthorityPolicy</c> 写好了但零调用` —— 用户以为授权了写入，实际什么也没发生。
/// 等写方向落地，再在枚举尾部追加，读方向不受影响。
/// </summary>
public enum ShareAccess
{
    /// <summary><c>--serve</c> 会拒绝启动：明确关掉共享。</summary>
    None = 0,

    /// <summary>只读共享：可列目录、可预览、可按块取内容（预览本身就是取字节，别假装能拦住复制）。</summary>
    Read = 1,
}

/// <summary>拒绝原因。<see cref="None"/> 表示允许。</summary>
public enum ShareDenyReason
{
    None = 0,

    /// <summary>这个目录根本没共享。</summary>
    NotShared = 1,

    /// <summary>共享了，但请求方不在白名单里。</summary>
    NotInWhitelist = 2,
}

/// <summary>
/// 一次"某设备想访问某目录"的判定结果。纯数据，可日志、可下发到 UI。
/// </summary>
public readonly record struct ShareDecision(bool Allowed, ShareAccess Level, ShareDenyReason Reason, DeviceId Requester)
{
    public static ShareDecision Allow(ShareAccess level, DeviceId requester) =>
        new(true, level, ShareDenyReason.None, requester);

    public static ShareDecision Deny(ShareDenyReason reason, DeviceId requester) =>
        new(false, ShareAccess.None, reason, requester);

    /// <summary>拒绝时给对端看的原因。<b>不区分"没这个目录"与"没权限"之外的东西</b>，
    /// 也不回显白名单内容 —— 那会变成一个可枚举的信息泄露面。</summary>
    public string ReasonText => Reason switch
    {
        ShareDenyReason.NotShared => "对端没有共享这个目录",
        ShareDenyReason.NotInWhitelist => "本机不在该目录的共享白名单里",
        _ => string.Empty,
    };
}

/// <summary>
/// 目录共享策略：访问级别 + 设备白名单。
///
/// 白名单为空 = 所有**已配对**设备（配对本身已经是逐指纹确认过的动作，
/// 再要求一个个勾选只会让人随手全勾）；非空 = 只有列出的设备。
/// </summary>
public readonly record struct SharePolicy(ShareAccess Access, ImmutableArray<DeviceId> With)
{
    /// <summary>不共享。</summary>
    public static SharePolicy Closed => new(ShareAccess.None, []);

    /// <summary>
    /// 由配置解析出最终策略。
    ///
    /// 白名单留空时不等于"谁都能读"，而是**收窄到已配对设备** —— 这利用了已有的
    /// <c>peers</c> 列表，零额外配置就有默认收窄；只有连一台设备都没配对时才是"不限制"
    /// （那种情况通常是在手动 <c>--serve</c> 做临时发布，日志里会写明）。
    /// </summary>
    public static SharePolicy Resolve(
        ShareAccess access,
        ImmutableArray<DeviceId> whitelist,
        ImmutableArray<DeviceId> paired)
    {
        if (access == ShareAccess.None)
        {
            return Closed;
        }

        return new SharePolicy(access, whitelist.IsDefaultOrEmpty ? paired : whitelist);
    }

    /// <summary>
    /// 直接从配置文本解析。**唯一的解析入口**：daemon 显示"这个目录共享给谁"与
    /// <c>--serve</c> 真正放不放行必须用同一份逻辑，否则会出现
    /// "界面说已共享、对端连上却被拒"——那种不一致最难查，因为两边都"有理"。
    ///
    /// 认不出的 access 返回 <see cref="Closed"/>（保守），由配置层负责判错。
    /// </summary>
    public static SharePolicy FromConfig(
        string? accessText,
        IReadOnlyList<string>? whitelist,
        IReadOnlyList<string>? paired)
    {
        var text = string.IsNullOrWhiteSpace(accessText) ? ShareAccesses.Read : accessText;
        if (!ShareAccesses.TryParse(text, out var access))
        {
            return Closed;
        }

        var explicitIds = ParseDevices(whitelist);
        return Resolve(access, explicitIds, ParseDevices(paired));
    }

    private static ImmutableArray<DeviceId> ParseDevices(IReadOnlyList<string>? ids)
    {
        if (ids is null || ids.Count == 0)
        {
            return [];
        }

        var builder = ImmutableArray.CreateBuilder<DeviceId>(ids.Count);
        foreach (var id in ids)
        {
            if (Authority.TryParseDevice(id, out var device))
            {
                builder.Add(device);
            }
        }

        return builder.ToImmutable();
    }

    public bool IsShared => Access != ShareAccess.None;

    /// <summary>白名单为空 = 对所有制已配对设备开放。</summary>
    public bool IsOpenToAllPeers => With.IsDefaultOrEmpty;

    /// <summary>
    /// 判定某设备能否访问。**唯一判定点**：服务端发索引前、应答块前都走这里，
    /// 两侧各写一份判断迟早漂移成"索引没发、块却给了"。
    /// </summary>
    public ShareDecision Decide(DeviceId requester)
    {
        if (!IsShared)
        {
            return ShareDecision.Deny(ShareDenyReason.NotShared, requester);
        }

        if (IsOpenToAllPeers)
        {
            return ShareDecision.Allow(Access, requester);
        }

        foreach (var device in With)
        {
            // 只比 Short（W0）：白名单从配置文本解析出来的只有第一个字，
            // 拿完整 4 字 DeviceId 比会永远不相等 —— 这种"白名单看起来配了、实际全拒"
            // 的失败是静默的，所以比较点写在这里而不是散在各处。
            if (device.Short == requester.Short)
            {
                return ShareDecision.Allow(Access, requester);
            }
        }

        return ShareDecision.Deny(ShareDenyReason.NotInWhitelist, requester);
    }

    /// <summary>写回配置的规范文本（与 <see cref="ShareAccesses.TryParse"/> 互逆）。</summary>
    public string ToConfigString() => Access switch
    {
        ShareAccess.Read => "read",
        _ => "none",
    };

    /// <summary>白名单的配置文本形态（16 位短 id），用于写回与 UI 展示。</summary>
    public string[] WithText()
    {
        if (With.IsDefaultOrEmpty)
        {
            return [];
        }

        var result = new string[With.Length];
        for (var i = 0; i < With.Length; i++)
        {
            result[i] = With[i].Short.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
        }

        return result;
    }
}

/// <summary>访问级别的文本映射。配置与 IPC 都用这套字符串（不翻译键）。</summary>
public static class ShareAccesses
{
    public const string None = "none";

    public const string Read = "read";

    /// <summary>
    /// 解析访问级别。空白视为未配置 → <see cref="ShareAccess.None"/>（最小权限）；
    /// 认不出的值返回 false，由配置层判死，**不静默退回**（同 mode/authority 的约定）。
    /// </summary>
    public static bool TryParse(string? text, out ShareAccess access)
    {
        access = ShareAccess.None;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (string.Equals(text, Read, StringComparison.OrdinalIgnoreCase))
        {
            access = ShareAccess.Read;
            return true;
        }

        return string.Equals(text, None, StringComparison.OrdinalIgnoreCase);
    }
}
