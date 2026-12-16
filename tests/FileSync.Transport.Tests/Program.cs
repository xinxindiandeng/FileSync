using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FileSync.Core;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
using FileSync.Transport;
using Google.Protobuf;

// TRAN-M01 自检：证书工厂、设备指纹、持久化，以及真实回环 TLS + 帧/能力交换。
var failures = 0;
var checks = 0;

void Check(string name, bool condition)
{
    checks++;
    if (condition)
    {
        Console.WriteLine($"  PASS  {name}");
        return;
    }

    failures++;
    Console.WriteLine($"  FAIL  {name}");
}

// ---------- 1. 证书工厂与设备指纹 ----------

using var certA = CertificateFactory.CreateSelfSigned("fsync-check-a", TimeSpan.FromDays(30));
using var certB = CertificateFactory.CreateSelfSigned("fsync-check-b", TimeSpan.FromDays(30));

Check("自签证书带私钥", certA.HasPrivateKey);
Check("公钥是 ECDSA P-256", certA.GetECDsaPublicKey()?.KeySize == 256);
Check("自签：subject = issuer", certA.Subject == certA.Issuer);
Check("有效期覆盖 validFor", certA.NotAfter > DateTime.Now.AddDays(29) && certA.NotAfter <= DateTime.Now.AddDays(31));

var idA = DeviceIdentity.DeriveDeviceId(certA);
var idB = DeviceIdentity.DeriveDeviceId(certB);
Check("DeviceId = SHA256(cert.RawData)", idA == DeviceId.FromFingerprint(SHA256.HashData(certA.RawData)));
Check("两台设备 ID 不同", idA != idB);
Check("指纹命中 → 放行", PinnedValidator.Validate(certA, idA));
Check("指纹不符 → 拒绝", !PinnedValidator.Validate(certA, idB));
Check("Base32 展示长度为 56", idA.ToBase32().Length == 56);

// ---------- 2. LoadOrCreate 持久化 ----------

var dir = Path.Combine(Path.GetTempPath(), "fsync-transport-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);

try
{
    var path = Path.Combine(dir, "identity.pfx");
    DeviceId persisted;

    using (var first = DeviceIdentity.LoadOrCreate(path))
    {
        persisted = first.Id;
        Check("LoadOrCreate 创建文件", File.Exists(path));
        Check("首次标记为重建", first.WasRecreated);
        Check("重建后的身份可用", PinnedValidator.Validate(first.Certificate, persisted));
    }

    using (var second = DeviceIdentity.LoadOrCreate(path))
    {
        Check("再次加载是同一身份", second.Id == persisted && !second.WasRecreated);
    }

    File.WriteAllBytes(path, [1, 2, 3, 4]);
    using (var third = DeviceIdentity.LoadOrCreate(path))
    {
        Check("文件损坏 → 重建", third.WasRecreated && third.Certificate.HasPrivateKey);
        Check("重建后身份已变化", third.Id != persisted);
    }

    // 并发首启：两个进程同时 LoadOrCreate（文件还不存在）。历史上共用 path+".tmp"，
    // 交错写坏文件后 Move 失败 → 一个进程启动失败。现在各写唯一临时文件，后到者赢。
    var racePath = Path.Combine(dir, "race.pfx");
    var races = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
    {
        var identity = DeviceIdentity.LoadOrCreate(racePath);
        using (identity)
        {
            return identity.Id;
        }
    })));

    Check("8 路并发首启全部成功", races.All(id => id != default));
    // 幸存文件 = 最后完成 Move 的那份身份，属于任一参与者即算完整。
    Check("并发后文件完整可加载",
        DeviceIdentity.LoadOrCreate(racePath) is { WasRecreated: false } survivor && races.Contains(survivor.Id));

    // 暂时被别人独占：杀毒/索引器在扫刚写出来的 .pfx，或另一个实例正在改名。
    // 这类占用是毫秒级瞬态，重试应当跨过去。以前这里第一次读就抛 IOException，
    // 于是"良性竞争"偶尔变成"进程启动失败"（2026-11-26 run-all 高负载时红过一次，exit=127）。
    // 用确定性构造代替"靠运气撞时间窗"：外部句柄 20 ms 后释放，重试预算 15+30+45 ms 足够。
    var lockedPath = Path.Combine(dir, "locked.pfx");
    File.WriteAllBytes(lockedPath, [0x00]);
    var holder = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    var release = Task.Run(async () =>
    {
        await Task.Delay(20);
        holder.Dispose();
    });

    try
    {
        using var recovered = DeviceIdentity.LoadOrCreate(lockedPath);
        Check("短暂被独占后重试成功", recovered.Certificate.HasPrivateKey);
    }
    catch (IOException)
    {
        Check("短暂被独占后重试成功", false);
    }

    await release;
}
finally
{
    Directory.Delete(dir, recursive: true);
}

