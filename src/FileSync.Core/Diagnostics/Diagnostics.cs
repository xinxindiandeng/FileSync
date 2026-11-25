namespace FileSync.Core.Diagnostics;

/// <summary>
/// 日志级别。刻意不引 <c>Microsoft.Extensions.Logging</c>：Core 的纪律是零外部依赖
/// （见 FileSync.Core.csproj 的注释），而这里需要的只是四个级别和一个事件号。
/// </summary>
public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

/// <summary>
/// 事件号。**数值是排障契约**：一旦发布就不再改，改了就等价于"同一个故障换了个名字"。
///
/// 分段：1xxx 存储 / 2xxx 传输 / 3xxx 扫描与索引 / 4xxx 守护循环 / 5xxx 冲突 / 6xxx IPC / 9xxx CLI。
/// <see cref="Name"/> 用点分小写（<c>domain.subject.action</c>），既给人读，也给 grep 用。
/// </summary>
public readonly record struct EventId(int Value, string Name)
{
    public override string ToString() => $"{Name}/{Value}";
}

/// <summary>
/// 运行期日志。**热路径上的调用必须先判 <see cref="IsEnabled"/>**：
/// 字符串插值发生在调用方，不判就等于"日志关着也照样分配"。
/// </summary>
public interface ILogger
{
    bool IsEnabled(LogLevel level);

    void Log(EventId id, LogLevel level, string message);

    void Log(EventId id, LogLevel level, string message, Exception error);
}

/// <summary>
/// 什么都不做的实现。存在的理由：库的构造函数不能强制要求日志（测试、CLI 的一次性命令
/// 都不需要），但也不能允许 <c>null</c>（那会让每个调用点都写 <c>?.Invoke</c>）。
/// </summary>
public sealed class NullLogger : ILogger
{
    public static readonly NullLogger Instance = new();

    private NullLogger()
    {
    }

    public bool IsEnabled(LogLevel level) => false;

    public void Log(EventId id, LogLevel level, string message)
    {
    }

    public void Log(EventId id, LogLevel level, string message, Exception error)
    {
    }
}

/// <summary>
/// 运行期度量。只服务"低频、需要被观察"的量（tick 次数、连续失败、重连次数、队列深度）；
/// **每块/每字节的计数不要走这里** —— 字符串 key 要哈希，那是热路径上的稳定开销，
/// 块级的账应当由调用方用局部变量累加、在结束时汇总一次。
/// </summary>
public interface IMetrics
{
    void Increment(string name, long delta = 1);

    /// <summary>记录一个瞬时值（队列深度、连续失败次数）。</summary>
    void Observe(string name, long value);

    IReadOnlyDictionary<string, long> Snapshot();
}

public sealed class NullMetrics : IMetrics
{
    public static readonly NullMetrics Instance = new();

    private NullMetrics()
    {
    }

    public void Increment(string name, long delta = 1)
    {
    }

    public void Observe(string name, long value)
    {
    }

    public IReadOnlyDictionary<string, long> Snapshot() =>
        new Dictionary<string, long>(0);
}
