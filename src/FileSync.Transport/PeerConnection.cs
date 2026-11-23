using System.Buffers;
using System.IO.Pipelines;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;
using FileSync.Core;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
using Google.Protobuf;

namespace FileSync.Transport;

/// <summary>连接生命周期（TRAN-M02）。状态只前进，只有 <c>Closed</c> 是终态。</summary>
public enum PeerState
{
    Idle,
    Connecting,
    Handshaking,
    Active,
    Backoff,
    Closed,
}

/// <summary>
/// 一条已通过 TLS 与 Hello 握手的对端连接（TRAN-M02）。
/// 单读循环 + 单写泵：所有发送经 <see cref="SendAsync"/> 入队，由写泵串行落到帧上，
/// 避免多线程同时写同一 socket。队列有界（背压），块流水线（TRAN-M03）与其共用。
/// </summary>
public sealed class PeerConnection : IAsyncDisposable
{
    private readonly SslStream _ssl;
    private readonly TcpClient _tcp;
    private readonly PipeReader _reader;
    private readonly PipeWriter _writer;
    private readonly FrameReader _frameReader = new();
    private readonly FrameWriter _frameWriter = new();
    private readonly Channel<OutboundFrame> _outbound;
    private readonly CancellationTokenSource _lifetime = new();
    private Task _pump = Task.CompletedTask;
    private volatile PeerState _state = PeerState.Idle;
    private int _disposed;

    /// <summary>
    /// 发送队列容量。块响应的常态流量由请求方信用窗口约束（<see cref="CreditWindow.DefaultCapacity"/>），
    /// 64 只是给病态生产者（如全量索引推送灌队列）兜底的软上限，常态永远不会触顶。
    /// </summary>
    private const int OutboundCapacity = 64;

