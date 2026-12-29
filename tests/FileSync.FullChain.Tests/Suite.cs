using System.Diagnostics;
using System.Globalization;

namespace FileSync.FullChain.Tests;

/// <summary>极简断言外壳：输出格式与仓内其它自检一致（PASS/FAIL 行 + 末尾 RESULT）。</summary>
internal static class Suite
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly object Gate = new();
    private static long _lastProgressMs;
    private static volatile string _current = "(启动)";
    private static Timer? _watchdog;

    public static int Checks { get; private set; }

    public static int Failures { get; private set; }

    /// <summary>
    /// 停滞看门狗：超过 <paramref name="stall"/> 既没有新分组也没有新断言，就打印卡在哪个分组
    /// 并以退出码 2 结束。存在的理由：CI 上曾因协议层零长度帧死锁而空转到被手动取消 ——
    /// 「挂起」必须是可见的失败，而不是一小时的静默。
    /// </summary>
    public static void StartWatchdog(TimeSpan? stall = null)
    {
        var limit = stall ?? TimeSpan.FromSeconds(180);
        Touch();
        _watchdog = new Timer(_ =>
        {
            if (Clock.ElapsedMilliseconds - Interlocked.Read(ref _lastProgressMs) < limit.TotalMilliseconds)
            {
                return;
            }

            lock (Gate)
            {
                Console.Out.Flush();
                Console.Error.WriteLine(
                    $"\nWATCHDOG: 已停滞 {(Clock.ElapsedMilliseconds - Interlocked.Read(ref _lastProgressMs)) / 1000.0:F0}s，" +
                    $"卡在 [{_current}]（checks={Checks} failed={Failures}）");
                Console.Error.WriteLine("WATCHDOG: 判定为挂起（超时后无任何分组/断言推进）");
                Console.Error.Flush();
                Environment.Exit(2);
            }
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public static void Section(string title)
    {
        _current = title;
        Touch();
        Console.WriteLine($"\n== {title} ==");
    }

    public static void Check(string name, bool condition, string? detail = null)
    {
        Touch();
        Checks++;
        if (condition)
        {
            Console.WriteLine(detail is null ? $"  PASS  {name}" : $"  PASS  {name}  （{detail}）");
            return;
        }

        Failures++;
        Console.WriteLine(detail is null ? $"  FAIL  {name}" : $"  FAIL  {name}  （{detail}）");
    }

    public static void Metric(string name, FormattableString value) =>
        Console.WriteLine($"  METRIC {name}={value.ToString(CultureInfo.InvariantCulture)}");

    public static int Finish()
    {
        _watchdog?.Dispose();
        _watchdog = null;
        Console.WriteLine($"\nchecks={Checks} failed={Failures}");
        Console.WriteLine(Failures == 0 ? "RESULT=PASS" : "RESULT=FAIL");
        return Failures == 0 ? 0 : 1;
    }

    private static void Touch() =>
        Interlocked.Exchange(ref _lastProgressMs, Clock.ElapsedMilliseconds);
}