// ---------- 3. 回环 TLS 握手 + 证书固定 ----------

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

var clientHello = new Hello
{
    DeviceName = "check-a",
    ClientName = "fsync",
    ClientVersion = "0.0.0",
    ProtoVersion = 1,
    Capabilities = { "cdc-v1", "versions", "e2e-relay" },
};

var serverHello = new Hello
{
    DeviceName = "check-b",
    ClientName = "fsync",
    ClientVersion = "0.0.0",
    ProtoVersion = 2,
    Capabilities = { "cdc-v1", "zstd" },
};

var ok = await TlsExchangeAsync(certA, idA, clientHello, serverHello, timeout.Token);
Check("指纹正确 → TLS 握手成功", ok.Client && ok.Server);
if (!ok.Client || !ok.Server)
{
    Console.WriteLine($"  detail  client={ok.ClientError ?? "ok"} | server={ok.ServerError ?? "ok"}");
}
// macOS 的 SecureTransport 最高只到 TLS 1.2（审计 §57），其余平台必须选到 1.3。
var expectedProtocol = OperatingSystem.IsMacOS() ? SslProtocols.Tls12 : SslProtocols.Tls13;
Check($"协商到 {expectedProtocol}", ok.Protocol == expectedProtocol);
Check("对端 Hello 收到", ok.Reply?.DeviceName == "check-b");
Check("Hello 版本字段原样传递", ok.Reply?.ProtoVersion == 2);

var local = CapabilitySet.Parse(clientHello.Capabilities);
var remote = CapabilitySet.Parse(ok.Reply is { } reply ? reply.Capabilities : Array.Empty<string>());
var common = local.Intersect(remote);
Check("能力交集只保留双方都有的", common.Count == 1 && common.Contains(Capability.CdcV1));
Check("单方能力被排除", !common.Contains(Capability.ZstdBlocks) && !common.Contains(Capability.VersionStore));
Check("E2E 单方要求 → 拒绝连接",
    CapabilityPolicy.Decide(Capability.E2eRelay, local: true, remote: false) == CapabilityDecision.RejectConnection);

var rejected = await TlsExchangeAsync(certA, idB, clientHello, serverHello, timeout.Token);
Check("指纹不符 → 客户端握手失败", !rejected.Client);
Check("指纹不符 → 服务端也断开", !rejected.Server);

// ---------- 4. TRAN-M02 连接 ----------

using var identityA = new DeviceIdentity(CertificateFactory.CreateSelfSigned("fsync-conn-a", TimeSpan.FromDays(30)));
using var identityB = new DeviceIdentity(CertificateFactory.CreateSelfSigned("fsync-conn-b", TimeSpan.FromDays(30)));

using var server = new PeerConnector(
    identityA,
    CapabilitySet.Parse(["cdc-v1", "versions"]),
    new IPEndPoint(IPAddress.Loopback, 0));
using var client = new PeerConnector(
    identityB,
    CapabilitySet.Parse(["cdc-v1", "zstd"]),
    new IPEndPoint(IPAddress.Loopback, 0));

var serverPoint = new IPEndPoint(IPAddress.Loopback, server.Port);

var acceptTask = server.AcceptAsync(peer => peer == identityB.Id, timeout.Token).AsTask();
var dial = await client.DialAsync(serverPoint, identityA.Id, timeout.Token);
var accepted = await acceptTask;

