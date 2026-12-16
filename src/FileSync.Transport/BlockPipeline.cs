using System.Collections.Concurrent;
using FileSync.Core;
using FileSync.Core.Diagnostics;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
using Google.Protobuf;

namespace FileSync.Transport;

/// <summary>一次取块的结果。除 <see cref="Ok"/> 外都不是异常（E1-01）。</summary>
public enum BlockFetchStatus
{
    Ok,

    /// <summary>对端没有这块（文件已变/已删）。**必须带 CurrentVersion**，否则上层只能盲目重试。</summary>
    Unavailable,

    /// <summary>对端返回错误、hash 不匹配、连接已断。</summary>
    PeerError,

    /// <summary>超时（含等信用额度的超时）。</summary>
    Timeout,

    /// <summary>调用方取消。</summary>
    Cancelled,
}

/// <summary>
/// 一块的结果 + 对端当前版本。<see cref="CurrentVersion"/> 是评审 P0-3 的关键：
/// 没有它，引擎只知道"这块没了"，不知道"该去要哪个版本"，只能把同一个请求重发到超时。
/// </summary>
public readonly record struct BlockFetchResult(BlockFetchStatus Status, BlockPayload? Payload, FileVersion? CurrentVersion)
{
    public bool IsOk => Status == BlockFetchStatus.Ok && Payload is not null;

    public static BlockFetchResult Fail(BlockFetchStatus status, FileVersion? current = null) =>
        new(status, null, current);
}

/// <summary>
/// 块请求流水线（TRAN-M03）：把"一个块请求"变成"一块校验过的字节"。
///
/// 结构：<c>requestId → TaskCompletionSource</c>，响应由**唯一的读循环**通过 <see cref="OnFrame"/>
/// 投递（因此本类内部不需要锁来保护收发顺序）。发送仍走 <see cref="PeerConnection.SendAsync"/>
/// 的写泵，所以多线程并发 <see cref="RequestAsync"/> 也不会把两帧的字节交错。
///
/// 三条不变量：
/// 1. **拿到信用才发**：在途请求数不会超过窗口，内存上限因此是"窗口 × 块上限"。
/// 2. **到货先校验**：hash 由**本地重算**，不采信对端在 <c>BlockData.hash</c> 里的声明。
///    不匹配一律 <see cref="BlockFetchStatus.PeerError"/> —— 宁可重传，也不把坏块写进落盘流程。
/// 3. **失败必清账**：任何返回路径都要移除 pending 并归还信用，否则窗口会被泄漏到"永远 0 可用"。
/// </summary>
public sealed class BlockPipeline : IDisposable
{
    /// <summary>BlockData.status 的线上值（与 proto 注释一致）。</summary>
    private const uint StatusOk = 0;

    private const uint StatusUnavailable = 1;

    private readonly PeerConnection _connection;
    private readonly CreditWindow _credits;
    private readonly TokenBucket? _bucket;
    private readonly TimeSpan _timeout;
    private readonly ConcurrentDictionary<uint, Pending> _pending = new();
    private readonly CancellationTokenRegistration _closedRegistration;
    private readonly ILogger _log;

    private long _unpaidBytes;
    private int _nextId;
    private int _disposed;

    public BlockPipeline(
        PeerConnection connection,
        int credits = CreditWindow.DefaultCapacity,
        TimeSpan? timeout = null,
        TokenBucket? bucket = null,
        ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(connection);

        _connection = connection;
        _credits = new CreditWindow(credits);
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        _bucket = bucket;
        _log = log ?? NullLogger.Instance;

        if (_timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "超时必须为正");
        }

