using System.Collections.Concurrent;
using FileSync.Core.Diagnostics;

namespace FileSync.Host;

/// <summary>
/// 组合根里的诊断服务。Host 是唯一知道"日志去哪"的地方：
/// 库只认 <see cref="ILogger"/> 接口，写给 stdout 还是文件由这里决定。
///
/// **默认级别是 Warn**。理由来自 <c>tools/bench-transfer.sh</c>：它把 <c>--pull --json</c>
/// 的 stderr 与 stdout 一起抓进变量再按行解析，正常路径上多一行 Info 虽然不会误匹配 key，
/// 但"默认安静、要查时再开"是日志该有的默认值。用环境变量 <c>FSYNC_LOG=info|debug|error</c> 打开。
/// </summary>
internal static class HostDiagnostics
{
    public static ILogger Log { get; set; } = new ConsoleLogger(MinimumLevel());

    public static IMetrics Metrics { get; set; } = new ConsoleMetrics();

    private static LogLevel MinimumLevel() => Environment.GetEnvironmentVariable("FSYNC_LOG") switch
    {
        null or "" => LogLevel.Warn,
        var v when v.Equals("debug", StringComparison.OrdinalIgnoreCase) => LogLevel.Debug,
        var v when v.Equals("info", StringComparison.OrdinalIgnoreCase) => LogLevel.Info,
        var v when v.Equals("warn", StringComparison.OrdinalIgnoreCase) => LogLevel.Warn,
        var v when v.Equals("error", StringComparison.OrdinalIgnoreCase) => LogLevel.Error,
        _ => LogLevel.Warn,
    };
}

/// <summary>
/// 把日志写到 stderr。**不能写 stdout**：stdout 是 CLI 的契约面（<c>--json</c>、用法、结果），
/// 日志混进去会让解析方拿到"看起来合法但多了几行"的输出。
/// </summary>
internal sealed class ConsoleLogger(LogLevel minimum) : ILogger
{
    public bool IsEnabled(LogLevel level) => level >= minimum;

    public void Log(EventId id, LogLevel level, string message) => Write(id, level, message, error: null);

    public void Log(EventId id, LogLevel level, string message, Exception error) =>
        Write(id, level, message, error);

    private static void Write(EventId id, LogLevel level, string message, Exception? error)
    {
        // 一行一条，字段顺序固定：时间 级别 事件号/编号 消息。
        // 不做 JSON 输出：日志是给人 grep 的，结构化字段已经有事件号了。
        ConsoleOut.Error(
            $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {Tag(level)} {id.Name}/{id.Value} {message}");

        if (error is not null)
        {
            ConsoleOut.Error(error.ToString());
        }
    }

    private static string Tag(LogLevel level) => level switch
    {
        LogLevel.Debug => "DBUG",
        LogLevel.Info => "INFO",
        LogLevel.Warn => "WARN",
        _ => "ERRO",
    };
}

/// <summary>
/// 进程内的度量表。只服务低频量（tick、重连、队列深度），不是每块的计数器 ——
/// 那条路径上字符串 key 的哈希是稳定开销，块级的账由调用方用局部变量算完再汇总。
/// </summary>
internal sealed class ConsoleMetrics : IMetrics
{
    private readonly ConcurrentDictionary<string, long> _values = new(StringComparer.Ordinal);

    public void Increment(string name, long delta = 1) =>
        _values.AddOrUpdate(name, delta, (_, current) => current + delta);

    public void Observe(string name, long value) => _values[name] = value;

    public IReadOnlyDictionary<string, long> Snapshot() =>
        new Dictionary<string, long>(_values, StringComparer.Ordinal);
}