Check("拨号握手成功", dial.IsConnected);
Check("接受握手成功", accepted.IsConnected);
Check("拨号侧 PeerId = 服务端", dial.Connection?.PeerId == identityA.Id);
Check("接受侧 PeerId = 客户端", accepted.Connection?.PeerId == identityB.Id);

// 握手失败时后面的 SendAsync / 读循环都会 NRE，把"失败"变成"进程崩溃"（exit 134），
// 日志里只剩一条空指针，看不出真正原因。这里直接收场，让失败原因留在上面几行。
if (dial.Connection is null || accepted.Connection is null)
{
    Console.WriteLine($"握手未建立，跳过后续连接测试：失败 {failures}/{checks} 项");
    return failures == 0 ? 0 : 1;
}

var negotiated = dial.Connection.Capabilities;
Check("双方能力交集", negotiated.Count == 1 && negotiated.Contains(Capability.CdcV1));
Check("单方能力不进交集", !negotiated.Contains(Capability.ZstdBlocks) && !negotiated.Contains(Capability.VersionStore));

var receivedNonce = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
var receiveLoop = accepted.Connection!.RunReceiveLoopAsync(
    (type, flags, payload) =>
    {
        if (type == FrameType.Ping)
        {
            receivedNonce.TrySetResult(Ping.Parser.ParseFrom(payload.Span).Nonce);
        }

        return ValueTask.CompletedTask;
    },
    timeout.Token).AsTask();

Check("SendAsync 入队成功", await dial.Connection.SendAsync(new Ping { Nonce = 42 }, timeout.Token));
Check("对端收到 Ping", await receivedNonce.Task.WaitAsync(TimeSpan.FromSeconds(5)) == 42);

await dial.Connection.DisposeAsync();
Check("断开后 SendAsync → false", !await dial.Connection.SendAsync(new Ping(), CancellationToken.None));
Check("读循环在对端断开后结束", await receiveLoop != FrameReadResult.Ok);
await accepted.Connection.DisposeAsync();

// TOCTOU 回归：SendAsync 返回 true 后立即关闭连接，已入队的帧必须仍被写泵冲完——
// 对端"先收到 Ping，再见 EOF"，而不是随取消被静默丢弃直接 EOF。
using var lateCts = new CancellationTokenSource(TimeSpan.FromSeconds(30)); // 独立 CTS：前面的测试已把 timeout 耗到过期
var lateAccept = server.AcceptAsync(_ => true, lateCts.Token).AsTask();
var lateDial = await client.DialAsync(serverPoint, identityA.Id, lateCts.Token);
var lateAccepted = await lateAccept;

var lateNonce = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
var lateLoop = lateAccepted.Connection!.RunReceiveLoopAsync((type, flags, payload) =>
{
    if (type == FrameType.Ping)
    {
        lateNonce.TrySetResult(Ping.Parser.ParseFrom(payload.Span).Nonce);
    }

    return ValueTask.CompletedTask;
}, lateCts.Token).AsTask();

Check("关闭前入队成功", await lateDial.Connection!.SendAsync(new Ping { Nonce = 7 }, lateCts.Token));
await lateDial.Connection.DisposeAsync(); // 取消写泵 → 冲完残留帧 → 才关 socket

Check("关闭后对端仍收到已入队的 Ping", await lateNonce.Task.WaitAsync(TimeSpan.FromSeconds(5)) == 7);
Check("对端随后才见 EOF", await lateLoop == FrameReadResult.Eof);
await lateAccepted.Connection.DisposeAsync();

// 处理一条帧时抛异常（典型：帧内容解不出来）**只该结束这条连接**。
// 以前异常会穿出 RunReceiveLoopAsync —— 服务端是"接受下一条连接"的循环，
// 于是一条坏帧就能把常驻的 --serve 一起带走。这里同时断言两件事：
// ① 读循环用 Malformed 收场而不是把异常抛给调用方；② 服务端还能接下一连接。
using var faultCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var faultAccept = server.AcceptAsync(_ => true, faultCts.Token).AsTask();
var faultDial = await client.DialAsync(serverPoint, identityA.Id, faultCts.Token);
var faultAccepted = await faultAccept;

