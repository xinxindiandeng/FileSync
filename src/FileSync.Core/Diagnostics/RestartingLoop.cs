namespace FileSync.Core.Diagnostics;

/// <summary>
/// 一个"崩了要重来"的循环。抽出来的理由不是复用，是**可测**：
/// 自愈逻辑埋在 <c>DaemonData</c> 的两千行里时，唯一能验证它的方式是"真的让磁盘坏一次"，
/// 于是没人验证。这里的 <c>body</c> 与 <c>sleep</c> 都可注入，一次用例就能证明"连崩三次仍在跑"。
///
/// 语义有三条，都有用例钉住：
/// 1. <c>body</c> 抛异常 → 退避后重跑，连续失败计数 +1；
/// 2. <c>body</c> 正常返回 → **不重启**（它自己决定结束了，再拉起就是忙循环）；
/// 3. 取消 → 正常返回，不计失败（用户关掉程序不是故障）。
/// </summary>
public sealed class RestartingLoop
{
    /// <summary>退避序列：1s / 2s / 4s / 8s / 16s / 30s，之后恒定 30s。</summary>
    /// <remarks>
    /// 上限 30s 而不是继续翻倍：自动同步的可用性比"别打日志"重要。
    /// 真到了每分钟一次仍失败的地步，问题也不是靠退避解决的。
    /// </remarks>
    public static readonly TimeSpan[] DefaultBackoff =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30),
    ];

    private readonly ILogger _log;
    private readonly IMetrics _metrics;
    private readonly Func<int, TimeSpan> _backoff;
    private readonly Func<TimeSpan, CancellationToken, Task> _sleep;

    private int _consecutiveFailures;
    private long _restarts;

    public RestartingLoop(
        ILogger? log = null,
        IMetrics? metrics = null,
        Func<int, TimeSpan>? backoff = null,
        Func<TimeSpan, CancellationToken, Task>? sleep = null)
    {
        _log = log ?? NullLogger.Instance;
        _metrics = metrics ?? NullMetrics.Instance;
        _backoff = backoff ?? DefaultDelay;
        _sleep = sleep ?? DefaultSleep;
    }

    /// <summary>当前连续失败次数（成功后不清零 —— 成功就直接结束了，见语义 2）。</summary>
    public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

    /// <summary>累计重启次数，用于对外暴露"这个循环有多不稳"。</summary>
    public long TotalRestarts => Interlocked.Read(ref _restarts);

    /// <summary>
    /// 跑 <paramref name="body"/> 直到它正常返回或 <paramref name="ct"/> 取消。
    /// <paramref name="name"/> 只进日志，用来区分同一进程里的多个循环。
    /// </summary>
    public async Task RunAsync(string name, Func<CancellationToken, Task> body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);

        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;

            try
            {
                await body(ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                var failures = Interlocked.Increment(ref _consecutiveFailures);
                Interlocked.Increment(ref _restarts);

                _metrics.Increment("daemon.loop.failures");
                _metrics.Observe("daemon.loop.consecutiveFailures", failures);

                delay = _backoff(failures);

                // 前两次 Warn、三次起 Error：连续崩三次说明不是瞬时故障，
                // 级别不提上去，它会一直躺在正常日志中间。
                var level = failures >= 3 ? LogLevel.Error : LogLevel.Warn;
                if (_log.IsEnabled(level))
                {
                    _log.Log(
                        LogEvents.LoopRestarting,
                        level,
                        $"后台循环 {name} 第 {failures} 次异常，{delay.TotalSeconds:F0}s 后重启：{ex.Message}",
                        [
                            new LogField("loop", name),
                            new LogField("failures", failures),
                            new LogField("backoffSeconds", (long)delay.TotalSeconds),
                            new LogField("exception", ex.GetType().Name),
                        ],
                        ex);
                }
            }

            if (!await DelayAsync(delay, ct).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>返回 <c>false</c> 表示等待期间被取消，调用方应当直接退出。</summary>
    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        if (delay <= TimeSpan.Zero)
        {
            return !ct.IsCancellationRequested;
        }

        try
        {
            await _sleep(delay, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static TimeSpan DefaultDelay(int failures)
    {
        var index = Math.Min(failures - 1, DefaultBackoff.Length - 1);
        return index < 0 ? TimeSpan.Zero : DefaultBackoff[index];
    }

    private static Task DefaultSleep(TimeSpan delay, CancellationToken ct) =>
        Task.Delay(delay, ct);
}
