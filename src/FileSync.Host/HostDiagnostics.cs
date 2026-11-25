using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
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
    /// <summary>日志尾缓冲：诊断包在文件不可用时退到这里。</summary>
    public static LogBuffer Buffer { get; } = new();

    private static readonly FileLogSink? FileSink = FileLogSink.TryOpen(FileLogSink.ResolvePath());

    public static string? LogFilePath => FileSink?.Path;

    public static ILogger Log { get; set; } = new ConsoleLogger(
        MinimumLevel(),
        JsonMode(),
        ConsoleOut.ErrorStream,
        Buffer,
        FileSink);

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

    /// <summary>
    /// <c>FSYNC_LOG_JSON=1</c> 时两处都写 JSON 行。默认给人看：
    /// 守护进程的日志第一读者是排障的人，第二读者才是脚本。
    /// </summary>
    private static bool JsonMode() =>
        Environment.GetEnvironmentVariable("FSYNC_LOG_JSON") is { Length: > 0 } v
        && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 把日志写到 stderr（和日志文件）。**不能写 stdout**：stdout 是 CLI 的契约面
/// （<c>--json</c>、用法、结果），日志混进去会让解析方拿到"看起来合法但多了几行"的输出。
///
/// <para>
/// 同一条记录渲染两次：<b>文本</b>给人看（<c>ts LVL name/id msg k=v …</c>），
/// <b>JSON</b>给程序看（<c>FSYNC_LOG_JSON=1</c>）。两个渲染器共用同一份字段，
/// 所以"人看到的"和"机器读到的"不会漂移 —— 这正是不在调用点直接拼 JSON 的原因。
/// </para>
/// </summary>
internal sealed class ConsoleLogger(
    LogLevel minimum,
    bool json = false,
    TextWriter? text = null,
    LogBuffer? buffer = null,
    FileLogSink? file = null) : ILogger
{
    private readonly TextWriter _text = text ?? ConsoleOut.ErrorStream;
    private readonly object _gate = new();

    public bool IsEnabled(LogLevel level) => level >= minimum;

    public void Log(EventId id, LogLevel level, string message) =>
        Write(id, level, message, fields: default, error: null);

    public void Log(EventId id, LogLevel level, string message, Exception error) =>
        Write(id, level, message, fields: default, error);

    public void Log(EventId id, LogLevel level, string message, ReadOnlySpan<LogField> fields) =>
        Write(id, level, message, fields, error: null);

    public void Log(EventId id, LogLevel level, string message, ReadOnlySpan<LogField> fields, Exception error) =>
        Write(id, level, message, fields, error);

    private void Write(EventId id, LogLevel level, string message, ReadOnlySpan<LogField> fields, Exception? error)
    {
        var stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var line = json
            ? RenderJson(stamp, id, level, message, fields)
            : RenderText(stamp, id, level, message, fields);

        lock (_gate)
        {
            _text.WriteLine(line);
        }

        buffer?.Add(line);
        file?.Write(line);

        if (error is not null)
        {
            // 栈单独成行：塞进同一行会让 grep 与阅读都变差，而它本来就是多行的。
            var stack = error.ToString();
            lock (_gate)
            {
                _text.WriteLine(stack);
            }

            buffer?.Add(stack);
            file?.Write(stack);
        }
    }

    /// <summary>人读格式：<c>2026-11-26T02:14:07.183Z WARN name/2103 消息 key=value</c></summary>
    private static string RenderText(
        string stamp, EventId id, LogLevel level, string message, ReadOnlySpan<LogField> fields)
    {
        var sb = new StringBuilder(96 + message.Length);
        sb.Append(stamp).Append(' ').Append(Tag(level)).Append(' ')
          .Append(id.Name).Append('/').Append(id.Value.ToString(CultureInfo.InvariantCulture))
          .Append(' ').Append(message);

        foreach (var f in fields)
        {
            sb.Append(' ').Append(f.Key).Append('=').Append(FormatTextValue(f.Value));
        }

        return sb.ToString();
    }

    /// <summary>
    /// 机器读格式：一行一个 JSON 对象。手写而不是 <c>JsonSerializer</c>：
    /// ① AOT 下反射序列化要额外配置；② 这条路径每秒可能上千次，不想为四个字段付元数据查找。
    /// </summary>
    private static string RenderJson(
        string stamp, EventId id, LogLevel level, string message, ReadOnlySpan<LogField> fields)
    {
        var sb = new StringBuilder(128 + message.Length);
        sb.Append("{\"ts\":");
        AppendJsonString(sb, stamp);
        sb.Append(",\"lvl\":");
        AppendJsonString(sb, Tag(level).ToLowerInvariant());
        sb.Append(",\"evt\":");
        AppendJsonString(sb, id.Name);
        sb.Append(",\"id\":").Append(id.Value.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"msg\":");
        AppendJsonString(sb, message);

        if (fields.Length > 0)
        {
            sb.Append(",\"f\":{");
            var first = true;
            foreach (var f in fields)
            {
                if (!first)
                {
                    sb.Append(',');
                }

                first = false;
                AppendJsonString(sb, f.Key);
                sb.Append(':');
                AppendJsonValue(sb, f.Value);
            }

            sb.Append('}');
        }

        return sb.Append('}').ToString();
    }

    private static string Tag(LogLevel level) => level switch
    {
        LogLevel.Debug => "DBUG",
        LogLevel.Info => "INFO",
        LogLevel.Warn => "WARN",
        _ => "ERRO",
    };

    /// <summary>文本模式下的值：含空格/引号/等号就加引号，否则裸写（方便 <c>k=v</c> 直接 grep）。</summary>
    private static string FormatTextValue(object? value)
    {
        if (value is null)
        {
            return "null";
        }

        var s = value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        if (s.Length == 0)
        {
            return "\"\"";
        }

        foreach (var c in s)
        {
            if (c is ' ' or '"' or '=' or '\t' or '\r' or '\n')
            {
                var sb = new StringBuilder(s.Length + 2);
                AppendJsonString(sb, s);
                return sb.ToString();
            }
        }

        return s;
    }

    private static void AppendJsonValue(StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                return;
            case bool b:
                sb.Append(b ? "true" : "false");
                return;
            case int or long or short or byte or uint or ulong or ushort or sbyte:
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            case double or float or decimal:
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            case Enum e:
                AppendJsonString(sb, e.ToString());
                return;
            default:
                AppendJsonString(sb, value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                return;
        }
    }

    /// <summary>JSON 字符串转义。控制字符走 <c>\u00XX</c>，其余按 RFC 8259 最少转义。</summary>
    private static void AppendJsonString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
    }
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
