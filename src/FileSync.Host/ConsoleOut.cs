using System.Text;

namespace FileSync.Host;

/// <summary>
/// 进程的**唯一**控制台出口（<c>tools/check-observability.sh</c> 会断言这一点）。
///
/// 存在的理由不是"封装 Console"，而是把两件事分开：
///
/// 1. **CLI 的输出是产品契约**。<c>--json</c> 的字节、用法行的顺序、错误写 stderr 还是 stdout，
///    都有人（脚本、UI、用户）在依赖。这些必须能在一处被审阅，而不是散落在 8 个文件里。
/// 2. **运行期日志不是 CLI 输出**。它要带级别与 EventId、要能被重定向到文件、要能整体关掉。
///    把它和 <c>Console.WriteLine</c> 混在一起，后果是"日志关不掉"或"JSON 被一行日志污染"。
///
/// 所以：CLI 输出走这里，运行期日志走 <see cref="HostDiagnostics.Log"/>（它内部也走这里，
/// 但走的是 stderr）。
/// </summary>
internal static class ConsoleOut
{
    /// <summary>
    /// 常驻命令（<c>--pull --watch</c>）用：压掉每轮重复的面向用户行。
    /// 只影响 <see cref="Line(string)"/>；错误仍走 stderr —— 常驻进程出错时更需要看到原因。
    /// 进程级开关，只有常驻命令会置位。
    /// </summary>
    public static bool Quiet { get; set; }

    /// <summary>stdout 一行。<c>--json</c> 与面向用户的正常结果都走它。</summary>
    public static void Line(string message)
    {
        if (!Quiet)
        {
            Console.WriteLine(message);
        }
    }

    public static void Line()
    {
        if (!Quiet)
        {
            Console.WriteLine();
        }
    }

    /// <summary>常驻命令的状态行：不受 <see cref="Quiet"/> 影响（每轮都刷会淹没终端，只在状态变化时用）。</summary>
    public static void Note(string message) => Console.WriteLine(message);

    /// <summary>stderr 一行。诊断、警告、错误都走它 —— stdout 留给可解析的输出。</summary>
    public static void Error(string message) => Console.Error.WriteLine(message);

    /// <summary>
    /// stderr 的 <see cref="TextWriter"/>。给需要"逐行写"的组件用（日志器、栈打印），
    /// 这样它们不必自己碰 <c>Console</c>，<c>check-observability</c> 的"唯一出口"断言也还能成立。
    /// </summary>
    public static TextWriter ErrorStream => Console.Error;

    public static void Flush()
    {
        Console.Out.Flush();
        Console.Error.Flush();
    }

    /// <summary>
    /// 把控制台编码设成 UTF-8。放在这里是因为它同样是"进程级的控制台设置"，
    /// 而不是某条命令的业务逻辑。
    /// </summary>
    public static void EnsureUtf8() => Console.OutputEncoding = Encoding.UTF8;

    /// <summary>
    /// 注册 Ctrl+C：**取消而不是立即退出**，让收尾（提交中的事务、TLS 关闭）有机会跑。
    /// 注意 <c>e.Cancel = true</c> 是必须的 —— 不设的话进程在处理器返回前就死了。
    /// </summary>
    public static void OnCancel(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            handler();
        };
    }
}
