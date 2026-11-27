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

    /// <summary>
    /// 目录是 <c>read</c>，但**没有任何设备可以被授权**：白名单为空、一台设备都没配对，
    /// 且没有显式允许未配对设备。
    ///
    /// 这一档的存在本身就是修复：以前的实现把这种状态当成"不限制设备"，
    /// 于是"我还没配对任何设备"被悄悄解释成"谁都能读"。
    /// </summary>
    NoTrustedDevices = 3,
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

    /// <summary>
    /// 拒绝原因里**能告诉对端**的那部分。原则：可说"为什么不行"，不可说"还有谁能行" ——
    /// 白名单内容、设备台数、谁被授权过，都不能从这里漏出去。
    ///
    /// <see cref="ShareDenyReason.NoTrustedDevices"/> 说的是"还没授权任何设备"而不是
    /// "没共享"：对端拿到这句话就知道不是网络问题，而它也推不出本机配了几台设备。
    /// 给操作员看的更细的真话在 <see cref="LocalReasonText"/>。
    /// </summary>
    public string ReasonText => Reason switch
    {
        ShareDenyReason.NotShared => "对端没有共享这个目录",
        ShareDenyReason.NotInWhitelist => "本机不在该目录的共享白名单里",
        ShareDenyReason.NoTrustedDevices => "对端还没有授权任何设备读取这个目录",
        _ => string.Empty,
    };

    /// <summary>
    /// 只给本机日志/终端看的真话。区分"没共享"与"配了只读但一个人都授权不了"是
    /// 排查的关键：两句话都显示成"对面没共享"时，操作员会去查网络。
    /// </summary>
    public string LocalReasonText => Reason switch
    {
        ShareDenyReason.NotShared => "该目录 share.access=none（明确关掉了共享）",
        ShareDenyReason.NotInWhitelist => "请求方不在该目录的共享白名单里",
        ShareDenyReason.NoTrustedDevices =>
            "该目录已设为只读共享，但没有可授权的设备（未配对任何设备，且未显式允许未配对设备）",
        _ => string.Empty,
    };
}

/// <summary>
/// 目录共享策略：访问级别 + 设备白名单 + 是否显式允许未配对设备。
///
/// 白名单为空时**不是**"谁都能读"，而是收窄到已配对设备（配对本身已经是逐指纹确认过的动作，
/// 再要求一个个勾选只会让人随手全勾）；一台都没配对时**默认谁都不给**，
/// 只有 <see cref="AllowUnpaired"/> 显式为 true 才回到"不限制设备"。
///
/// **这条默认值是修复，不是可选风格。** 以前"没有任何已配对设备"被静默解释成
/// "不限制对端"，于是一个刚装好、还没配对的实例执行 <c>--serve</c> 就等于对全网开放
/// （绑 <c>0.0.0.0</c> 时尤其危险）。安全默认必须是否，放宽必须是显式动作。
/// </summary>
public readonly record struct SharePolicy(ShareAccess Access, ImmutableArray<DeviceId> With, bool AllowUnpaired)
{
    /// <summary>不共享。</summary>
    public static SharePolicy Closed => new(ShareAccess.None, [], false);

    /// <summary>
    /// 由配置解析出最终策略。
    ///
    /// 优先级：<c>none</c> &gt; 显式白名单 &gt; 已配对设备 &gt; （仅当显式允许）任何人。
    /// 最后一步是显式开关而不是兜底 —— 兜底的默认值只会是"更宽松"，
    /// 而安全相关的兜底必须往"更严格"掉。
    /// </summary>
    public static SharePolicy Resolve(
        ShareAccess access,
        ImmutableArray<DeviceId> whitelist,
        ImmutableArray<DeviceId> paired,
        bool allowUnpaired = false)
    {
        if (access == ShareAccess.None)
        {
            return Closed;
        }

        if (!whitelist.IsDefaultOrEmpty)
        {
            return new SharePolicy(access, whitelist, allowUnpaired);
        }

        if (!paired.IsDefaultOrEmpty)
        {
            return new SharePolicy(access, paired, allowUnpaired);
        }

        // 谁都没配对：把"空集合"原样带下去，由 Decide 判定 ——
        // 空集合 + 未显式允许 = 谁都不给，而不是"谁都可以"。
        return new SharePolicy(access, [], allowUnpaired);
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
        IReadOnlyList<string>? paired,
        bool allowUnpaired = false)
    {
        var text = string.IsNullOrWhiteSpace(accessText) ? ShareAccesses.Read : accessText;
        if (!ShareAccesses.TryParse(text, out var access))
        {
            return Closed;
        }

        var explicitIds = ParseDevices(whitelist);
        return Resolve(access, explicitIds, ParseDevices(paired), allowUnpaired);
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

    /// <summary>
    /// 对**任何**设备开放。**必须是显式开关的结果**，不能因为"列表为空"就为 true ——
    /// 那正是本轮修掉的退化路径。
    /// </summary>
    public bool IsOpenToAllPeers => IsShared && With.IsDefaultOrEmpty && AllowUnpaired;

    /// <summary>
    /// 共享了却谁都授权不了：白名单空、没配对任何设备、也没显式允许未配对。
    ///
    /// <c>--serve</c> 遇到这个状态直接拒绝启动 —— 让它起来然后对每个连接回 403
    /// 只会表现成"对面连不上"，而真正的原因（还没配对）在启动时就能说清楚。
    /// 界面上这个状态也必须说出来，否则"只读共享"的标签等于骗人。
    /// </summary>
    public bool HasNoAuthorizedDevice => IsShared && With.IsDefaultOrEmpty && !AllowUnpaired;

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

        if (With.IsDefaultOrEmpty)
        {
            // 唯一的两种空集合语义：显式允许 → 放行；否则 → 拒绝（不是放行）。
            return AllowUnpaired
                ? ShareDecision.Allow(Access, requester)
                : ShareDecision.Deny(ShareDenyReason.NoTrustedDevices, requester);
        }

        foreach (var device in With)
        {
            // 比较规则住在 DeviceId.Matches 一处：完整 id 四字全等，短 id 只比 Short。
            // 这条规则现在被共享白名单与连接准入（PeerAdmission）共用 —— 两处各写一份，
            // 迟早出现"TLS 放行了、白名单却认不出同一个人"这种自相矛盾。
            if (device.Matches(requester))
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
    /// 解析访问级别。空白视为 <see cref="ShareAccess.None"/>（最小权限）；认不出的值返回 false，
    /// 由配置层判死，**不静默退回**（同 mode/authority 的约定）。
    ///
    /// <para>
    /// 注意"空"在两条入口上不是同一个意思，别按本方法去改默认值：
    /// <b>配置</b>路径在调用本方法**之前**已把"字段缺失/空白"折成 <c>read</c>
    /// （老配置只有 path/mode，不该因为新增字段就突然不共享，见 <see cref="SharePolicy.FromConfig"/>）；
    /// 本方法的 None 只服务于<b>显式传入</b>的场景（IPC 里空串 = 关掉共享）。
    /// 若把这里的默认改成 read，配置能过、而"显式传空"会从"关闭"悄悄变成"对外只读"。
    /// </para>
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