var faultLoop = faultAccepted.Connection!.RunReceiveLoopAsync(
    (_, _, _) => { throw new InvalidOperationException("帧内容解不出来"); },
    faultCts.Token).AsTask();

await faultDial.Connection!.SendAsync(new Ping { Nonce = 1 }, faultCts.Token);

FrameReadResult faultResult;
try
{
    faultResult = await faultLoop;
}
catch (InvalidOperationException)
{
    // 旧行为：异常穿出读循环。落到这里就是"一条坏帧能停掉服务"的那条路。
    faultResult = FrameReadResult.Ok;
}

Check("处理帧抛异常 → 读循环以 Malformed 收场", faultResult == FrameReadResult.Malformed);
await faultDial.Connection.DisposeAsync();

// 反向证明：不是"连接坏了就不能再用" —— 同一个服务端必须还能接受新连接。
var afterFaultAccept = server.AcceptAsync(_ => true, faultCts.Token).AsTask();
var afterFaultDial = await client.DialAsync(serverPoint, identityA.Id, faultCts.Token);
var afterFaultAccepted = await afterFaultAccept;
Check("坏帧之后服务端仍能接受新连接", afterFaultDial.IsConnected && afterFaultAccepted.IsConnected);
await afterFaultDial.Connection!.DisposeAsync();
await afterFaultAccepted.Connection!.DisposeAsync();

// 指纹不符：拨号侧固定的是错误身份。
var wrongAccept = server.AcceptAsync(_ => true, timeout.Token).AsTask();
var wrongDial = await client.DialAsync(serverPoint, identityB.Id, timeout.Token);
Check("指纹不符 → 拨号侧 IdentityMismatch", wrongDial.Outcome == ConnectOutcome.IdentityMismatch);
Check("指纹不符 → 服务端不建立连接", !(await wrongAccept).IsConnected);

// 非白名单客户端：服务端在 TLS 回调里直接拒绝。
var untrustedAccept = server.AcceptAsync(_ => false, timeout.Token).AsTask();
var untrustedDial = await client.DialAsync(serverPoint, identityA.Id, timeout.Token);
var untrustedAcceptResult = await untrustedAccept;
Check("非白名单 → 拨号侧未建立连接", !untrustedDial.IsConnected);
Check("非白名单 → 接受侧 IdentityMismatch", untrustedAcceptResult.Outcome == ConnectOutcome.IdentityMismatch);

// 拒绝要能说出"拒的是谁"：否则服务端日志只剩一句 IdentityMismatch，与网络故障无从区分。
Check("非白名单 → 接受侧记下被拒身份（RejectedPeer）",
    untrustedAcceptResult.RejectedPeer is { } refusedPeer && refusedPeer == identityB.Id);

// Hello 协议版本不兼容：看到 99 的一方必须拒绝。
var oddHello = new Hello { DeviceName = "odd", ClientName = "fsync", ClientVersion = "0.0.1", ProtoVersion = 99 };
oddHello.Capabilities.Add("cdc-v1");

using var oddServer = new PeerConnector(identityA, oddHello, new IPEndPoint(IPAddress.Loopback, 0));
var oddAccept = oddServer.AcceptAsync(_ => true, timeout.Token).AsTask();
var oddDial = await client.DialAsync(
    new IPEndPoint(IPAddress.Loopback, oddServer.Port), identityA.Id, timeout.Token);
Check("服务端版本过高 → 拨号侧 ProtocolMismatch", oddDial.Outcome == ConnectOutcome.ProtocolMismatch);
if ((await oddAccept).Connection is { } oddPeer)
{
    await oddPeer.DisposeAsync();
}

using var oddClient = new PeerConnector(identityB, oddHello, new IPEndPoint(IPAddress.Loopback, 0));
var normalAccept = server.AcceptAsync(_ => true, timeout.Token).AsTask();
var oddClientDial = await oddClient.DialAsync(serverPoint, identityA.Id, timeout.Token);
Check("客户端版本过高 → 接受侧 ProtocolMismatch",
    (await normalAccept).Outcome == ConnectOutcome.ProtocolMismatch);
