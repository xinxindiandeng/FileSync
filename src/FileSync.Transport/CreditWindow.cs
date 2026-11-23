namespace FileSync.Transport;

/// <summary>
/// 信用窗口（TRAN-M03）：同时在途的块请求上限，默认 64。
///
/// 它是**双向背压**：既防慢盘被请求压垮，也防对端把响应堆进我们的内存
/// （64 × 16 MiB = 1 GiB 是硬上限，不是"可能"）。这与 <c>Channel</c> 的有界性是两件事，
/// 不要合并实现（文档 §6 TRAN-M03 末条）：
/// 有界 Channel 限制的是**队列长度**，信用窗口限制的是**未经确认的请求数**。
///
/// 用途上必须成对：<see cref="AcquireAsync"/> 成功一次，就必须 <see cref="Release"/> 一次。
/// 释放比自己持有的多 → <see cref="InvalidOperationException"/>（这多半意味着某条路径上
/// 少了 <c>finally</c>，而不是"多放一个没关系"）。
/// </summary>
public sealed class CreditWindow : IDisposable
{
    /// <summary>默认窗口。64 块 × 4 MiB 平均块 ≈ 256 MiB 在途，够填满千兆链路又不至于吃光内存。</summary>
    public const int DefaultCapacity = 64;

    private readonly SemaphoreSlim _credits;
    private int _disposed;

    public CreditWindow(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Capacity = capacity;
        _credits = new SemaphoreSlim(capacity, capacity);
    }

    public int Capacity { get; }

    /// <summary>已被拿走的信用数（诊断与用例断言用）。</summary>
    public int InFlight => Capacity - _credits.CurrentCount;

    /// <summary>
    /// 取一个信用。超时 → false（不抛：这属于预期结果，调用方转成 <c>BlockFetchStatus.Timeout</c>）；
    /// 取消 → <see cref="OperationCanceledException"/>（那是调用方自己要求的）。
    /// </summary>
    public async ValueTask<bool> AcquireAsync(TimeSpan timeout, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        if (timeout <= TimeSpan.Zero)
        {
            return _credits.Wait(0, ct);
        }

        return await _credits.WaitAsync(timeout, ct).ConfigureAwait(false);
    }

    /// <summary>归还一个信用。取消的等待不能再释放一次 —— 调用方必须只在拿到后调用。</summary>
    public void Release()
    {
        try
        {
            _credits.Release();
        }
        catch (SemaphoreFullException)
        {
            // 由 SemaphoreSlim 内部原子判定，不用 CurrentCount 预检（预检在并发下有竞态）。
            throw new InvalidOperationException($"信用窗口已经满了（{Capacity}），多释放一次说明有成对错误");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _credits.Dispose();
        }
    }
}
