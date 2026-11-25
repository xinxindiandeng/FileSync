using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FileSync.Core;
using FileSync.Core.Diagnostics;
using FileSync.Storage;

namespace FileSync.Host;

internal sealed record DiagnosticsRequest(string? ConfigPath, string? DbPath, string? OutPath, bool Json);

/// <summary>
/// <c>--diagnostics</c>：把"这一次的现场"打成一份能直接贴进工单的 JSON。
///
/// <para>
/// 它是 <c>HOST-M08.WriteBundle</c> 的**手动入口** —— 崩溃时自动写的是同一个包，
/// 只是那份带异常与退出码。所以这里刻意不给异常字段填假值：手动生成时它就该是 <c>null</c>。
/// </para>
/// <para>
/// 三条纪律，任一条破了这个功能就没意义：
/// </para>
/// <list type="number">
/// <item><b>白名单</b>：只写文档列过的字段。不是"排除敏感字段"，是"没列的一律不写"。</item>
/// <item><b>可脱敏</b>：路径换记号、文件名换指纹、配置值 <c>&lt;redacted&gt;</c>。
/// 用户敢贴，才会有反馈。</item>
/// <item><b>自己也要能失败得体面</b>：索引打不开、日志文件不存在，都要照样产包并写明原因 ——
/// 恰恰是这种时候最需要诊断。</item>
/// </list>
/// </summary>
internal static class DiagnosticsCommand
{
    public static async Task<int> RunAsync(DiagnosticsRequest request, CancellationToken ct)
    {
        var configPath = request.ConfigPath ?? ConfigLoader.DefaultPath;

        AppConfig? config = null;
        string? configError = null;
        try
        {
            config = await ConfigLoader.LoadAsync(configPath, ct).ConfigureAwait(false);
        }
        catch (ConfigException ex)
        {
            // 配置坏了仍然要出包：这正是要看现场的时候。
            configError = ex.Code.ToString();
        }

        var dbPath = request.DbPath
            ?? (config is null
                ? IndexerCommand.DefaultDbPath
                : ConfigLoader.ResolveDbPath(config, configPath));

        var bundle = await DiagnosticsBundle.BuildAsync(
            new DiagnosticsInput(configPath, dbPath, config, configError),
            ct).ConfigureAwait(false);

        var target = request.OutPath is { Length: > 0 } outPath
            ? Path.GetFullPath(outPath)
            : DiagnosticsBundle.NewBundlePath(DateTime.UtcNow);

        string written;
        try
        {
            written = await DiagnosticsBundle.WriteAsync(bundle, target, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StorageException)
        {
            ConsoleOut.Error($"写诊断包失败：{ex.Message}");
            return 4;
        }

        DiagnosticsBundle.Sweep(Path.GetDirectoryName(written)!, keep: 10);

        if (request.Json)
        {
            ConsoleOut.Line(
                $"{{\"bundle\":\"{DiagnosticsBundle.Escape(written)}\",\"folders\":{bundle.FolderCount},"
                + $"\"logLines\":{bundle.LogLineCount},\"configError\":{(bundle.ConfigError is null ? "null" : $"\"{DiagnosticsBundle.Escape(bundle.ConfigError)}\"")}}}");
        }
        else
        {
            ConsoleOut.Line($"诊断包：{written}");
            ConsoleOut.Line($"  文件夹 {bundle.FolderCount} 个，日志尾 {bundle.LogLineCount} 行，索引 {bundle.IndexState}");

            if (bundle.ConfigError is not null)
            {
                ConsoleOut.Line($"  注意：配置读取失败（{bundle.ConfigError}），包内 folder 列表为空");
            }

            if (bundle.IndexState != "ok")
            {
                ConsoleOut.Line("  注意：索引不可读，包内 folder 统计为 0 —— 这本身就是最该看的信息");
            }
        }

        return 0;
    }
}

internal sealed record DiagnosticsInput(
    string ConfigPath,
    string DbPath,
    AppConfig? Config,
    string? ConfigError);

internal sealed record FolderFacts(
    string Id,
    string RootToken,
    string RootHash,
    string State,
    int Files,
    int DeletedFiles,
    long TotalBytes,
    int Pending,
    int Conflicts,
    int FailedFiles);

