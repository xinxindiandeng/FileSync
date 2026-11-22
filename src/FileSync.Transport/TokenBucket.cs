namespace FileSync.Transport;

/// <summary>
/// 令牌桶（TRAN-M04）。默认不限速 —— 限速是给"同步把公司出口带宽打满"这类真实投诉准备的，
/// 不是默认行为（开发文档 §6 TRAN-M04）。
///
/// 语义：
/// * <c>Rate &lt;= 0</c> → 不限速，<see cref="TryConsume"/> 恒 true，<see cref="WaitAsync"/> 立刻返回。
/// * 容量默认 = max(rate, 1 MiB)，即"最多攒 1 秒的额度"。攒太多会让限速在短突发里完全失效。
/// * **允许欠账**：单块可能大于容量（16 MiB 块 + 1 MB/s 限速）。这时先放行、令牌变负，
///   后续请求按负值多等 —— 这比"直接把大块拆成小请求"简单，也不会饿死小块。
///
/// 时间来源是 <see cref="TimeProvider"/>：测试用假时钟推进，不需要 <c>Thread.Sleep</c>
/// （那会让限速用例变成秒级，进而被从门禁里删掉）。
/// </summary>
public sealed class TokenBucket
{
    /// <summary>容量下限。小于一个典型块（256 KiB）会让桶退化成"每次都要等"。</summary>
    public const long MinCapacity = 1 << 20;

    private readonly TimeProvider _clock;
    private readonly long _capacity;
    private readonly Lock _gate = new();

    private double _tokens;
    private long _rate;
    private long _lastTimestamp;

    public TokenBucket(long bytesPerSecond, long capacity = 0, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytesPerSecond);
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);

        _clock = clock ?? TimeProvider.System;
        _rate = bytesPerSecond;
        _capacity = capacity > 0 ? capacity : Math.Max(bytesPerSecond, MinCapacity);
        _tokens = _capacity;
        _lastTimestamp = _clock.GetTimestamp();
    }

    /// <summary>当前速率（字节/秒）。0 表示不限速。</summary>
    public long Rate
    {
        get
        {
            lock (_gate)
            {
                return _rate;
            }
        }
    }

    /// <summary>桶容量。诊断用；恒 &gt; 0。</summary>
    public long Capacity => _capacity;

    public bool IsUnlimited => Rate <= 0;

    /// <summary>当前可用额度（可为负：表示欠账）。</summary>
    public double Tokens
    {
        get
        {
            lock (_gate)
            {
                Refill();
                return _tokens;
            }
        }
    }

    /// <summary>
    /// 热更新速率（配置热更新的唯一入口）。<c>&lt;= 0</c> → 视为不限速。
    /// 改速率前先把旧速率下的额度结算掉：否则"从 1 MB/s 调到 100 MB/s"会瞬间多出一大笔额度。
    /// </summary>
    public void UpdateRate(long bytesPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytesPerSecond);

        lock (_gate)
        {
            Refill();
            _rate = bytesPerSecond;
            if (_rate <= 0)
            {
                _tokens = _capacity;
            }
            else
            {
                _tokens = Math.Min(_tokens, _capacity);
            }
        }
    }

    /// <summary>
    /// 尝试取走 <paramref name="bytes"/> 字节的额度。不足 → false（调用方自己决定等多久）。
    /// 不限速时恒 true，且不记账。
    /// </summary>
    public bool TryConsume(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);

        lock (_gate)
        {
            if (_rate <= 0)
            {
                return true;
            }

            if (bytes == 0)
            {
                return true;
            }

            Refill();
            if (_tokens >= bytes)
            {
                _tokens -= bytes;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// 距离"能取走 <paramref name="bytes"/> 字节"还要多久。已够 → <see cref="TimeSpan.Zero"/>。
    /// 不限速 → <see cref="TimeSpan.Zero"/>。请求大于容量时按"攒满容量"计算（见 <see cref="WaitAsync"/>）。
    /// </summary>
    public TimeSpan Cost(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);

        lock (_gate)
        {
            if (_rate <= 0 || bytes == 0)
            {
                return TimeSpan.Zero;
            }

            Refill();

            var threshold = Threshold(bytes);
            if (_tokens >= threshold)
            {
                return TimeSpan.Zero;
            }

            var seconds = (threshold - _tokens) / _rate;
            return seconds <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(seconds);
        }
    }

    /// <summary>
    /// 等到额度够为止。**请求大于容量时按"攒满桶"等待，然后一次扣掉全部请求量并允许欠账** ——
    /// 否则一个 16 MiB 块（大于桶）在 <see cref="TryConsume"/> 的判据下永远等不到，
    /// 表现为限速开启后同步直接停摆。
    /// </summary>
    public async ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            TimeSpan delay;
            lock (_gate)
            {
                if (_rate <= 0 || bytes == 0)
                {
                    return;
                }

                Refill();

                var threshold = Threshold(bytes);
                if (_tokens >= threshold)
                {
                    // 可能扣成负数：那是"欠账"，后续请求会替它多等。
                    _tokens -= bytes;
                    return;
                }

                delay = TimeSpan.FromSeconds((threshold - _tokens) / _rate);
            }

            if (delay <= TimeSpan.Zero)
            {
                // 理论上不可达（同一把锁里算出来的）。留一个最小等待，避免变成忙等。
                delay = TimeSpan.FromMilliseconds(1);
            }

            await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
        }
    }

    /// <summary>能放行的门槛：请求量与容量取小。大于容量的请求只能等"桶满"。</summary>
    private int Threshold(int bytes) => (int)Math.Min(bytes, Math.Min(_capacity, int.MaxValue));

    /// <summary>按经过的时间补额度，上限 <see cref="_capacity"/>。调用方必须已持有 <see cref="_gate"/>。</summary>
    private void Refill()
    {
        var now = _clock.GetTimestamp();
        if (_rate > 0 && now != _lastTimestamp)
        {
            var elapsed = _clock.GetElapsedTime(_lastTimestamp, now);
            _tokens = Math.Min(_capacity, _tokens + (elapsed.TotalSeconds * _rate));
        }

        _lastTimestamp = now;
    }
}
