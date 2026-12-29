using FileSync.Core;

namespace FileSync.FullChain.Tests;

/// <summary>
/// 安全边界：连接准入（谁能握手）与共享授权（谁能读目录）是两层，各测：默认拒绝、
/// 白名单命中/不命中、短 id 匹配、显式放宽（allowUnpaired）、空集合绝不退化成放行。
/// </summary>
internal static class PolicyAndSecurityChecks
{
    public static void Run()
    {
        Suite.Section("安全·准入（PeerAdmission）矩阵");

        var a = MakeDevice(1);
        var b = MakeDevice(2);
        var textA = a.ToBase32();

        Suite.Check("准入默认 Closed：谁都不放行", !PeerAdmission.Closed.Accepts(a) && !PeerAdmission.Closed.Accepts(b));
        Suite.Check("空配置且未显式放宽：谁都不放行（没有\"空=放行\"退化）",
            !PeerAdmission.FromConfig(null, false).Accepts(a) && !PeerAdmission.FromConfig([], false).Accepts(a));

        var paired = PeerAdmission.FromConfig([textA], false);
        Suite.Check("已配对设备放行", paired.Accepts(a));
        Suite.Check("未列出的设备拒绝", !paired.Accepts(b));
        Suite.Check("已配对 1 台时 OpenToAnyone=false",
            paired.Paired.Length == 1 && !paired.OpenToAnyone);

        var open = PeerAdmission.FromConfig(null, true);
        Suite.Check("显式 allowUnpaired：未配对也放行",
            open.Accepts(a) && open.Accepts(b) && open.OpenToAnyone);

        var withBogus = PeerAdmission.FromConfig(["not-a-device", textA], false);
        Suite.Check("非法设备文本被忽略，其余仍生效",
            withBogus.Paired.Length == 1 && withBogus.Accepts(a) && !withBogus.Accepts(b));

        var shortA = a.Short.ToString("X16");
        var shortForm = PeerAdmission.FromConfig([shortA], false);
        Suite.Check("配置写 16 位短 id：能匹配完整 DeviceId",
            shortForm.Accepts(a) && !shortForm.Accepts(b));

        Suite.Section("安全·共享授权（SharePolicy）矩阵");

        var closed = SharePolicy.Closed.Decide(a);
        Suite.Check("Closed：拒绝且原因是 NotShared", !closed.Allowed && closed.Reason == ShareDenyReason.NotShared);

        var noDevice = SharePolicy.Resolve(ShareAccess.Read, [], [], allowUnpaired: false);
        Suite.Check("read + 空集合 + 未放宽 → HasNoAuthorizedDevice", noDevice.IsShared && noDevice.HasNoAuthorizedDevice);
        Suite.Check("该状态下 Decide 拒绝（NoTrustedDevices），不是放行",
            noDevice.Decide(a) is { Allowed: false, Reason: ShareDenyReason.NoTrustedDevices });

        var openRead = SharePolicy.Resolve(ShareAccess.Read, [], [], allowUnpaired: true);
        Suite.Check("read + 空集合 + 显式放宽 → 放行任意设备",
            openRead.IsOpenToAllPeers && openRead.Decide(a) is { Allowed: true, Level: ShareAccess.Read });

        var whitelisted = SharePolicy.Resolve(ShareAccess.Read, [a], [b]);
        Suite.Check("白名单优先于已配对：白名单内放行",
            whitelisted.Decide(a) is { Allowed: true, Level: ShareAccess.Read });
        Suite.Check("白名单优先于已配对：已配对但不在白名单仍拒绝",
            whitelisted.Decide(b) is { Allowed: false, Reason: ShareDenyReason.NotInWhitelist });

        var pairedOnly = SharePolicy.Resolve(ShareAccess.Read, [], [a]);
        Suite.Check("无白名单时回落到已配对设备", pairedOnly.Decide(a).Allowed && !pairedOnly.Decide(b).Allowed);

        var noneWithIds = SharePolicy.Resolve(ShareAccess.None, [a], [a]);
        Suite.Check("None 优先于一切：即使配对了也拒绝",
            noneWithIds.Decide(a) is { Allowed: false, Reason: ShareDenyReason.NotShared });

        var fromConfig = SharePolicy.FromConfig("read", null, [textA]);
        Suite.Check("FromConfig：access=read + 已配对 → 放行该设备",
            fromConfig.Decide(a).Allowed && !fromConfig.Decide(b).Allowed);

        var missingAccess = SharePolicy.FromConfig(null, null, [textA]);
        Suite.Check("FromConfig：access 缺省按 read（兼容老配置）", missingAccess.Decide(a).Allowed);

        Suite.Check("FromConfig：非法 access 文本 → Closed（保守，不静默放宽）",
            SharePolicy.FromConfig("full", null, [textA]) is { Access: ShareAccess.None });

        var explicitNone = SharePolicy.FromConfig("none", [textA], [textA]);
        Suite.Check("FromConfig：显式 none → Closed", !explicitNone.Decide(a).Allowed);

        Suite.Check("ToConfigString 与 TryParse 互逆",
            ShareAccesses.TryParse(openRead.ToConfigString(), out var parsedAccess) && parsedAccess == ShareAccess.Read);

        var shortWhitelist = SharePolicy.FromConfig("read", [shortA], null);
        Suite.Check("共享白名单写短 id：能匹配完整 DeviceId",
            shortWhitelist.Decide(a).Allowed && !shortWhitelist.Decide(b).Allowed);
    }

    internal static DeviceId MakeDevice(byte tag)
    {
        var sha = new byte[DeviceId.SizeBytes];
        for (var i = 0; i < sha.Length; i++)
        {
            sha[i] = (byte)(tag * 17 + i + 1);
        }

        return DeviceId.FromFingerprint(sha);
    }
}
