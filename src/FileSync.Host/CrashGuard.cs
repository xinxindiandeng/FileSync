using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FileSync.Core;
using FileSync.Core.Diagnostics;
using FileSync.Storage;

namespace FileSync.Host;

/// <summary>HOST-M08 的安装参数。目录可注入：崩溃时不该再依赖环境变量能不能读到。</summary>
internal readonly record struct CrashGuardOptions(string Dir, int Keep, bool IncludeLogTail)
{
    /// <summary>
    /// 生产取值。<c>FSYNC_CRASH_DIR</c> 覆盖目录 —— 门禁用它把包引到临时目录，
    /// 支持场景则可以把包引到数据盘（系统盘满的时候恰恰最需要出包）。
    /// </summary>
    public static CrashGuardOptions FromEnvironment() => new(
        Environment.GetEnvironmentVariable("FSYNC_CRASH_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Join(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FSync",
                "crash"),
        Keep: 10,
        IncludeLogTail: true);
}

/// <summary>
/// 崩溃兜底：进程最后一次呼吸时，在磁盘上留一份**能复现问题但不含业务数据**的材料。
///
/// <para>
/// 三层，缺一层就有一类崩溃死得无声无息：
/// </para>
/// <list type="number">
/// <item><b>Main 的 catch</b>（<see cref="HandleFatal"/>）—— 唯一能给出退出码 <c>70</c> 的地方。
/// <c>AppDomain.UnhandledException</c> 改不了退出码：进程由运行时终止，
/// 它写在 <c>Environment.ExitCode</c> 里的值根本不会被读。</item>
/// <item><b><c>AppDomain.UnhandledException</c></b>（<see cref="OnUnhandled"/>）——
/// 非 Main 线程、终结器线程上的异常只能被它看到。它保现场，但不保退出码。</item>
/// <item><b><c>TaskScheduler.UnobservedTaskException</c></b>（<see cref="OnUnobserved"/>）——
/// 被丢掉的 faulted Task 不会终止进程，却意味着一个 bug；顺手记下并标记 observed，
/// 否则它会在 GC 之后升级成"未处理异常"，把"已记录"变成"猝死"。</item>
/// </list>
///
/// <para>
/// <b>2 秒预算不是靠计时器</b>：计时器只能发现超时，撤不回已经花掉的时间。
/// 这里用两件事结构性保证 —— 不碰索引（崩在库上时读库就是第二次故障）、
/// 日志尾只读文件末尾 512 KiB（与文件多大无关）。做到这两点，剩下的只有几 KB 的落盘。
/// </para>
/// </summary>
internal static class CrashGuard
{
    /// <summary>未处理异常的退出码。见开发文档 §10.7 的退出码空间（全仓唯一分配）。</summary>
    public const int ExitCodeUnhandled = 70;

    /// <summary>栈截断上限。8 KiB 够看清"崩在哪一层"，也小到能整段贴进工单。</summary>
    private const int StackBytes = 8 * 1024;

    /// <summary>异常消息截断上限。SQL 报错会把整条语句塞进消息里。</summary>
    private const int MessageChars = 1024;

    private const int LogTailLines = 2000;

    /// <summary>日志尾只读文件末尾这么多字节。见类注释：预算是结构性的，不是计时性的。</summary>
    private const int LogTailBytes = 512 * 1024;

    private const string TruncatedMark = "\n…（已截断）";

    private static int _installed;
    private static int _entered;
    private static int _attachCount;
    private static CrashGuardOptions _options = CrashGuardOptions.FromEnvironment();

    internal static bool IsInstalled => Volatile.Read(ref _installed) == 1;

    /// <summary>真正挂上处理器的次数。幂等性的证据：第二次 Install 不再加分。</summary>
    internal static int AttachCount => Volatile.Read(ref _attachCount);

    /// <summary>
    /// 完整包写不出时的落点。**刻意不是崩溃目录** —— 目录不可写正是它失败的常见原因，
    /// 往一个写不进去的地方再写一次只是重复失败。
    /// </summary>
    internal static string FallbackDirectory { get; set; } = Path.GetTempPath();