if (oddClientDial.Connection is { } dead)
{
    await dead.DisposeAsync();
}

// ---------- 5. 限速与信用窗口（TRAN-M04 / TRAN-M03）----------

var unlimited = new TokenBucket(bytesPerSecond: 0);
Check("不限速：IsUnlimited 且 TryConsume 恒真", unlimited.IsUnlimited && unlimited.TryConsume(1 << 30));

var limited = new TokenBucket(bytesPerSecond: 1000, capacity: 1000);
Check("限速：首轮可取满容量", limited.TryConsume(1000));
Check("限速：额度耗尽立即拒绝", !limited.TryConsume(1));
Check("限速：Cost 给出接近 1s 的等待", limited.Cost(1000) >= TimeSpan.FromSeconds(0.9));
limited.UpdateRate(0);
Check("UpdateRate(0) → 恢复不限速", limited.IsUnlimited && limited.TryConsume(1 << 20));

using (var credits = new CreditWindow(2))
{
    var c1 = await credits.AcquireAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
    var c2 = await credits.AcquireAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
    var c3 = await credits.AcquireAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
    Check("信用窗口：取满后超时 → false", c1 && c2 && !c3 && credits.InFlight == 2);

    credits.Release();
    Check("信用窗口：归还后可再取", await credits.AcquireAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None));

    credits.Release();
    credits.Release();
    var overReleased = false;
    try
    {
        credits.Release();
    }
    catch (InvalidOperationException)
    {
        overReleased = true;
    }

    Check("信用窗口：多释放 → InvalidOperationException", overReleased);
}

// ---------- 6. 块流水线：成功 / hash 不符 / 超时 / Unavailable ----------

using var pipeServerSide = new PeerConnector(identityA, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));
using var pipeClientSide = new PeerConnector(identityB, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));

var pipeAccept = pipeServerSide.AcceptAsync(peer => peer == identityB.Id, timeout.Token).AsTask();
var pipeDial = await pipeClientSide.DialAsync(new IPEndPoint(IPAddress.Loopback, pipeServerSide.Port), identityA.Id, timeout.Token);
var pipeAccepted = await pipeAccept;
var pipeConn = pipeDial.Connection!;
var serving = pipeAccepted.Connection!;

var blockBytes = Encoding.UTF8.GetBytes("abcd");
var blockHash = BlockHasher.Compute(blockBytes);
var blockHashBytes = new byte[BlockHash.SizeBytes];
blockHash.WriteTo(blockHashBytes);
var staleVersion = FileVersion.Encode(new FileVersion(VersionVector.Empty.Increment(9), 0));

// 假服务端发**裸帧**（新格式）：这条路径与生产服务端的 HandleBlockAsync 出口一致。
// 旧 protobuf 格式由后面的"兼容分支"用例单独覆盖。
var serveBlocks = serving.RunReceiveLoopAsync(
    async (type, flags, payload) =>
    {
        if (type != FrameType.Request)
        {
            return;
        }

        var request = BlockRequest.Parser.ParseFrom(payload.Span);
        if (request.BlockIdx == 0)
        {
            var blockPayload = BlockPayload.Copy(blockBytes, blockHash);
            await serving.SendBlockAsync(
                new BlockFrameHeader
                {
                    RequestId = request.Id,
                    Size = blockBytes.Length,
                    Status = BlockFrameStatus.Ok,
                    Hash = blockHash,
                },
                blockPayload.Data,
                blockPayload,
                timeout.Token);
            return;
        }

        if (request.BlockIdx == 7)
        {
            await serving.SendBlockAsync(
                new BlockFrameHeader
                {
                    RequestId = request.Id,
                    Status = BlockFrameStatus.Unavailable,
                    CurrentVersion = staleVersion,
                },
                default,
                owner: null,
                timeout.Token);
        }

        // 其余下标故意不回：用来验证"超时"这一条路径。
    },
    timeout.Token).AsTask();

