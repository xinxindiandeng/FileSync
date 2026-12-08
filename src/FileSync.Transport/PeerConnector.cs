using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using FileSync.Core;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
using Google.Protobuf;

namespace FileSync.Transport;

/// <summary>拨号/接受的预期失败（TRAN-M02）。失败不抛异常。</summary>
public enum ConnectOutcome
{
    Connected,
    Timeout,
    Refused,
    IdentityMismatch,
    ProtocolMismatch,
    Cancelled,
}

/// <summary>
/// 连接结果：失败时 <see cref="Connection"/> 为 null，<see cref="Outcome"/> 说明原因。
///
/// <see cref="RejectedPeer"/> 只在接受侧有意义：TLS 回调**明确**拒掉了某个身份时填上它。
/// 为 null 表示"没走到身份判定就失败了"（超时、对端不给证书、协议不符）。有值才能把拒绝
/// 写清是谁 —— 否则日志只剩一句"接受连接失败：IdentityMismatch"，与网络故障无从区分。
/// </summary>
public readonly record struct ConnectResult(
    ConnectOutcome Outcome,
    PeerConnection? Connection,
    DeviceId? RejectedPeer = null)
{
    public bool IsConnected => Connection is not null;
}

/// <summary>
/// 拨号与接受（TRAN-M02）。谁拨号由 DeviceId 较小方决定（架构 §7.4），这里只提供动作。
/// 监听端口默认 22000；测试传 <c>0</c> 拿系统分配端口。
/// </summary>
public sealed class PeerConnector : IDisposable
{
    public const int DefaultPort = 22000;

    /// <summary>拨号总超时（TCP 连接 + TLS + Hello）。</summary>
    public static readonly TimeSpan DialTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 允许的 TLS 版本：优先协商 1.3，接受 1.2 兜底。macOS 的 .NET TLS 栈（Apple SecureTransport）
    /// 最高只到 1.2，只开 1.3 会直接 <see cref="PlatformNotSupportedException"/>（审计 §57/§58）。
    /// 放开 1.2 不降低信任边界：双方都不看 CA，只在 <see cref="PinnedValidator"/> 里比对证书指纹，
    /// 降级握手同样过不了指纹校验。
    /// </summary>
    public const SslProtocols AllowedProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;

    private readonly DeviceIdentity _identity;
    private readonly Hello _localHello;
    private readonly TcpListener _listener;

    public PeerConnector(
        DeviceIdentity identity,
        CapabilitySet capabilities,
        IPEndPoint? listen = null,
        string? deviceName = null)
        : this(identity, BuildHello(identity, capabilities, deviceName), listen)
    {
    }

    /// <summary>测试用：自定义 Hello（覆盖协议版本不兼容）。</summary>
    internal PeerConnector(DeviceIdentity identity, Hello localHello, IPEndPoint? listen)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(localHello);