    internal PeerConnection(SslStream ssl, TcpClient tcp, DeviceId peerId)
    {
        _ssl = ssl;
        _tcp = tcp;
        PeerId = peerId;
        _reader = PipeReader.Create(ssl, new StreamPipeReaderOptions(leaveOpen: true));
        _writer = PipeWriter.Create(ssl, new StreamPipeWriterOptions(leaveOpen: true));
        _outbound = Channel.CreateBounded<OutboundFrame>(new BoundedChannelOptions(OutboundCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <summary>对端设备身份，来自对端证书指纹（已在校验回调中固定）。</summary>
    public DeviceId PeerId { get; }

    public Hello PeerHello { get; private set; } = new();

    /// <summary>双方能力的交集；单方能力不会出现在这里。</summary>
    public CapabilitySet Capabilities { get; private set; } = CapabilitySet.Empty;

    public PeerState State => _state;

    public bool IsActive => _state == PeerState.Active;

    /// <summary>
    /// 发送一条控制消息。连接已断/正在关闭 → <c>false</c>（不抛，E1-01）。
    /// 队列满（对端消费慢）时在此等待——这是背压，不是失败；取消则抛。
    /// 目录外的消息类型属于编程错误，照常抛 <see cref="InvalidOperationException"/>。
    /// </summary>
    public async ValueTask<bool> SendAsync<T>(T message, CancellationToken ct) where T : IMessage
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!IsActive)
        {
            return false;
        }

        var type = MessageCatalog.GetFrameType(message);
        try
        {
            await _outbound.Writer.WriteAsync(new OutboundFrame(type, message.ToByteArray()), ct)
                .ConfigureAwait(false);
            return true;
        }
        catch (ChannelClosedException)
        {
            // TOCTOU 收口：检查状态后、写入前连接被关闭 → 写入失败按 false 报告。
            return false;
        }
    }

    /// <summary>
    /// 单读循环。坏帧/对端关闭都会结束循环并关闭连接，返回结束原因供上层记 SECURITY。
    /// 回调拿到的是复用缓冲内的片段，必须在本次调用内消费完，不得保存到下一帧之后。
    /// </summary>
    public async ValueTask<FrameReadResult> RunReceiveLoopAsync(
        Func<FrameType, ReadOnlyMemory<byte>, ValueTask> onMessage,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onMessage);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        using var buffer = MemoryPool<byte>.Shared.Rent(FrameWriter.MaxFrameBytes);

        try
        {
            while (_state == PeerState.Active)
            {
                FrameReadResult result;
                try
                {
                    result = await _frameReader.ReadAsync(_reader, buffer, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return FrameReadResult.Eof;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    return FrameReadResult.Malformed;
                }

                if (result != FrameReadResult.Ok)
                {
                    return result;
                }

                await onMessage(
                    _frameReader.LastHeader.Type,
                    buffer.Memory[.._frameReader.LastHeader.Length]).ConfigureAwait(false);
            }

            return FrameReadResult.Eof;
        }
        finally
        {
            MarkClosed();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        MarkClosed();

        try
        {
            await _pump.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 写泵异常已经在 PumpAsync 内处理，这里只等它退出。
        }

        _ssl.Dispose();
        _tcp.Dispose();
        _lifetime.Dispose();
    }

    /// <summary>
    /// 对端互换 Hello 并确定能力交集（TRAN-M02 的握手阶段）。
    /// 返回 <see cref="ConnectOutcome.Connected"/> 之外的任何值，调用方都必须关闭连接。
    /// </summary>
    internal async ValueTask<ConnectOutcome> HandshakeAsync(Hello localHello, CancellationToken ct)
    {
        _state = PeerState.Handshaking;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);

        try
        {
            await _frameWriter.WriteAsync(
                _writer, FrameType.Hello, localHello.ToByteArray(), FrameFlags.None, linked.Token)
                .ConfigureAwait(false);

            using var buffer = MemoryPool<byte>.Shared.Rent(FrameWriter.MaxFrameBytes);
            var read = await _frameReader.ReadAsync(_reader, buffer, linked.Token).ConfigureAwait(false);
            if (read != FrameReadResult.Ok || _frameReader.LastHeader.Type != FrameType.Hello)
            {
                return ConnectOutcome.ProtocolMismatch;
            }

            var remote = Hello.Parser.ParseFrom(buffer.Memory.Span[.._frameReader.LastHeader.Length]);
            if (remote.ProtoVersion != FrameWriter.Version)
            {
                return ConnectOutcome.ProtocolMismatch;
            }

            PeerHello = remote;
            Capabilities = CapabilitySet.Parse(localHello.Capabilities)
                .Intersect(CapabilitySet.Parse(remote.Capabilities));

            _state = PeerState.Active;
            _pump = PumpAsync();
            return ConnectOutcome.Connected;
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or InvalidProtocolBufferException)
        {
            return ex is AuthenticationException ? ConnectOutcome.IdentityMismatch : ConnectOutcome.ProtocolMismatch;
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            // 取消只作用于"等下一帧"的等待；写入一概不传取消令牌——
            // 写入中途被取消会把半帧留在流里，对端从此解析错位。
            // socket 死亡由写入抛 IOException 收口；真正的断开恢复属于上层重连逻辑（ponytail）。
            while (await _outbound.Reader.WaitToReadAsync(_lifetime.Token).ConfigureAwait(false))
            {
                while (_outbound.Reader.TryRead(out var frame))
                {
                    await _frameWriter.WriteAsync(
                        _writer, frame.Type, frame.Payload, FrameFlags.None, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 连接关闭：SendAsync 返回 true 是"已入队即会尝试送达"的承诺，
            // 把残留帧冲完再退。socket 已死则第一次写入就抛 IOException 退出。
            await DrainPendingAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // socket 断开、写失败都终止写泵；连接状态由 MarkClosed 统一收口。
            MarkClosed();
        }
    }

    /// <summary>把队列里剩余的帧全部尽力写出（写失败即停，不重试——重试属于上层重连逻辑）。</summary>
    private async Task DrainPendingAsync()
    {
        while (_outbound.Reader.TryRead(out var frame))
        {
            try
            {
                await _frameWriter.WriteAsync(
                    _writer, frame.Type, frame.Payload, FrameFlags.None, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
        }
    }

    private void MarkClosed()
    {
        _state = PeerState.Closed;
        _outbound.Writer.TryComplete();

        if (!_lifetime.IsCancellationRequested)
        {
            _lifetime.Cancel();
        }
    }

    private readonly record struct OutboundFrame(FrameType Type, byte[] Payload);
}