using var pipeline = new BlockPipeline(pipeConn, credits: 2, timeout: TimeSpan.FromMilliseconds(400));

// 流水线的响应由**读循环**投递，没有它所有请求都会超时 —— 这正是生产代码里
// "起连接 → 起读循环 → 再发请求"的顺序要求。
var pipeLoop = pipeConn.RunReceiveLoopAsync(
    (type, flags, payload) =>
    {
        pipeline.OnFrame(type, flags, payload);
        return ValueTask.CompletedTask;
    },
    timeout.Token).AsTask();

var fetched = await pipeline.RequestAsync(
    new BlockRequest { Folder = "tree", Path = "a.txt", BlockIdx = 0, Hash = ByteString.CopyFrom(blockHashBytes) },
    timeout.Token);
Check("块流水线：到货 + hash 校验通过", fetched.IsOk && fetched.Payload!.Length == blockBytes.Length);
fetched.Payload?.Dispose();

var wrongHash = new byte[BlockHash.SizeBytes];
BlockHasher.Compute(Encoding.UTF8.GetBytes("zzzz")).WriteTo(wrongHash);
var corrupt = await pipeline.RequestAsync(
    new BlockRequest { Folder = "tree", Path = "a.txt", BlockIdx = 0, Hash = ByteString.CopyFrom(wrongHash) },
    timeout.Token);
Check("块流水线：hash 不符 → PeerError（不采信对端声明）", corrupt.Status == BlockFetchStatus.PeerError);

var timedOut = await pipeline.RequestAsync(
    new BlockRequest { Folder = "tree", Path = "a.txt", BlockIdx = 1 },
    timeout.Token);
Check("块流水线：对端不回 → Timeout", timedOut.Status == BlockFetchStatus.Timeout);

var unavailable = await pipeline.RequestAsync(
    new BlockRequest { Folder = "tree", Path = "a.txt", BlockIdx = 7 },
    timeout.Token);
Check("块流水线：Unavailable 带上对端当前版本", unavailable.Status == BlockFetchStatus.Unavailable
    && unavailable.CurrentVersion is not null);

await pipeConn.DisposeAsync();
await serving.DisposeAsync();

// ---------- 6a2. 兼容分支：旧服务端仍发 protobuf，客户端必须照旧读懂 ----------
// 这是"客户端双读"这件事的**唯一证据**。没有它，兼容分支就是一段没人走过、
// 等真要回滚发送端时才发现早就坏了的代码 —— 而那时它坏了，表现是"块全部 PeerError"。
using var oldServer = new PeerConnector(identityA, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));
using var oldClient = new PeerConnector(identityB, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));
using var oldCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

var oldAccept = oldServer.AcceptAsync(peer => peer == identityB.Id, oldCts.Token).AsTask();
var oldDial = await oldClient.DialAsync(new IPEndPoint(IPAddress.Loopback, oldServer.Port), identityA.Id, oldCts.Token);
var oldAccepted = await oldAccept;
var oldConn = oldDial.Connection!;
var oldServing = oldAccepted.Connection!;

var oldServeLoop = oldServing.RunReceiveLoopAsync(
    async (type, flags, payload) =>
    {
        if (type != FrameType.Request)
        {
            return;
        }

        var request = BlockRequest.Parser.ParseFrom(payload.Span);

        // 刻意不带 FrameFlags.RawBlock：这就是旧服务端的线上形状。
        await oldServing.SendAsync(new BlockData
        {
            Id = request.Id,
            Size = (uint)blockBytes.Length,
            Data = ByteString.CopyFrom(blockBytes),
            Hash = ByteString.CopyFrom(blockHashBytes),
        }, oldCts.Token);
    },
    oldCts.Token).AsTask();

using var oldPipeline = new BlockPipeline(oldConn, credits: 2, timeout: TimeSpan.FromSeconds(10));
var oldLoop = oldConn.RunReceiveLoopAsync(
    (type, flags, payload) =>
    {
        oldPipeline.OnFrame(type, flags, payload);
        return ValueTask.CompletedTask;
    },
    oldCts.Token).AsTask();