        _identity = identity;
        _localHello = localHello;
        _listener = new TcpListener(listen ?? new IPEndPoint(IPAddress.Any, DefaultPort));
        _listener.Start();
    }

    public IPEndPoint ListenEndPoint => (IPEndPoint)_listener.LocalEndpoint;

    public int Port => ListenEndPoint.Port;

    /// <summary>
    /// 拨号并完成 TLS（固定 <paramref name="expected"/> 指纹）+ Hello 握手。
    /// 失败返回 <see cref="ConnectOutcome"/>，不抛。
    /// </summary>
    public async ValueTask<ConnectResult> DialAsync(IPEndPoint endpoint, DeviceId expected, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(DialTimeout);

        var tcp = new TcpClient();
        PeerConnection? connection = null;
        SslStream? ssl = null;

        try
        {
            await tcp.ConnectAsync(endpoint, deadline.Token).ConfigureAwait(false);
            ConfigureSocket(tcp);

            ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                PinnedValidator.CreateCallback(expected));

            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = "fsync",
                    EnabledSslProtocols = AllowedProtocols,
                    ClientCertificates = new X509CertificateCollection { _identity.Certificate },
                },
                deadline.Token).ConfigureAwait(false);

            // 校验回调已固定指纹；这里再取一次是为了拿到可展示的 PeerId，也防回调被绕过。
            if (ssl.RemoteCertificate is not X509Certificate2 remote
                || DeviceIdentity.DeriveDeviceId(remote) != expected)
            {
                ssl.Dispose();
                return Fail(ConnectOutcome.IdentityMismatch);
            }

            connection = new PeerConnection(ssl, tcp, expected);
            ssl = null; // 流所有权已交给连接，失败清理时不得再 Dispose。
            var outcome = await connection.HandshakeAsync(_localHello, deadline.Token).ConfigureAwait(false);
            if (outcome != ConnectOutcome.Connected)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                return Fail(outcome);
            }

            return new ConnectResult(ConnectOutcome.Connected, connection);
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                ssl?.Dispose();
                tcp.Dispose();
            }

            return Fail(MapFailure(ex, ct.IsCancellationRequested));
        }
    }

    /// <summary>
    /// 接受一条入站连接。<paramref name="isTrusted"/> 为 null 表示任意对端证书都接受，
    /// 由调用方在拿到 <see cref="PeerConnection.PeerId"/> 后自行决定去留；传入谓词则在 TLS 回调内拒绝。
    ///
    /// **产品代码不应再传 null**：那等于让未配对设备完成握手。传谓词后，被拒的对端身份会
    /// 出现在 <see cref="ConnectResult.RejectedPeer"/> 里，供调用方写进日志。
    /// </summary>
    public async ValueTask<ConnectResult> AcceptAsync(Func<DeviceId, bool>? isTrusted, CancellationToken ct)
    {
        TcpClient tcp;
        try
        {
            tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            return Fail(ConnectOutcome.Cancelled);
        }

        PeerConnection? connection = null;
        SslStream? ssl = null;

        // 回调里拒掉的是谁：只在"判定为不信任"时赋值，供失败路径写日志。
        DeviceId? rejected = null;

        try
        {
            ConfigureSocket(tcp);
            ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);

            // 握手超时：对端连上却不发 TLS 数据时会永久占住 accept 调用方，所以必须自己限时。
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(DialTimeout);

            await ssl.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = _identity.Certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = AllowedProtocols,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    {
                        if (certificate is not X509Certificate2 cert)
                        {
                            return false;
                        }

                        if (isTrusted is null)
                        {
                            return true;
                        }

                        var candidate = DeviceIdentity.DeriveDeviceId(cert);
                        if (isTrusted(candidate))
                        {
                            return true;
                        }

                        // 这里返回 false = 握手失败，对端拿不到任何应用层理由。
                        // 记住是谁，调用方才能在日志里写出来（否则只剩 IdentityMismatch）。
                        rejected = candidate;
                        return false;
                    },
                },
                handshakeCts.Token).ConfigureAwait(false);

            if (ssl.RemoteCertificate is not X509Certificate2 remote)
            {
                ssl.Dispose();
                return Fail(ConnectOutcome.IdentityMismatch);
            }

            var peerId = DeviceIdentity.DeriveDeviceId(remote);
            connection = new PeerConnection(ssl, tcp, peerId);
            ssl = null; // 流所有权已交给连接，失败清理时不得再 Dispose。

            // Hello 也必须限时：对端完成 TLS 后不发 Hello 会永久卡住串行 accept 循环。
            var outcome = await connection.HandshakeAsync(_localHello, handshakeCts.Token).ConfigureAwait(false);
            if (outcome != ConnectOutcome.Connected)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                return Fail(outcome);
            }

            return new ConnectResult(ConnectOutcome.Connected, connection);
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                ssl?.Dispose();
                tcp.Dispose();
            }

            return Fail(MapFailure(ex, ct.IsCancellationRequested), rejected);
        }
    }

    public void Dispose() => _listener.Stop();

    private static ConnectResult Fail(ConnectOutcome outcome, DeviceId? rejected = null) =>
        new(outcome, null, rejected);

    /// <summary>
    /// 套接字选项。默认值在这条链路上都不合适：
    /// * Nagle（<c>NoDelay = false</c>）会把小帧攒到 200 ms 再发 —— 块请求/响应都是小帧，
    ///   每一次往返都白等一个 Nagle 窗口；
    /// * KeepAlive 默认关：半开连接（对端断电、网线拔掉）永远不会被内核发现，
    ///   只能靠写超时（30 s）兜底。
    /// </summary>
    private static void ConfigureSocket(TcpClient tcp)
    {
        tcp.NoDelay = true;

        try
        {
            tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            if (OperatingSystem.IsWindows())
            {
                // 30 s 空闲后开始探测，5 s 一次、3 次无应答即判定断开（约 45 s 发现半开连接）。
                tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
                tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
                tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
            }
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
        {
            // 选项不被平台支持不是致命问题：功能照常，只是半开连接发现得慢一些。
            // 不静默吞掉的是 NoDelay —— 那一条在任何平台都支持，失败说明 socket 已经不健康。
        }
    }

    /// <summary>TLS/握手阶段可能出现的可预期失败；其余异常照常上抛。</summary>
    private static bool IsTransportFailure(Exception ex) =>
        ex is IOException
            or SocketException
            or AuthenticationException
            or OperationCanceledException
            or InvalidProtocolBufferException;

    private static ConnectOutcome MapFailure(Exception ex, bool cancelled) => ex switch
    {
        OperationCanceledException => cancelled ? ConnectOutcome.Cancelled : ConnectOutcome.Timeout,
        SocketException => ConnectOutcome.Refused,
        AuthenticationException => ConnectOutcome.IdentityMismatch,
        InvalidProtocolBufferException => ConnectOutcome.ProtocolMismatch,
        _ => ConnectOutcome.IdentityMismatch,
    };

    private static Hello BuildHello(DeviceIdentity identity, CapabilitySet capabilities, string? deviceName)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(capabilities);

        var hello = new Hello
        {
            DeviceName = deviceName ?? identity.DisplayId,
            ClientName = "fsync",
            ClientVersion = "0.0.1",
            ProtoVersion = FrameWriter.Version,
        };

        hello.Capabilities.AddRange(capabilities.ToTokens());
        return hello;
    }
}