    /// <summary>
    /// 挂处理器。**幂等**：钩子是进程级的，挂两次只会让同一次崩溃写两份包
    /// （而"哪一份是真的"没有答案）。
    /// </summary>
    public static void Install(CrashGuardOptions options)
    {
        _options = options;

        if (Interlocked.Exchange(ref _installed, 1) == 1)
        {
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        _ = Interlocked.Increment(ref _attachCount);
    }

    /// <summary>
    /// Main 的兜底 catch。返回值直接当退出码用，所以调用方必须 <c>return</c> 它 ——
    /// 这是"退出码只有一个来源"唯一能落实的地方。
    /// </summary>
    public static int HandleFatal(Exception ex)
    {
        _ = WriteGuarded(
            _options,
            ex,
            kind: "main-exception",
            exitCode: ExitCodeUnhandled,
            terminating: false,
            observed: null);

        return ExitCodeUnhandled;
    }

    private static void OnUnhandled(object? sender, UnhandledExceptionEventArgs e)
    {
        // ExceptionObject 在理论上是 object。`InvalidCastException` 在这里等于"什么都不留"，
        // 所以宁可包一个自己的异常，把原始类型的名字写进消息。
        var ex = e.ExceptionObject as Exception
            ?? new InvalidOperationException(
                "非 Exception 的异常对象：" + (e.ExceptionObject?.GetType().FullName ?? "null"));

        // 不 Environment.Exit：文档 §10.8 要求退出只由一处负责。这里进程已经在死，
        // 写 70 只会让"我写的 70"和"运行时真正的退出码"两个数字打架。
        _ = WriteGuarded(
            _options,
            ex,
            kind: "unhandled",
            exitCode: null,
            terminating: e.IsTerminating,
            observed: null);
    }

    private static void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            // 不终止进程，所以日志尾照样采：这一刻进程是健康的，能读的都要读。
            HandleUnobserved(_options, e.Exception);
        }
        finally
        {
            // 无论包写没写成都要标记。不标记的话它会在 GC 后升级成未处理异常 ——
            // 把一个"已经记录在案"的问题变成进程猝死，是最没有收益的一种失败方式。
            e.SetObserved();
        }
    }

    /// <summary><c>UnobservedTaskException</c> 的处理体。抽出来是为了让自检能直接喂它一个异常。</summary>
    internal static void HandleUnobserved(CrashGuardOptions options, AggregateException ex) =>
        WriteGuarded(
            options,
            ex,
            kind: "unobserved-task",
            exitCode: null,
            terminating: false,
            observed: true);

    /// <summary>
    /// 写包（完整 → 降级最小）。返回完整包的路径；降级或彻底失败时返回 <c>null</c>。
    /// 返回路径不是为了测试方便：调用方（自检、门禁）要靠它证明"包真的在磁盘上"。
    /// </summary>
    internal static string? WriteGuarded(
        CrashGuardOptions options,
        Exception ex,
        string kind,
        int? exitCode,
        bool terminating,
        bool? observed)
    {
        var facts = BuildFacts(ex, kind, exitCode, terminating, observed);

        // 递归保护：处理过程中再崩（同一线程重入）时不再尝试完整包。
        // 此刻"上一次为什么失败"比"这一次为什么不成功"更值得留下。
        if (Interlocked.Exchange(ref _entered, 1) == 1)
        {
            _ = TryWriteMinimal(facts, "reentered");
            return null;
        }

        try
        {
            return WriteBundle(options, facts);
        }
        catch (Exception writeEx)
        {
            // 崩溃处理器里没有"不预期"的异常：任何失败都只能降级，绝不能冒出去 ——
            // 冒出去 = 进程当场终止，连最小包都留不下。异常清单为这一条单独记账。
            _ = TryWriteMinimal(facts, writeEx.GetType().Name);
            return null;
        }
        finally
        {
            Volatile.Write(ref _entered, 0);
        }
    }

    /// <summary>完整崩溃包。同步写 + 原子提交，返回最终路径。</summary>
    internal static string WriteBundle(CrashGuardOptions options, CrashFacts facts)
    {
        Directory.CreateDirectory(options.Dir);
        var target = NewPath(options.Dir, facts.Kind);
        var temp = target + ".tmp";

        var model = BuildModel(facts, options.IncludeLogTail);

        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(
                stream,
                new JsonWriterOptions
                {
                    Indented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }))
            {
                DiagnosticsBundle.WriteJson(writer, model);
            }

            // 同步提交：崩溃处理器不能 await，而 CommitAsync 的实现体没有一处 await，
            // 所以两者共用同一段代码（见 AtomicWriter.Commit）。
            var outcome = AtomicWriter.Commit(temp, target);
            if (outcome != CommitOutcome.Committed)
            {
                throw new StorageException($"崩溃包落地失败：{outcome}");
            }
        }
        catch (Exception)
        {
            // 半截的 .tmp 比没有包更坏：拿到它的人会以为现场就是这样。至少别留下它。
            TryDelete(temp);
            throw;
        }

        _ = DiagnosticsBundle.Sweep(options.Dir, options.Keep, "crash-*.json");
        return target;
    }

    /// <summary>
    /// 最小包：一行 JSON，手拼不用序列化器 —— 此时能出错的地方越少越好。
    /// 落 temp 而不是崩溃目录，理由见 <see cref="FallbackDirectory"/>。
    /// </summary>
    internal static string? TryWriteMinimal(CrashFacts facts, string reason)
    {
        var target = Path.Join(
            FallbackDirectory,
            $"fsync-crash-{facts.Kind}-{DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture)}.json");

        try
        {
            Directory.CreateDirectory(FallbackDirectory);
            var text = "{\"minimal\":true"
                + ",\"kind\":\"" + DiagnosticsBundle.Escape(facts.Kind) + "\""
                + ",\"exceptionType\":\"" + DiagnosticsBundle.Escape(facts.ExceptionType) + "\""
                + ",\"exitCode\":" + (facts.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "null")
                + ",\"reason\":\"" + DiagnosticsBundle.Escape(reason) + "\""
                + ",\"message\":\"" + DiagnosticsBundle.Escape(facts.Message) + "\""
                + "}";

            // 这里**不**用原子写：目标是"有东西可看"，不是"完美落地"。
            File.WriteAllText(target, text);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 连临时目录都写不了：到此为止，不再尝试。stderr 这时也不一定还在。
            return null;
        }
    }

    private static BundleModel BuildModel(CrashFacts facts, bool includeLogTail)
    {
        var roots = BuildRoots();
        var lines = new List<string>();

        var source = "disabled";
        if (includeLogTail)
        {
            var (tail, from) = DiagnosticsBundle.ReadLogTail(LogTailLines);
            source = from;

            // 从最新往回装：崩溃现场最相关的是最后几行，超预算就丢最旧的。
            var bytes = 0;
            for (var i = tail.Count - 1; i >= 0; i--)
            {
                var redacted = Redaction.RedactPaths(tail[i], roots);
                bytes += Encoding.UTF8.GetByteCount(redacted);
                if (bytes > LogTailBytes)
                {
                    break;
                }

                lines.Insert(0, redacted);
            }
        }

        return new BundleModel(
            DateTime.UtcNow,
            Folders: [],
            Peers: [],
            new Dictionary<string, long>(HostDiagnostics.Metrics.Snapshot(), StringComparer.Ordinal),
            lines,
            source,
            IndexState: "skipped:crash",
            DbToken: "<db:unknown>",
            ConfigStructureJson: "{}",
            ConfigError: null,
            facts);
    }

    private static CrashFacts BuildFacts(
        Exception ex,
        string kind,
        int? exitCode,
        bool terminating,
        bool? observed)
    {
        var roots = BuildRoots();

        // 消息与栈都要脱敏：栈里带源码绝对路径（`in G:\...\Program.cs:line 30`），
        // 消息里常带被打开的文件名。这两处是崩溃包最可能泄露的地方。
        return new CrashFacts(
            kind,
            exitCode,
            terminating,
            observed,
            ex.GetType().FullName ?? ex.GetType().Name,
            ErrorCodeOf(ex),
            TruncateChars(Redaction.RedactPaths(ex.Message, roots), MessageChars),
            TruncateBytes(Redaction.RedactPaths(ex.StackTrace ?? string.Empty, roots), StackBytes),
            InnerTypes(ex));
    }

    private static List<(string Prefix, string Token)> BuildRoots()
    {
        var roots = new List<(string, string)>(6);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<home>");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "<appdata>");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "<roaming>");
        Add(Path.GetTempPath(), "<temp>");
        Add(Directory.GetCurrentDirectory(), "<cwd>");

        var logPath = HostDiagnostics.LogFilePath;
        if (!string.IsNullOrEmpty(logPath))
        {
            roots.Add((logPath, "<log>"));
        }

        return roots;

        void Add(string path, string token)
        {
            if (!string.IsNullOrEmpty(path))
            {
                roots.Add((path, token));
            }
        }
    }

    /// <summary>只认我们自己的错误码：别的异常没有码，写 null 比编一个更像实话。</summary>
    private static string? ErrorCodeOf(Exception ex) => ex switch
    {
        ConfigException config => config.Code.ToString(),
        _ => null,
    };

    private static IReadOnlyList<string> InnerTypes(Exception ex)
    {
        var types = new List<string>(2);
        var inner = ex.InnerException;
        while (inner is not null && types.Count < 5)
        {
            types.Add(inner.GetType().FullName ?? inner.GetType().Name);
            inner = inner.InnerException;
        }

        return types;
    }

    private static string NewPath(string dir, string kind) => Path.Join(
        dir,
        $"crash-{kind}-{DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture)}.json");

    private static string TruncateChars(string s, int max) =>
        s.Length <= max ? s : string.Concat(s.AsSpan(0, max), TruncatedMark);

    private static string TruncateBytes(string s, int max)
    {
        if (Encoding.UTF8.GetByteCount(s) <= max)
        {
            return s;
        }

        var budget = max - Encoding.UTF8.GetByteCount(TruncatedMark);
        var cut = Math.Min(s.Length, Math.Max(budget, 0));

        // 逐步回退到字节预算内；一次退 1/8 而不是逐字符（长栈上逐字符是 O(n²)）。
        while (cut > 0 && Encoding.UTF8.GetByteCount(s.AsSpan(0, cut)) > budget)
        {
            cut -= Math.Max(cut / 8, 1);
        }

        // 别把代理对切成半个（那样序列化出来是替换字符，读的人会以为栈坏了）。
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1]))
        {
            cut--;
        }

        return string.Concat(s.AsSpan(0, cut), TruncatedMark);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉就留着。它叫 *.tmp，不叫 *.json，不会被误当成一份诊断包。
        }
    }

    /// <summary>
    /// 门禁探针：只用来在 CI 里制造一次**真**崩溃（<c>tools/check-crash.sh</c>）。
    /// 存在的理由：崩溃处理器的全部约束都来自"进程正在死"，那个时刻造不出来就证明不了。
    /// </summary>
    internal static async Task<int> RunProbeAsync(string mode)
    {
        // 探针消息里放真实绝对路径 + 真实文件名，用来验证脱敏管道在崩溃路径上真的跑过。
        var secret = Path.Join(Path.GetTempPath(), "工资表-2026.txt");

        // 先落一条日志再崩。这行不是仪式：它把"崩溃前最后一条日志是否已经到磁盘"
        // 变成可判定的事实 —— 否则日志尾为空时，分不清是没写、没 flush，还是读不到。
        if (HostDiagnostics.Log.IsEnabled(LogLevel.Info))
        {
            HostDiagnostics.Log.Log(
                LogEvents.CrashProbeStart,
                LogLevel.Info,
                $"崩溃探针启动（{mode}）：故意制造一次未处理异常",
                [new LogField("mode", mode)]);
        }

        if (mode == "thread")
        {
            var thread = new Thread(
                () => throw new InvalidOperationException($"崩溃探针（非 Main 线程）：无法读取 {secret}"))
            {
                IsBackground = false,
                Name = "fsync-crash-probe",
            };
            thread.Start();

            // 等进程被运行时终止。10 s 只是保险丝：钩子要是坏了，门禁拿到的是"没有包"，
            // 而不是"卡住不动"。
            await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            return 1;
        }

        // 默认走 Main：由顶层 catch 落包并给出 70。这才是文档里那个退出码的来源。
        throw new InvalidOperationException($"崩溃探针（Main）：无法读取 {secret}");
    }
}