var legacy = await oldPipeline.RequestAsync(
    new BlockRequest { Folder = "tree", Path = "a.txt", BlockIdx = 0, Hash = ByteString.CopyFrom(blockHashBytes) },
    oldCts.Token);
Check("旧 protobuf 块响应仍可读（双读的兼容分支）",
    legacy.IsOk && legacy.Payload!.Length == blockBytes.Length);
legacy.Payload?.Dispose();

await oldConn.DisposeAsync();
await oldServing.DisposeAsync();

// ---------- 6b. 断线：在途请求必须在毫秒级判红，而不是等满超时 ----------
// 这是 P1-3 的验收：对端进程被杀/网线拔掉时，原来每个在途块都要各自等满 30 s，
// 1000 块的文件最坏约一小时才报第一个错（用户看到的是"卡住不动"）。

using var dropServer = new PeerConnector(identityA, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));
using var dropClient = new PeerConnector(identityB, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));

var dropAccept = dropServer.AcceptAsync(peer => peer == identityB.Id, timeout.Token).AsTask();
var dropDial = await dropClient.DialAsync(new IPEndPoint(IPAddress.Loopback, dropServer.Port), identityA.Id, timeout.Token);
var dropAccepted = await dropAccept;
var dropConn = dropDial.Connection!;
var dropServing = dropAccepted.Connection!;

// 服务端故意什么都不回：只有"连接没了"能救这个请求（不是"对端给了块"，也不是"超时"）。
var dropServeLoop = dropServing.RunReceiveLoopAsync((_, _, _) => ValueTask.CompletedTask, timeout.Token).AsTask();

using var dropPipeline = new BlockPipeline(dropConn, credits: 4, timeout: TimeSpan.FromSeconds(30));
var dropLoop = dropConn.RunReceiveLoopAsync(
    (type, flags, payload) =>
    {
        dropPipeline.OnFrame(type, flags, payload);
        return ValueTask.CompletedTask;
    },
    timeout.Token).AsTask();

var pendingBlock = dropPipeline.RequestAsync(
    new BlockRequest { Folder = "tree", Path = "a.txt", BlockIdx = 3 },
    CancellationToken.None).AsTask();

// 让请求真的发出去、进入在途状态，否则测的是"还没发就断了"。
await Task.Delay(150);

// 本地 Dispose（区别于对端断线）：在途请求必须安静地以 Cancelled 结束。
// 旧实现在 Dispose 里释放信用信号量，在途请求的 finally 再 Release() 会抛 ObjectDisposedException ——
// 那条异常会从 RequestAsync 冒出来，违背"不抛"的契约。
using var localPipeline = new BlockPipeline(dropConn, credits: 4, timeout: TimeSpan.FromSeconds(30));
var localPending = localPipeline.RequestAsync(
    new BlockRequest { Folder = "tree", Path = "a.txt", BlockIdx = 4 },
    CancellationToken.None).AsTask();
await Task.Delay(150);
localPipeline.Dispose();

var locallyClosed = true;
var localStatus = BlockFetchStatus.PeerError;
try
{
    localStatus = (await localPending).Status;
}
catch (ObjectDisposedException)
{
    locallyClosed = false;
}

Check("本地 Dispose：在途块判 Cancelled 且不抛 ObjectDisposedException",
    locallyClosed && localStatus == BlockFetchStatus.Cancelled);

var stopwatch = System.Diagnostics.Stopwatch.StartNew();
await dropServing.DisposeAsync();
var dropped = await pendingBlock;
stopwatch.Stop();

Check("断线：在途块立刻判 PeerError（不是 Timeout）", dropped.Status == BlockFetchStatus.PeerError);
Check($"断线：{stopwatch.ElapsedMilliseconds} ms 返回（超时是 30 s）",
    stopwatch.Elapsed < TimeSpan.FromSeconds(1));
Check("断线：失败后不留下在途请求（窗口不被泄漏）", dropPipeline.InFlight == 0);

