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
/// 一条具名字段。存在的理由：<b>消息是给人读的，字段是给机器查的</b>。
/// "块 7 校验不符（期望 abc，实得 def）"能读，但要统计"哪个块最常出错"就得靠字段。
///
/// <para>
/// 为什么不是 <c>object[]</c> / <c>Dictionary</c>：每次日志都分配一个数组或字典，
/// 在每秒上千条时就变成了 GC 压力。调用点写成
/// <c>[new LogField("blockIndex", i), new LogField("expected", want)]</c> 时，
/// 目标类型是 <see cref="ReadOnlySpan{T}"/>，C# 会把它放在栈上（编译器生成的内联数组），
/// **一次都不进堆**。这也正是"热路径必须先判 <c>IsEnabled</c>"的同一个理由。
/// </para>
/// </summary>
public readonly record struct LogField(string Key, object? Value);

/// <summary>
/// 运行期日志。**热路径上的调用必须先判 <see cref="IsEnabled"/>**：
/// 字符串插值发生在调用方，不判就等于"日志关着也照样分配"。
///
/// <para>
/// 四个重载是有意重复的：字段用 <see cref="ReadOnlySpan{T}"/> 传，不能给"可选参数"设默认值
/// （<c>default</c> 的 span 与"没有字段"在语义上等价，但调用点会写出 <c>default</c>，读起来更差），
/// 也不该为了少写两个重载就用 <c>IReadOnlyList&lt;LogField&gt;</c> —— 那必然分配。
/// </para>
/// </summary>
public interface ILogger
{
    bool IsEnabled(LogLevel level);

    void Log(EventId id, LogLevel level, string message);

    void Log(EventId id, LogLevel level, string message, Exception error);

    void Log(EventId id, LogLevel level, string message, ReadOnlySpan<LogField> fields);

    void Log(EventId id, LogLevel level, string message, ReadOnlySpan<LogField> fields, Exception error);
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

    public void Log(EventId id, LogLevel level, string message, ReadOnlySpan<LogField> fields)
    {
    }

    public void Log(EventId id, LogLevel level, string message, ReadOnlySpan<LogField> fields, Exception error)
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

/// <summary>
/// 进程内的日志环形缓冲（默认 2000 行，与诊断包里"日志尾 2000 行"同一个数）。
///
/// <para>
/// 为什么需要它：<c>--diagnostics</c> 是**另一个进程**。只写 stderr 的日志它一行都拿不到，
/// 而"把 stderr 重定向到文件"是调用方的事、不可靠（服务方式启动时根本没有终端）。
/// 所以日志同时进这个缓冲 + 落文件；包里优先取文件尾，文件不可用时退到缓冲。
/// </para>
/// <para>
/// 存的是**已渲染好的整行**，不是结构化记录：缓冲区的寿命只有"写盘之前"，
/// 保留对象图只会让快照与渲染两处逻辑漂移。
/// </para>
/// </summary>
public sealed class LogBuffer
{
    public const int DefaultCapacity = 2000;

    private readonly string[] _lines;
    private readonly object _gate = new();
    private int _next;
    private int _count;

    public LogBuffer(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _lines = new string[capacity];
    }

    public int Capacity => _lines.Length;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public void Add(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return;
        }

        lock (_gate)
        {
            _lines[_next] = line;
            _next = (_next + 1) % _lines.Length;
            if (_count < _lines.Length)
            {
                _count++;
            }
        }
    }

    /// <summary>按写入顺序返回（最旧的在前）。返回副本，调用方拿到的数组不会被后续写入改掉。</summary>
    public string[] Snapshot()
    {
        lock (_gate)
        {
            var result = new string[_count];
            var start = _count == _lines.Length ? _next : 0;
            for (var i = 0; i < _count; i++)
            {
                result[i] = _lines[(start + i) % _lines.Length];
            }

            return result;
        }
    }
}
