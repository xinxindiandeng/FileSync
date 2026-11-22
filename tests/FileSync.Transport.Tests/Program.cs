using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FileSync.Core;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
using FileSync.Transport;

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
Check("协商到 TLS 1.3", ok.Protocol == SslProtocols.Tls13);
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

var negotiated = dial.Connection!.Capabilities;
Check("双方能力交集", negotiated.Count == 1 && negotiated.Contains(Capability.CdcV1));
Check("单方能力不进交集", !negotiated.Contains(Capability.ZstdBlocks) && !negotiated.Contains(Capability.VersionStore));

var receivedNonce = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
var receiveLoop = accepted.Connection!.RunReceiveLoopAsync(
    (type, payload) =>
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
                    EnabledSslProtocols = SslProtocols.Tls13,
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
        catch (Exception)
        {
            return false;
        }
    });

    Hello? reply = null;
    var clientOk = false;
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
                EnabledSslProtocols = SslProtocols.Tls13,
            },
            ct);

        var reader = PipeReader.Create(ssl, new StreamPipeReaderOptions(leaveOpen: true));
        var writer = PipeWriter.Create(ssl, new StreamPipeWriterOptions(leaveOpen: true));

        await WriteHelloAsync(writer, fromClient, ct);
        reply = await ReadHelloAsync(reader, ct);
        protocol = ssl.SslProtocol;
        clientOk = true;
    }
    catch (Exception)
    {
        clientOk = false;
    }

    var serverOk = await serverTask;
    return new TlsExchangeResult(clientOk, serverOk, protocol, reply);
}

internal readonly record struct TlsExchangeResult(
    bool Client,
    bool Server,
    SslProtocols Protocol,
    Hello? Reply);
