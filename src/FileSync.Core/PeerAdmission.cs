using System.Collections.Immutable;

namespace FileSync.Core;

/// <summary>
/// 连接准入：**谁有资格完成 TLS 握手**。
///
/// 这与 <see cref="SharePolicy"/>（"谁能读这个目录"）是两件不同的事，必须分两层：
///
/// | 层 | 判定点 | 未通过时的表现 |
/// |---|---|---|
/// | 准入（这里） | TLS 回调，握手期 | 握手失败，**一个字节的应用数据都发不出去** |
/// | 授权（<see cref="SharePolicy"/>） | 帧层，发索引/应答块之前 | 收到一条 <c>Close{403, reason}</c> |
///
/// 只做授权不做准入时，任何能连上端口的人都能完成握手、拿到一条"你不在白名单里"的
/// 拒绝原因 —— 攻击面是"整个网络"，而且拒绝原因本身成了可探测面。
/// 只做准入不做授权则相反：已配对但没被授权的设备只能看到一个没有原因的握手失败，
/// 会把"你没权限"误判成"网线松了"。
///
/// 所以两层都要，而且**准入必须严格弱于授权**：先证明"你是我们家的设备"（证书），
/// 再判定"你能不能看这个目录"（配置）。顺序反了就会出现"未配对的设备比配对的设备
/// 得到更清楚的原因"这种荒唐结果。
/// </summary>
public readonly record struct PeerAdmission(ImmutableArray<DeviceId> Paired, bool OpenToAnyone)
{
    /// <summary>谁都不准入（未配对任何设备、也没有显式放宽）。</summary>
    public static PeerAdmission Closed => new([], false);

    /// <summary>
    /// 由配置解析。<paramref name="paired"/> 是 <c>peers[].deviceId</c> 的文本形态
    /// （完整 Base32 或 16 位十六进制短 id 都收，解析规则与共享白名单同一套）。
    ///
    /// <paramref name="openToAnyone"/> 只应来自显式的 <c>share.allowUnpaired=true</c>
    /// 或命令行 <c>--allow-unpaired</c>。**不提供"设备列表为空就放行"这条退化路径** ——
    /// 那正是上一轮修掉的那个洞，只是换到了握手层。
    /// </summary>
    public static PeerAdmission FromConfig(IReadOnlyList<string>? paired, bool openToAnyone)
    {
        if (paired is null || paired.Count == 0)
        {
            return new PeerAdmission([], openToAnyone);
        }

        var builder = ImmutableArray.CreateBuilder<DeviceId>(paired.Count);
        foreach (var text in paired)
        {
            if (Authority.TryParseDevice(text, out var device))
            {
                builder.Add(device);
            }
        }

        return new PeerAdmission(builder.ToImmutable(), openToAnyone);
    }

    /// <summary>
    /// 这台设备能否进入 TLS。**唯一判定点**，直接作为
    /// <c>PeerConnector.AcceptAsync</c> 的谓词使用（在 TLS 回调里拒绝）。
    ///
    /// 空集合 = 谁都不准入。此时 <c>--serve</c> 根本不会启动（<see cref="SharePolicy.HasNoAuthorizedDevice"/>
    /// 会先一步拒绝），所以这条分支是纵深防御，不是主路径。
    /// </summary>
    public bool Accepts(DeviceId candidate)
    {
        if (OpenToAnyone)
        {
            return true;
        }

        foreach (var device in Paired)
        {
            if (device.Matches(candidate))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>`--serve` 启动时打印的一行，让"这层到底开没开"在日志里可核对。</summary>
    public string Describe() => OpenToAnyone
        ? "TLS 层不校验证书来源（显式允许未配对设备）：未配对设备也能完成握手"
        : $"TLS 层只接受 {Paired.Length} 台已配对设备：未配对设备连握手都完不成";
}