        // 连接一进终态就把在途请求判红。没有这一步，"对端进程被杀/网线拔掉"只能靠每个请求
        // 各自等满超时（默认 30 s）—— 1000 块、每文件 8 并发时最坏约一小时才报第一个错，
        // 而用户看到的是"卡住不动"。注册在这里而不是让调用方接线：调用方一定会忘。
        _closedRegistration = connection.Closed.Register(
            static state => ((BlockPipeline)state!).FailAll(BlockFetchStatus.PeerError),
            this);
    }

    /// <summary>当前在途请求数（诊断与用例断言用）。</summary>
    public int InFlight => _pending.Count;

    /// <summary>信用窗口容量。</summary>
    public int Window => _credits.Capacity;

    /// <summary>单块超时。</summary>
    public TimeSpan Timeout => _timeout;

    /// <summary>
    /// 请求一块。<paramref name="request"/> 的 <c>Id</c> 会被覆盖（发号是流水线的事）。
    ///
    /// **不抛**：连接已断、对端没这快块、超时、hash 不符都是 <see cref="BlockFetchResult"/>。
    /// 只有调用方取消才抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    public async ValueTask<BlockFetchResult> RequestAsync(BlockRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return BlockFetchResult.Fail(BlockFetchStatus.Cancelled);
        }

        // 背压第一步：拿信用。拿不到（窗口被慢盘占满）就是 Timeout，让上层决定换源还是等下一轮。
        if (!await _credits.AcquireAsync(_timeout, ct).ConfigureAwait(false))
        {
            return BlockFetchResult.Fail(BlockFetchStatus.Timeout);
        }

        try
        {
            await PayDebtAsync(ct).ConfigureAwait(false);

            request.Id = NextRequestId();
            var expected = request.Hash.Length == BlockHash.SizeBytes
                ? BlockHash.From(request.Hash.Span)
                : (BlockHash?)null;

            var pending = new Pending(expected);
            _pending[request.Id] = pending;

            try
            {
                if (!await _connection.SendAsync(request, ct).ConfigureAwait(false))
                {
                    return BlockFetchResult.Fail(BlockFetchStatus.PeerError);
                }

                try
                {
                    // 结果在**读循环内**就已经校验、复制完毕（见 OnFrame）：
                    // 这里拿到的是一块自有缓冲，不是"指向帧缓冲的引用"。
                    return await pending.Completion.Task.WaitAsync(_timeout, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return BlockFetchResult.Fail(BlockFetchStatus.Timeout, pending.CurrentVersion);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 内部关联令牌触发 = 连接已关闭。对调用方而言这是"对端没了"，不是它自己取消。
                    return BlockFetchResult.Fail(BlockFetchStatus.PeerError);
                }
                catch (IOException)
                {
                    return BlockFetchResult.Fail(BlockFetchStatus.PeerError);
                }
            }
            finally
            {
                // 迟到响应靠"查不到 id"丢弃；这里必须移除，否则字典会随失败请求无限增长。
                _pending.TryRemove(request.Id, out _);
            }
        }
        finally
        {
            _credits.Release();
        }
    }

    /// <summary>
    /// 把响应帧交给流水线。**只能由读循环单线程调用**（<c>PeerConnection.RunReceiveLoopAsync</c> 的回调）。
    /// 非 <c>Response</c> 帧直接忽略，调用方仍然要自己处理控制消息。
    ///
    /// 两种格式并存：带 <see cref="FrameFlags.RawBlock"/> 的走裸块布局（当前服务端的发送格式），
    /// 不带的走 protobuf（旧服务端）。**判断依据只有帧头标志**，不做"先按 A 试、失败再按 B 试"——
    /// 试探解析对 protobuf 这种自描述格式几乎必然"碰巧成功"，把一次确定判断换成一次赌博。
    /// </summary>
    public void OnFrame(FrameType type, FrameFlags flags, ReadOnlyMemory<byte> payload)
    {
        if (type != FrameType.Response)
        {
            return;
        }

        if ((flags & FrameFlags.RawBlock) != 0)
        {
            AcceptRaw(payload);
        }
        else
        {
            AcceptProto(payload);
        }
    }

    /// <summary>裸块布局。数据段指向帧缓冲，**必须在本次调用内复制出去**。</summary>
    private void AcceptRaw(ReadOnlyMemory<byte> payload)
    {
        var parsed = BlockFrameCodec.TryParse(payload, out var header, out var data);
        if (parsed != BlockFrameParseResult.Ok)
        {
            // 坏 payload 无法定位到具体请求（连 id 都可能没读到）：把全部在途判红，让上层重建连接。
            if (_log.IsEnabled(LogLevel.Error))
            {
                _log.Log(
                    LogEvents.BlockFrameInvalid,
                    LogLevel.Error,
                    $"块响应帧解析失败（{parsed}），在途 {_pending.Count} 个请求全部判红",
                    [
                        new LogField("parseResult", parsed.ToString()),
                        new LogField("pending", _pending.Count),
                    ]);
            }

            FailAll(BlockFetchStatus.PeerError);
            return;
        }

        // 限速按"已收字节"结算：先记账，下一次请求前补等。
        if (header.Size > 0)
        {
            Interlocked.Add(ref _unpaidBytes, header.Size);
        }

        // 超时之后迟到的响应：数据没有归属，直接丢。**先查再复制**，
        // 否则每一条迟到响应都会白白分配一次块缓冲。
        if (!_pending.TryGetValue(header.RequestId, out var pending))
        {
            return;
        }

        if (header.Status != BlockFrameStatus.Ok)
        {
            var version = DecodeVersion(header.CurrentVersion.Span);
            pending.CurrentVersion = version;

            // 这不是故障：对端的块表已经变了。但它必须可观察 ——
            // "传了一半发现要重新取索引"在日志里没有痕迹时，只能表现为"莫名其妙重传"。
            if (_log.IsEnabled(LogLevel.Info))
            {
                _log.Log(
                    LogEvents.BlockUnavailable,
                    LogLevel.Info,
                    $"块 #{header.RequestId} 不可用（{header.Status}），对端版本长度 {header.CurrentVersion.Length}",
                    [
                        new LogField("blockIndex", header.RequestId),
                        new LogField("status", header.Status.ToString()),
                        new LogField("versionLen", header.CurrentVersion.Length),
                    ]);
            }

            pending.Completion.TrySetResult(BlockFetchResult.Fail(
                header.Status == BlockFrameStatus.Unavailable
                    ? BlockFetchStatus.Unavailable
                    : BlockFetchStatus.PeerError,
                version));
            return;
        }

        if (data.Length > BlockPayload.MaxBlockBytes)
        {
            pending.Completion.TrySetResult(BlockFetchResult.Fail(BlockFetchStatus.PeerError));
            return;
        }

        var actual = BlockHasher.Compute(data.Span);

        void RejectMismatch(string why)
        {
            if (_log.IsEnabled(LogLevel.Warn))
            {
                _log.Log(
                    LogEvents.TransferBlockMismatch,
                    LogLevel.Warn,
                    $"块 #{header.RequestId} 校验不符：{why}",
                    [
                        new LogField("blockIndex", header.RequestId),
                        new LogField("size", header.Size),
                        new LogField("reason", why),
                    ]);
            }

            pending.Completion.TrySetResult(
                BlockFetchResult.Fail(BlockFetchStatus.PeerError, pending.CurrentVersion));
        }

        if (pending.ExpectedHash is { } expected && expected != actual)
        {
            RejectMismatch("与请求里声明的块表不一致");
            return;
        }

        // 全零 hash = 对端没声明（兼容不填这个字段的旧端）；声明了就必须对得上。
        if (header.Hash != default && header.Hash != actual)
        {
            RejectMismatch("与对端声明的 hash 不一致");
            return;
        }

        // 这一行是本次改动最不能省的一行：data 指向读循环的复用缓冲，
        // 回调返回后那块内存就归下一帧了。不复制的结果不是"数据错一点"，而是"写进文件的是别的内容"。
        pending.Completion.TrySetResult(new BlockFetchResult(
            BlockFetchStatus.Ok, BlockPayload.Copy(data.Span, actual), pending.CurrentVersion));
    }

    /// <summary>protobuf 布局（旧服务端）。保留这条分支才能在"只换发送侧"的过程中随时回滚发送端。</summary>
    private void AcceptProto(ReadOnlyMemory<byte> payload)
    {
        BlockData data;
        try
        {
            data = BlockData.Parser.ParseFrom(payload.Span);
        }
        catch (InvalidProtocolBufferException)
        {
            FailAll(BlockFetchStatus.PeerError);
            return;
        }

        if (data.Size > 0)
        {
            Interlocked.Add(ref _unpaidBytes, data.Size);
        }

        if (!_pending.TryGetValue(data.Id, out var pending))
        {
            // 超时之后迟到的响应：数据没有归属，直接丢。不在这里分配缓冲，避免白复制一次。
            return;
        }

        pending.Completion.TrySetResult(InterpretProto(pending, data));
    }

    /// <summary>把所有在途请求判红。连接关闭时由读循环的 finally 调用。</summary>
    public void FailAll(BlockFetchStatus status)
    {
        foreach (var (id, pending) in _pending)
        {
            // 用**结果**而不是异常表达：RequestAsync 把 IOException 一律翻译成 PeerError，
            // 那样"本地关闭"（Cancelled）与"对端坏"就不可分辨，Cancelled 永远不可达。
            pending.Completion.TrySetResult(BlockFetchResult.Fail(status));
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>归还一块载荷（文档 §6 TRAN-M03 的 <c>ReturnBuffer</c>）。<c>null</c> 允许。</summary>
    public static void ReturnBuffer(BlockPayload? payload) => payload?.Dispose();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // 先摘注册再判红：否则 Dispose 里的 FailAll(Cancelled) 可能被连接的 Closed 覆盖成 PeerError，
        // 让"是谁关的"这个语义变得不可分辨。
        _closedRegistration.Dispose();
        FailAll(BlockFetchStatus.Cancelled);

        // **不 Dispose _credits**：在途请求的 finally 还要 Release()，而 SemaphoreSlim 释放后
        // Release 会抛 ObjectDisposedException —— RequestAsync 承诺"不抛"，这条会在关闭连接时
        // 把一次正常收尾变成异常轰炸（且掩盖真正原因）。本类从未用过 AvailableWaitHandle，
        // 不持有内核句柄，交给 GC 即可。
    }

    /// <summary>
    /// 把 <see cref="BlockData"/> 翻译成结果。**hash 在本地重算**：
    /// 对端声明的 <c>hash</c> 只用于交叉核对，不能当"已校验"的凭证（否则一个坏掉的发送端
    /// 可以让任意字节写进用户文件）。
    /// </summary>
    private static BlockFetchResult InterpretProto(Pending pending, BlockData data)
    {
        if (data.Status != StatusOk)
        {
            pending.CurrentVersion = DecodeVersion(data.CurrentVersion.Span);
            return BlockFetchResult.Fail(
                data.Status == StatusUnavailable ? BlockFetchStatus.Unavailable : BlockFetchStatus.PeerError,
                pending.CurrentVersion);
        }

        if (data.Data.Length > BlockPayload.MaxBlockBytes)
        {
            return BlockFetchResult.Fail(BlockFetchStatus.PeerError);
        }

        var actual = BlockHasher.Compute(data.Data.Span);

        if (pending.ExpectedHash is { } expected && expected != actual)
        {
            return BlockFetchResult.Fail(BlockFetchStatus.PeerError, pending.CurrentVersion);
        }

        if (data.Hash.Length == BlockHash.SizeBytes && BlockHash.From(data.Hash.Span) != actual)
        {
            return BlockFetchResult.Fail(BlockFetchStatus.PeerError, pending.CurrentVersion);
        }

        if (data.Size != 0 && data.Size != data.Data.Length)
        {
            return BlockFetchResult.Fail(BlockFetchStatus.PeerError, pending.CurrentVersion);
        }

        return new BlockFetchResult(BlockFetchStatus.Ok, BlockPayload.Copy(data.Data.Span, actual), pending.CurrentVersion);
    }

    /// <summary>补等上一批已收字节的额度。不限速时是 no-op。</summary>
    private async ValueTask PayDebtAsync(CancellationToken ct)
    {
        if (_bucket is null || _bucket.IsUnlimited)
        {
            return;
        }

        var debt = Interlocked.Exchange(ref _unpaidBytes, 0);
        if (debt > 0)
        {
            await _bucket.WaitAsync((int)Math.Min(debt, BlockPayload.MaxBlockBytes * 8), ct).ConfigureAwait(false);
        }
    }

    private uint NextRequestId()
    {
        // 0 留给"服务端不认这个 id"的语义（proto 默认值），因此从 1 开始。
        var next = (uint)Interlocked.Increment(ref _nextId);
        return next == 0 ? (uint)Interlocked.Increment(ref _nextId) : next;
    }

    private static FileVersion? DecodeVersion(ReadOnlySpan<byte> bytes) =>
        bytes.Length > 0 && FileVersion.TryDecode(bytes, out var version) ? version : null;

    /// <summary>
    /// 在途请求。非线程安全问题由"单读循环写、请求方读 TCS"的结构保证。
    ///
    /// <see cref="Completion"/> 承载的是**最终结果**（已校验、已复制），不是原始帧载荷：
    /// 帧载荷指向读循环的复用缓冲，回调返回即失效，若把它挂在这里，
    /// <c>RequestAsync</c> 等到的就是"下一块的内容"。
    /// </summary>
    private sealed class Pending(BlockHash? expectedHash)
    {
        public BlockHash? ExpectedHash { get; } = expectedHash;

        public TaskCompletionSource<BlockFetchResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary><c>Unavailable</c> 时对端附带的版本；读写都在读循环内完成。</summary>
        public FileVersion? CurrentVersion { get; set; }
    }
}
