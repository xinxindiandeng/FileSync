using System.Buffers;
using System.IO.Pipelines;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;
using FileSync.Core;
using FileSync.Core.Diagnostics;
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
    private readonly ILogger _log;
    private Task _pump = Task.CompletedTask;
    private volatile PeerState _state = PeerState.Idle;
    private int _disposed;

    /// <summary>
    /// 发送队列容量。块响应的常态流量由请求方信用窗口约束（<see cref="CreditWindow.DefaultCapacity"/>），
    /// 64 只是给病态生产者（如全量索引推送灌队列）兜底的软上限，常态永远不会触顶。
    /// </summary>
    private const int OutboundCapacity = 64;

    /// <summary>
    /// 单帧写出的上限。原来写泵刻意用 <c>CancellationToken.None</c>（怕半帧留在流里），
    /// 代价是**半开连接上 <c>WriteAsync</c> 可以无限阻塞**：对端不读、socket 没 FIN，
    /// 写泵挂住 → <see cref="DisposeAsync"/> 在等写泵处一起挂住 → 上层连"关掉它"都做不到。
    /// 折中：给一个宽松上限（30 s，正常写一帧是毫秒级），超时就认这条连接已死并掐掉 socket。
    /// 半帧问题不存在了 —— 反正整条连接要丢。
    /// </summary>
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(30);

    /// <summary>关闭时等写泵退出的上限。等不到就直接 dispose 流把它打断。</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 管道段大小。**默认值是 4 KiB，而块帧是 1–8 MiB**：默认段下收一帧要 256–2048 次
    /// <c>ReadAsync</c>，每次都要一段新缓冲（4 KiB 一段 → 64 MiB 负载 = 16 384 次分配、65 MB 垃圾），
    /// 实测 1 GiB 传输的客户端 CPU 因此是 11.1 s，而 128 KiB 段下是 2.9 s（同一台机、同一条回环）。
    ///
    /// 128 KiB 的依据：它 ≥ 一个 TLS 记录（16 KiB）的整数倍、能装下任何控制帧，
    /// 又远小于块上限（4 MiB 的平均块 = 32 段，而不是 1024 段）。
    /// **不要为了"省一次拷贝"把它调到块上限**：段是池化的，8 MiB 段会让每条连接常驻 8 MiB，
    /// 而真正的收益在段数，不在单段大小。
    /// </summary>
    private const int PipeBufferBytes = 128 << 10;

    internal PeerConnection(SslStream ssl, TcpClient tcp, DeviceId peerId, ILogger? log = null)
    {
        _ssl = ssl;
        _tcp = tcp;
        PeerId = peerId;
        _log = log ?? NullLogger.Instance;
        _reader = PipeReader.Create(
            ssl,
            new StreamPipeReaderOptions(
                bufferSize: PipeBufferBytes,
                minimumReadSize: PipeBufferBytes,
                leaveOpen: true));
        _writer = PipeWriter.Create(
            ssl,
            new StreamPipeWriterOptions(minimumBufferSize: PipeBufferBytes, leaveOpen: true));
        _outbound = Channel.CreateBounded<OutboundFrame>(new BoundedChannelOptions(OutboundCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <summary>对端设备身份，来自对端证书指纹（已在校验回调中固定）。</summary>
    public DeviceId PeerId { get; }

    /// <summary>
    /// 连接进入终态时取消的令牌（对端关闭、坏帧、写失败、主动 Dispose 都会触发）。
    ///
    /// **存在的理由**：块流水线的在途请求原本只能靠各自 30 s 超时收场 —— 对端进程被杀
    /// （没有 FIN）时，1000 块的文件最坏要等 (1000/8)×30 s ≈ 1 小时才把这一份判失败。
    /// 流水线在这个令牌上注册 <c>FailAll</c>，"连接没了"就能在毫秒级传播给所有在途请求。
    /// </summary>
    public CancellationToken Closed => _lifetime.Token;

    public Hello PeerHello { get; private set; } = new();

    /// <summary>双方能力的交集；单方能力不会出现在这里。</summary>
    public CapabilitySet Capabilities { get; private set; } = CapabilitySet.Empty;

    public PeerState State => _state;

    public bool IsActive => _state == PeerState.Active;

    /// <summary>
    /// 测试与诊断用：底层 socket。存在的理由：<c>NoDelay</c>/<c>KeepAlive</c> 这类选项
    /// **设失败不会报错**（只是慢、或者半开连接永远发现不了），只能反过来读出来断言。
    /// </summary>
    internal TcpClient Socket => _tcp;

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
            await _outbound.Writer
                .WriteAsync(OutboundFrame.Control(type, message.ToByteArray()), ct)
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
    /// 发送一帧裸块响应（<see cref="BlockFrameCodec"/> 布局，带 <see cref="FrameFlags.RawBlock"/>）。
    ///
    /// **本方法接管 <paramref name="owner"/> 的最终处置，无论成功还是失败**：
    /// 入队成功 → 由写泵在写完（或被丢弃）后释放；任何失败路径 → 在本次调用内释放。
    /// 调用方**不需要**再 Dispose，也不该再碰 <paramref name="data"/>（它属于 owner）。
    ///
    /// 之所以把释放责任放在这里，而不是让调用方按返回值判断：
    /// 少一次"成功才交出、失败要自己收"的分支，就少一个池化缓冲被永久遗漏的入口 ——
    /// 而遗漏之后的表现是"内存缓慢上涨"，几乎不可能从功能用例里发现。
    /// </summary>
    public async ValueTask<bool> SendBlockAsync(
        BlockFrameHeader header,
        ReadOnlyMemory<byte> data,
        IDisposable? owner,
        CancellationToken ct)
    {
        if (data.Length != header.Size)
        {
            throw new ArgumentException($"data {data.Length} B 与 header.Size {header.Size} B 不一致", nameof(data));
        }

        if (!IsActive)
        {
            owner?.Dispose();
            return false;
        }

        var headLength = header.HeadLength;
        var headBuffer = ArrayPool<byte>.Shared.Rent(headLength);
        var handed = false;

        try
        {
            header.WriteHead(headBuffer);

            var frame = OutboundFrame.Block(
                headBuffer.AsMemory(0, headLength), data, headBuffer, owner);

            await _outbound.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
            handed = true;
            return true;
        }
        catch (ChannelClosedException)
        {
            // 与 SendAsync 一致：连接在检查之后、入队之前关掉了。不算异常，算"没发出去"。
            return false;
        }
        finally
        {
            if (!handed)
            {
                // 入队失败（连接关闭/取消/WriteHead 抛）：这里是 owner 唯一的释放点。
                ArrayPool<byte>.Shared.Return(headBuffer);
                owner?.Dispose();
            }
        }
    }

    /// <summary>
    /// 单读循环。坏帧/对端关闭都会结束循环并关闭连接，返回结束原因供上层记 SECURITY。
    /// 回调拿到的是复用缓冲内的片段，必须在本次调用内消费完，不得保存到下一帧之后。
    ///
    /// <paramref name="onMessage"/> 收 <see cref="FrameFlags"/> 是必需的而不是顺手加的：
    /// <see cref="FrameFlags.RawBlock"/> 决定 payload 该用哪套解析器，而**帧头是唯一可信的格式声明**。
    /// 让上层去猜"这段字节像 protobuf 还是像裸块"，等于把一次确定性判断换成一次启发式猜测。
    /// </summary>
    public async ValueTask<FrameReadResult> RunReceiveLoopAsync(
        Func<FrameType, FrameFlags, ReadOnlyMemory<byte>, ValueTask> onMessage,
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
                    // 断连原因是调用方唯一能看到的枚举值；"校验失败"与"对端关闭"在运维上是两件事，
                    // 但在上层都只是 result != Ok。这条日志是它们唯一的区别。
                    if (result == FrameReadResult.BadChecksum && _log.IsEnabled(LogLevel.Warn))
                    {
                        _log.Log(
                            LogEvents.FrameBadChecksum,
                            LogLevel.Warn,
                            $"帧 CRC 校验失败（对端 {PeerId.ToBase32()[..16]}…），断开连接",
                            [
                                new LogField("peer", PeerId.ToBase32()[..16]),
                                new LogField("readResult", result.ToString()),
                            ]);
                    }

                    return result;
                }

                var header = _frameReader.LastHeader;
                try
                {
                    await onMessage(
                        header.Type,
                        header.Flags,
                        buffer.Memory[..header.Length]).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !ex.IsFatal())
                {
                    // 处理一条帧时抛异常（典型：帧内容解不出来）= 这条连接不能再用了，
                    // 但**只该结束这一条连接**。上层是"接受下一条连接"的循环，让异常穿出去
                    // 会把常驻的 --serve 一起带走 —— 一条坏帧就能停掉整个服务。
                    // 不是静默吞掉：错误级日志带异常，返回值也让调用方把这次会话判成 Malformed。
                    if (_log.IsEnabled(LogLevel.Error))
                    {
                        var peer = PeerId.ToBase32()[..16];
                        _log.Log(
                            LogEvents.FrameHandlerFailed,
                            LogLevel.Error,
                            $"处理帧失败（type={header.Type}，对端 {peer}…），断开该连接",
                            [
                                new LogField("type", header.Type.ToString()),
                                new LogField("peer", peer),
                            ],
                            ex);
                    }

                    return FrameReadResult.Malformed;
                }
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
            await _pump.WaitAsync(DrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 写泵卡在不可写的 socket 上（半开连接）。不再等：直接 dispose 流把它打断，
            // 否则"关闭连接"这个动作本身会无限挂住，上层连重连都发起不了。
        }
        catch (Exception)
        {
            // 写泵异常已经在 PumpAsync 内处理，这里只等它退出。
        }

        // 这两条 Pipe 是我们自己创建的：不 Complete 等于把池化段留在池外，重连频繁时白涨内存。
        // Complete 会 flush 写侧残留，半开连接上可能抛 —— 关闭路径不该因此失败。
        try
        {
            _writer.Complete();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }

        _reader.Complete();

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
            // 取消只作用于"等下一帧"的等待；单帧写入由 WriteFrameAsync 自己限时。
            while (await _outbound.Reader.WaitToReadAsync(_lifetime.Token).ConfigureAwait(false))
            {
                while (_outbound.Reader.TryRead(out var frame))
                {
                    if (!await WriteFrameAsync(frame).ConfigureAwait(false))
                    {
                        // 写超时已经掐掉 socket：残留帧再写也只会在同一条死连接上重复等 30 s。
                        return;
                    }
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
        finally
        {
            // 队列里没被写出去的帧必须在这里释放。漏掉的表现是"池化缓冲回不去"，
            // 只在长时间大流量下以内存缓慢上涨的形式出现 —— 功能用例永远抓不到。
            //
            // 排空必须由写泵做（而不是 MarkClosed）：Channel 配置了 SingleReader，
            // 多一个读者就是违反契约，而违反契约在该通道上的表现是随机的。
            while (_outbound.Reader.TryRead(out var abandoned))
            {
                abandoned.Release();
            }
        }
    }

    /// <summary>
    /// 写一帧，带超时。返回 <c>false</c> 表示"写超时，这条连接已经不可用"（socket 已掐）。
    /// 写超时不是普通异常：半帧可能已经发给对端，连接不能复用，只能整条丢掉。
    ///
    /// **刻意不接收连接令牌**：<see cref="SendAsync"/> 承诺"返回 true 就会尝试送达"，
    /// 若写可以被关闭动作取消，正在写的那一帧会被撕掉（队列已取走，重试也没有），
    /// 对端于是看到"少了一帧然后 EOF"。关闭时的收尾由 <see cref="DrainPendingAsync"/> 负责。
    /// </summary>
    private async ValueTask<bool> WriteFrameAsync(OutboundFrame frame)
    {
        using var timeout = new CancellationTokenSource(WriteTimeout);

        try
        {
            await _frameWriter.WriteSegmentedAsync(
                _writer, frame.Type, frame.Head, frame.Body, frame.Flags, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            Abort();
            return false;
        }
        finally
        {
            // 本方法是这一帧的唯一所有者：写出、写失败、写超时都在这里归还。
            frame.Release();
        }
    }

    /// <summary>
    /// 把队列里剩余的帧全部尽力写出（写失败即停，不重试——重试属于上层重连逻辑）。
    /// 每帧同样限时：这条路径是关闭时的收尾，不能因为对端不读就把关连接挂在这里。
    /// </summary>
    private async Task DrainPendingAsync()
    {
        while (_outbound.Reader.TryRead(out var frame))
        {
            using var timeout = new CancellationTokenSource(WriteTimeout);
            try
            {
                await _frameWriter.WriteSegmentedAsync(
                    _writer, frame.Type, frame.Head, frame.Body, frame.Flags, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 写不出去就停（重试属于上层重连逻辑），这一帧由 finally 归还。
                break;
            }
            finally
            {
                frame.Release();
            }
        }
    }

    /// <summary>掐掉 socket 让卡住的写立刻失败。只用于"这条连接已经不可用"的场合。</summary>
    private void Abort()
    {
        MarkClosed();

        try
        {
            _tcp.Client.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // 已经断了：目的达成。
        }

        _tcp.Dispose();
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

    /// <summary>
    /// 队列里的一帧。<see cref="Release"/> 是**幂等**的（用交换保护），
    /// 因为它的生命周期横跨"入队 / 写泵取出 / 连接关闭丢弃"三处，
    /// 而这三处任何一处漏掉或重复，都表现为"池里多出一个所有者"或"缓冲永远回不来"。
    /// </summary>
    private sealed class OutboundFrame
    {
        private int _released;

        private OutboundFrame(
            FrameType type,
            FrameFlags flags,
            ReadOnlyMemory<byte> head,
            ReadOnlyMemory<byte> body,
            byte[]? headBuffer,
            IDisposable? owner)
        {
            Type = type;
            Flags = flags;
            Head = head;
            Body = body;
            HeadBuffer = headBuffer;
            Owner = owner;
        }

        public FrameType Type { get; }

        public FrameFlags Flags { get; }

        /// <summary>块帧的前缀 + 版本；控制帧为空。</summary>
        public ReadOnlyMemory<byte> Head { get; }

        /// <summary>块帧的裸数据；控制帧是整条 protobuf 载荷。</summary>
        public ReadOnlyMemory<byte> Body { get; }

        private byte[]? HeadBuffer { get; }

        /// <summary>块数据的所有权（池化缓冲）；控制帧为 <c>null</c>（由 GC 管）。</summary>
        private IDisposable? Owner { get; }

        public static OutboundFrame Control(FrameType type, byte[] payload) =>
            new(type, FrameFlags.None, default, payload, null, null);

        public static OutboundFrame Block(
            ReadOnlyMemory<byte> head,
            ReadOnlyMemory<byte> body,
            byte[] headBuffer,
            IDisposable? owner) =>
            new(FrameType.Response, FrameFlags.RawBlock, head, body, headBuffer, owner);

        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            if (HeadBuffer is { } buffer)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            Owner?.Dispose();
        }
    }
}
