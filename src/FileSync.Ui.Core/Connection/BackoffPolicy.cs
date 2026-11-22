namespace FileSync.Ui.Core.Connection;

/// <summary>
/// 重连退避。2^n 秒、封顶 30 s，再叠一个小的确定性抖动。
/// 纯函数，便于单测；抖动只用 attempt 推导，不依赖随机数，
/// 这样同一 attempt 的结果可复现。
/// </summary>
public static class BackoffPolicy
{
    /// <summary>封顶等待时间。</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);

    /// <summary>计算第 attempt 次失败后的等待时间。attempt 从 0 开始。</summary>
    public static TimeSpan NextDelay(int attempt)
    {
        if (attempt < 0)
        {
            attempt = 0;
        }

        // 2^n，但当 n 很大时用移位会溢出，先夹到 5（32 秒）再算。
        var seconds = Math.Pow(2, Math.Min(attempt, 5));
        var jitterMs = (attempt * 137) % 500;
        var total = TimeSpan.FromSeconds(seconds) + TimeSpan.FromMilliseconds(jitterMs);
        return total > MaxDelay ? MaxDelay : total;
    }
}