// 套接字选项：设不生效不会报错，只会慢 —— 所以只能读回来断言。
Check("socket：NoDelay 已开（否则每帧白等一个 Nagle 窗口）", dropConn.Socket.NoDelay);
Check("socket：KeepAlive 已开（半开连接才可能被内核发现）",
    Convert.ToInt32(
        dropConn.Socket.Client.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive),
        System.Globalization.CultureInfo.InvariantCulture) != 0);

await dropConn.DisposeAsync();
await pipeLoop;
await serveBlocks;

Console.WriteLine(failures == 0 ? $"全部通过：{checks} 项" : $"失败 {failures}/{checks} 项");
return failures == 0 ? 0 : 1;

static async Task WriteHelloAsync(PipeWriter writer, Hello hello, CancellationToken ct)
{
    var payload = new ArrayBufferWriter<byte>();
    Google.Protobuf.MessageExtensions.WriteTo(hello, payload);
    await new FrameWriter().WriteAsync(writer, FrameType.Hello, payload.WrittenMemory, FrameFlags.None, ct);
}

static async Task<Hello?> ReadHelloAsync(PipeReader reader, CancellationToken ct)
{
    using var buffer = MemoryPool<byte>.Shared.Rent(FrameWriter.MaxFrameBytes);
    var frameReader = new FrameReader();
    if (await frameReader.ReadAsync(reader, buffer, ct) != FrameReadResult.Ok)
    {
        return null;
    }

    return Hello.Parser.ParseFrom(buffer.Memory.Span[..frameReader.LastHeader.Length]);
}

// 一次完整往返：服务端验客户端 Hello，客户端验服务端 Hello。
async Task<TlsExchangeResult> TlsExchangeAsync(
    X509Certificate2 serverCert,
    DeviceId expected,
    Hello fromClient,
    Hello fromServer,
    CancellationToken ct)
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;

    var serverError = default(string);
    var serverTask = Task.Run(async () =>
    {
        try
        {
            using var tcp = await listener.AcceptTcpClientAsync(ct);
            using var ssl = new SslStream(tcp.GetStream());
            await ssl.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCert,
                    EnabledSslProtocols = PeerConnector.AllowedProtocols,
                },
                ct);

            var reader = PipeReader.Create(ssl, new StreamPipeReaderOptions(leaveOpen: true));
            var writer = PipeWriter.Create(ssl, new StreamPipeWriterOptions(leaveOpen: true));

            var hello = await ReadHelloAsync(reader, ct);
            if (hello?.DeviceName != fromClient.DeviceName)
            {
                return false;
            }

            await WriteHelloAsync(writer, fromServer, ct);
            return true;
        }
        catch (Exception ex)
        {
            serverError = Describe(ex);
            return false;
        }
    });

    Hello? reply = null;
    var clientOk = false;
    var clientError = default(string);
    var protocol = SslProtocols.None;

    try
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
        using var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            PinnedValidator.CreateCallback(expected));

        await ssl.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = PeerConnector.AllowedProtocols,
            },
            ct);

        var reader = PipeReader.Create(ssl, new StreamPipeReaderOptions(leaveOpen: true));
        var writer = PipeWriter.Create(ssl, new StreamPipeWriterOptions(leaveOpen: true));

        await WriteHelloAsync(writer, fromClient, ct);
        reply = await ReadHelloAsync(reader, ct);
        protocol = ssl.SslProtocol;
        clientOk = true;
    }
    catch (Exception ex)
    {
        clientError = Describe(ex);
        clientOk = false;
    }

    var serverOk = await serverTask;
    return new TlsExchangeResult(clientOk, serverOk, protocol, reply, clientError, serverError);
}

// 异常链逐层展开：macOS/Linux 上 TLS 失败的原因常常只在 InnerException 里。
static string Describe(Exception ex) =>
    ex.InnerException is { } inner
        ? $"{ex.GetType().Name}: {ex.Message} <- {Describe(inner)}"
        : $"{ex.GetType().Name}: {ex.Message}";

internal readonly record struct TlsExchangeResult(
    bool Client,
    bool Server,
    SslProtocols Protocol,
    Hello? Reply,
    string? ClientError,
    string? ServerError);