/// <summary>
/// 崩溃现场。**只有崩溃路径会填它**；手动 <c>--diagnostics</c> 时为 <c>null</c> ——
/// 手动触发时没有异常，给异常字段编个假值比留空更坏。
/// </summary>
internal sealed record CrashFacts(
    string Kind,
    int? ExitCode,
    bool Terminating,
    bool? Observed,
    string ExceptionType,
    string? ErrorCode,
    string Message,
    string Stack,
    IReadOnlyList<string> InnerTypes);

internal sealed record BundleModel(
    DateTime GeneratedAt,
    IReadOnlyList<FolderFacts> Folders,
    IReadOnlyList<(string DeviceId, string NameHash)> Peers,
    IReadOnlyDictionary<string, long> Metrics,
    IReadOnlyList<string> LogLines,
    string LogSource,
    string IndexState,
    string DbToken,
    string ConfigStructureJson,
    string? ConfigError,
    CrashFacts? Crash = null)
{
    public int FolderCount => Folders.Count;

    public int LogLineCount => LogLines.Count;
}

internal static class DiagnosticsBundle
{
    /// <summary>诊断包保留份数上限：够对比"上次好的时候"就行，多了是磁盘垃圾。</summary>
    public const int KeepBundles = 10;

    public static string DefaultDirectory => Path.Join(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FSync",
        "diagnostics");

    public static string NewBundlePath(DateTime utcNow) => Path.Join(
        DefaultDirectory,
        $"diag-{utcNow.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture)}.json");

