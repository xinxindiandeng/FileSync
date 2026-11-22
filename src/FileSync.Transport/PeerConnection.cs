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
/// 避免多线程同时写同一 socket。块数据的独立通道留给 TRAN-M03。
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

    internal PeerConnection(SslStream ssl, TcpClient tcp, DeviceId peerId)
    {
        _ssl = ssl;
        _tcp = tcp;
        PeerId = peerId;
        _reader = PipeReader.Create(ssl, new StreamPipeReaderOptions(leaveOpen: true));
        _writer = PipeWriter.Create(ssl, new StreamPipeWriterOptions(leaveOpen: true));
        _outbound = Channel.CreateUnbounded<OutboundFrame>(new UnboundedChannelOptions { SingleReader = true });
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
    /// 目录外的消息类型属于编程错误，照常抛 <see cref="InvalidOperationException"/>。
    /// </summary>
    public ValueTask<bool> SendAsync<T>(T message, CancellationToken ct) where T : IMessage
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!IsActive || ct.IsCancellationRequested)
        {
            return ValueTask.FromResult(false);
        }

        var type = MessageCatalog.GetFrameType(message);
        return ValueTask.FromResult(_outbound.Writer.TryWrite(new OutboundFrame(type, message.ToByteArray())));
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
            await foreach (var frame in _outbound.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
            {
                await _frameWriter.WriteAsync(
                    _writer, frame.Type, frame.Payload, FrameFlags.None, _lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // socket 断开、写超时、取消都终止写泵；连接状态由 MarkClosed 统一收口。
            MarkClosed();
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