    /// <summary>
    /// 手写 JSON 转义。**必须处理控制字符**：异常消息里出现一个 <c>\n</c>
    /// 就会让整份摘要变成非法 JSON —— 而那段摘要正是给工单用的（实测踩过：
    /// 多行消息让 <c>--diagnostics --json</c> 的输出直接解析失败）。
    /// </summary>
    public static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case < ' ': sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: sb.Append(ch); break;
            }
        }

        return sb.ToString();
    }

    public static async Task<BundleModel> BuildAsync(DiagnosticsInput input, CancellationToken ct)
    {
        var folders = new List<FolderFacts>();
        var indexState = "ok";
        var pending = 0;
        var conflicts = 0;
        var failed = 0;

        using var store = TryOpenIndex(input.DbPath, out var openError);
        if (store is null)
        {
            indexState = openError ?? "unavailable";
        }

        try
        {
            if (input.Config is not null)
            {
                var failures = store is null ? null : new FailureStore(store);

                foreach (var folder in input.Config.Folders)
                {
                    ct.ThrowIfCancellationRequested();

                    var stats = store is null
                        ? default
                        : await store.GetStatsAsync(folder.Id, ct).ConfigureAwait(false);

                    pending = store is null
                        ? 0
                        : await store.CountPendingJournalAsync(folder.Id, ct).ConfigureAwait(false);

                    conflicts = store is null
                        ? 0
                        : await store.CountUnresolvedConflictsAsync(folder.Id, ct).ConfigureAwait(false);

                    failed = failures is null
                        ? 0
                        : await failures.CountAsync(folder.Id, ct).ConfigureAwait(false);

                    folders.Add(new FolderFacts(
                        folder.Id,
                        $"<folder:{folder.Id}>",
                        Redaction.HashPath(folder.Path),
                        folder.Paused ? "paused" : "idle",
                        stats.Files,
                        stats.DeletedFiles,
                        stats.TotalBytes,
                        pending,
                        conflicts,
                        failed));
                }
            }
        }
        catch (StorageException ex)
        {
            // 库读到一半坏了：保留已经算出来的，把状态改成可解释的。
            indexState = "error: " + ex.GetType().Name;
        }

        var peers = (input.Config?.Peers ?? [])
            .Select(p => (
                DeviceId: Truncate(p.DeviceId, 8),
                NameHash: Redaction.HashPath(p.Name)))
            .ToArray();

        var (lines, source) = ReadLogTail(2000);
        var roots = BuildRootTokens(input, folders);

        return new BundleModel(
            DateTime.UtcNow,
            folders,
            peers,
            MetricsSnapshot(),
            lines.Select(l => Redaction.RedactPaths(l, roots)).ToArray(),
            source,
            indexState,
            $"<db:{Redaction.HashPath(input.DbPath)}>",
            ConfigStructure(input.Config),
            input.ConfigError);
    }

    /// <summary>配置只留结构：键在、值一律 <c>&lt;redacted&gt;</c>。手工渲染而不是反射序列化。</summary>
    private static string ConfigStructure(AppConfig? config)
    {
        if (config is null)
        {
            return "{}";
        }

        var sb = new StringBuilder(512);
        sb.Append('{');
        Key(sb, "schemaVersion"); AppendMask(sb); sb.Append(',');
        Key(sb, "device"); Object(sb, [("id", Redaction.Mask), ("name", Redaction.Mask)]);
        sb.Append(',');
        Key(sb, "server"); Object(sb, [("port", Redaction.Mask)]); sb.Append(',');
        Key(sb, "index"); Object(sb, [("file", Redaction.Mask)]); sb.Append(',');
        Key(sb, "limits"); Object(sb, [("upKbps", Redaction.Mask), ("downKbps", Redaction.Mask), ("connections", Redaction.Mask)]); sb.Append(',');
        Key(sb, "versioning"); Object(sb, [("policy", Redaction.Mask), ("keep", Redaction.Mask)]); sb.Append(',');
        Key(sb, "folders");
        sb.Append('[');
        for (var i = 0; i < config.Folders.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            Object(sb, [
                ("id", config.Folders[i].Id),
                ("label", Redaction.Mask),
                ("path", Redaction.Mask),
                ("mode", Redaction.Mask),
                ("paused", Redaction.Mask),
            ]);
        }

        sb.Append("],");
        Key(sb, "peers");
        sb.Append('[');
        for (var i = 0; i < config.Peers.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            Object(sb, [
                ("deviceId", Redaction.Mask),
                ("name", Redaction.Mask),
                ("address", Redaction.Mask),
                ("fingerprint", Redaction.Mask),
            ]);
        }

        return sb.Append("]}").ToString();
    }

    private static void Key(StringBuilder sb, string name)
    {
        sb.Append('"').Append(name).Append("\":");
    }

    private static void AppendMask(StringBuilder sb) => sb.Append('"').Append(Redaction.Mask).Append('"');

    private static void Object(StringBuilder sb, (string Key, string Value)[] fields)
    {
        sb.Append('{');
        for (var i = 0; i < fields.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append('"').Append(fields[i].Key).Append("\":\"").Append(fields[i].Value).Append('"');
        }

        sb.Append('}');
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];

    private static List<(string Prefix, string Token)> BuildRootTokens(
        DiagnosticsInput input, IReadOnlyList<FolderFacts> folders)
    {
        var roots = new List<(string, string)>(folders.Count + 4);
        if (input.Config is not null)
        {
            foreach (var folder in input.Config.Folders)
            {
                roots.Add((folder.Path, $"<folder:{folder.Id}>"));
            }
        }

        roots.Add((input.DbPath, "<db>"));
        roots.Add((input.ConfigPath, "<config>"));

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(appData))
        {
            roots.Add((appData, "<appdata>"));
        }

        var logPath = HostDiagnostics.LogFilePath;
        if (!string.IsNullOrEmpty(logPath))
        {
            roots.Add((logPath, "<log>"));
        }

        return roots;
    }

    private static IndexStore? TryOpenIndex(string dbPath, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(dbPath))
            {
                error = "no-index";
                return null;
            }

            var store = IndexStore.Open(dbPath);
            return store;
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException)
        {
            // 打不开就如实说打不开：诊断包的职责是记录现场，不是"保证成功"。
            error = ex.GetType().Name;
            return null;
        }
    }

    private static IReadOnlyDictionary<string, long> MetricsSnapshot() =>
        new Dictionary<string, long>(HostDiagnostics.Metrics.Snapshot(), StringComparer.Ordinal);

    /// <summary>
    /// 读日志尾。<b>优先文件</b>：<c>--diagnostics</c> 是另一个进程，内存缓冲是空的。
    /// 文件不可用才退回本进程缓冲（那只在同一个进程内联调用时才有内容）。
    /// </summary>
    internal static (IReadOnlyList<string> Lines, string Source) ReadLogTail(
        int maxLines,
        int maxBytes = 512 * 1024)
    {
        var path = FileLogSink.ResolvePath();
        var fileExisted = false;

        if (path is not null && File.Exists(path))
        {
            fileExisted = true;
            try
            {
                var queue = new Queue<string>(maxLines);

                // FileShare.ReadWrite|Delete 是**必需**的，不是保守写法：daemon 自己正拿着
                // 写句柄（FileLogSink 就是这么开的），而 File.ReadLines 默认 FileShare.Read
                // 不允许"已有写者"，于是 SharingViolation —— 表现是"日志尾永远是空的"。
                // 实测踩过：崩溃包里 source=memory、lines=0，而文件明明有内容。
                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                // 只读文件末尾：日志上限 5 MiB，为了最后 2000 行去读全量是白花时间，
                // 而崩溃处理器只有 2 s。从中间开始必然切到半行，丢掉它。
                var start = Math.Max(0, stream.Length - maxBytes);
                if (start > 0)
                {
                    _ = stream.Seek(start, SeekOrigin.Begin);
                }

                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
                var first = start > 0;
                while (reader.ReadLine() is { } line)
                {
                    if (first)
                    {
                        first = false;
                        continue;
                    }

                    if (queue.Count == maxLines)
                    {
                        queue.Dequeue();
                    }

                    queue.Enqueue(line);
                }

                return (queue.ToArray(), "file");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 落到缓冲。
            }
        }

        var buffered = HostDiagnostics.Buffer.Snapshot();
        if (buffered.Length > 0)
        {
            return (buffered, "memory");
        }

        // 三种"空"要分开报：分不清就等于没报。
        //   disabled     —— 文件日志被关掉了（FSYNC_LOG_FILE=off）
        //   unreadable   —— 文件在，但读不出来（句柄冲突、权限）
        //   unavailable  —— 文件不存在（还没写过任何一行）
        if (path is null)
        {
            return ([], "disabled");
        }

        return ([], fileExisted ? "unreadable" : "unavailable");
    }

    public static async Task<string> WriteAsync(BundleModel bundle, string target, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 原子写：先写同目录 .tmp，再 CommitAsync（fsync + 改名）。
        // 半截的 JSON 比没有包更坏 —— 拿到它的人会以为现场就是这样。
        var temp = target + ".tmp";

        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteJson(writer, bundle);
        }

        var outcome = await AtomicWriter.CommitAsync(temp, target, ct).ConfigureAwait(false);
        if (outcome != CommitOutcome.Committed)
        {
            throw new StorageException($"诊断包落地失败：{outcome}");
        }

        return target;
    }

    /// <summary>
    /// crash 段。字段按"排障时先看谁"排：类型 → 退出码 → 消息 → 栈。
    ///
    /// <para>
    /// <c>skipped</c> 是自我声明，不是装饰：崩溃路径**不读索引也不读配置**。
    /// 崩在库上时去读库，就是把"能留下异常"变成"连异常都留不下"。
    /// 所以这里明写"没采"，而不是填一个与真值无法区分的 0 —— 后者会让人以为
    /// "库里真的一个文件都没有"。
    /// </para>
    /// </summary>
    private static void WriteCrash(Utf8JsonWriter w, CrashFacts c)
    {
        w.WriteStartObject("crash");
        w.WriteString("kind", c.Kind);
        w.WriteString("exceptionType", c.ExceptionType);

        if (c.ExitCode is { } code)
        {
            w.WriteNumber("exitCode", code);
        }
        else
        {
            // 钩子里的进程由运行时终止，退出码我们不知道 —— 写 null，不编一个 70。
            w.WriteNull("exitCode");
        }

        w.WriteBoolean("terminating", c.Terminating);

        if (c.Observed is { } observed)
        {
            w.WriteBoolean("observed", observed);
        }
        else
        {
            w.WriteNull("observed");
        }

        if (c.ErrorCode is null)
        {
            w.WriteNull("errorCode");
        }
        else
        {
            w.WriteString("errorCode", c.ErrorCode);
        }

        w.WriteString("message", c.Message);
        w.WriteString("stack", c.Stack);

        w.WriteStartArray("innerTypes");
        foreach (var t in c.InnerTypes)
        {
            w.WriteStringValue(t);
        }

        w.WriteEndArray();

        w.WriteStartArray("skipped");
        w.WriteStringValue("folderStats");
        w.WriteStringValue("configShape");
        w.WriteEndArray();
        w.WriteString("skippedWhy", "崩溃处理器不碰索引与配置：崩在它们上面时读它本身就是第二次故障");

        w.WriteEndObject();
    }

    internal static void WriteJson(Utf8JsonWriter w, BundleModel b)
    {
        w.WriteStartObject();
        w.WriteNumber("bundle", 1);
        w.WriteString("generatedAt", b.GeneratedAt.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));

        // 崩溃包把 crash 放在最前面：拿到文件的人第一眼要看的是"为什么死的"，
        // 而不是版本号。手动包没有这一段（Crash 为 null），不写空对象。
        if (b.Crash is { } crash)
        {
            WriteCrash(w, crash);
        }

        w.WriteStartObject("app");
        w.WriteString("version", "0.1.0-demo");
        w.WriteNumber("ipcVersion", FileSync.Ipc.IpcProtocol.Version);
        w.WriteString("os", Environment.OSVersion.VersionString);
        w.WriteString("runtime", Environment.Version.ToString());
        // 没有构建戳：如实写 unknown，不编一个。要做就得在构建时注入 AssemblyMetadata。
        w.WriteString("commit", "unknown");
        w.WriteEndObject();

        w.WriteStartObject("schema");
        w.WriteNumber("index", Migrator.CurrentVersion);
        w.WriteNumber("config", ConfigLoader.CurrentSchemaVersion);
        w.WriteEndObject();

        w.WriteStartObject("index");
        w.WriteString("state", b.IndexState);
        w.WriteString("db", b.DbToken);
        w.WriteEndObject();

        w.WritePropertyName("folders");
        w.WriteStartArray();
        foreach (var f in b.Folders)
        {
            w.WriteStartObject();
            w.WriteString("id", f.Id);
            w.WriteString("root", f.RootToken);
            w.WriteString("rootHash", f.RootHash);
            w.WriteString("state", f.State);
            w.WriteNumber("files", f.Files);
            w.WriteNumber("deletedFiles", f.DeletedFiles);
            w.WriteNumber("totalBytes", f.TotalBytes);
            w.WriteNumber("pending", f.Pending);
            w.WriteNumber("conflicts", f.Conflicts);
            w.WriteNumber("failedFiles", f.FailedFiles);
            w.WriteEndObject();
        }

        w.WriteEndArray();

        // peer 只写设备号前缀：完整设备号能定位"是哪两台机器"，但它同时也是配对凭据的一部分。
        w.WritePropertyName("peers");
        w.WriteStartArray();
        foreach (var (deviceId, nameHash) in b.Peers)
        {
            w.WriteStartObject();
            w.WriteString("deviceId", deviceId);
            w.WriteString("nameHash", nameHash);
            w.WriteString("protocolVersion", "unknown");
            w.WriteNull("lastHandshake");
            w.WriteEndObject();
        }

        w.WriteEndArray();

        w.WriteStartObject("metrics");
        w.WriteString("source", "this-process");
        foreach (var (key, value) in b.Metrics)
        {
            w.WriteNumber(key, value);
        }

        w.WriteEndObject();

        w.WriteStartObject("logs");
        w.WriteString("source", b.LogSource);
        w.WriteNumber("lines", b.LogLines.Count);
        w.WritePropertyName("logTail");
        w.WriteStartArray();
        foreach (var line in b.LogLines)
        {
            w.WriteStringValue(line);
        }

        w.WriteEndArray();
        w.WriteEndObject();

        w.WritePropertyName("config");
        w.WriteRawValue(b.ConfigStructureJson, skipInputValidation: true);

        if (b.ConfigError is not null)
        {
            w.WriteString("configError", b.ConfigError);
        }

        // 这份清单是给接收方看的：它同时也是"我们承诺没写什么"的对照表。
        w.WritePropertyName("notWritten");
        w.WriteStartArray();
        w.WriteStringValue("fileContents");
        w.WriteStringValue("realFileNames");
        w.WriteStringValue("certificates");
        w.WriteStringValue("tokens");
        w.WriteStringValue("absolutePaths");
        w.WriteEndArray();

        w.WriteEndObject();
    }

    /// <summary>
    /// 只保留最近 N 份。失败不报错：清理是礼貌，不是功能。
    /// <paramref name="pattern"/> 必须显式给：崩溃包与诊断包是两个独立的保留策略，
    /// 让清理互相看见就等于"诊断包清理顺手删掉崩溃现场"。
    /// </summary>
    public static int Sweep(string directory, int keep, string pattern = "diag-*.json")
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return 0;
            }

            var files = Directory.EnumerateFiles(directory, pattern)
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(Math.Max(keep, 1))
                .ToArray();

            foreach (var file in files)
            {
                try
                {
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 有进程正在读就算了。
                }
            }

            return files.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
