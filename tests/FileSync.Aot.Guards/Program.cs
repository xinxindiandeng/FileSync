using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FileSync.Ipc;
using FileSync.Protocol;

// Aot.Guards：架构 R2 的护栏——"JIT 绿、AOT 红"必须在发布前就变红。
//
//   默认模式      反射断言（秒级，每 PR）：DTO 必须全部注册进 JSON 源生成、
//                 FrameType 必须全部有解析器、PublishAot 只允许 Host。
//   publish 模式  AOT 冒烟（真发布产物）：发布成功 → 整包尺寸 → 白名单外 0 个 dll
//                 → --selftest（含真实 SQLite 落库）→ --inject-failure 反证 →
//                 serve/pull 真同步一小批文件。
//
// 判据与 docs/门禁说明.md §check-aot 一致；UI 的 AOT 发布不在本守卫内（已知缺口，
// 见 docs/项目进度审计.md 第 7 条）。

var failures = 0;
var checks = 0;

void Check(string name, bool condition, string? detail = null)
{
    checks++;
    Console.WriteLine(condition ? $"  PASS  {name}" : $"  FAIL  {name}" + (detail is null ? "" : $"（{detail}）"));
    if (!condition)
    {
        failures++;
    }
}

if (args.Contains("publish"))
{
    await SmokePublishedAsync();
    Console.WriteLine(failures == 0 ? $"冒烟通过：{checks} 项" : $"冒烟失败：{failures}/{checks} 项");
    return failures == 0 ? 0 : 1;
}

// ───────────────────────── 反射断言（默认模式） ─────────────────────────

// 1. Ipc 的每个 DTO 都必须在 JSON 源生成上下文里注册。
//    漏注册的后果只在 AOT 下爆炸（反射回退被裁剪），所以必须在这里守住。
var ipcTypes = typeof(Envelope).Assembly.GetTypes()
    .Where(t => t.IsPublic && t.Name.EndsWith("Dto") && !t.IsAbstract && !t.IsInterface && !t.IsEnum)
    .Append(typeof(Envelope))
    .ToList();
var missing = ipcTypes
    .Where(t => !IpcJsonContext.Default.Options.TryGetTypeInfo(t, out _))
    .Select(t => t.Name)
    .ToList();
Check(
    $"JSON 源生成覆盖全部 {ipcTypes.Count} 个 DTO/信封类型",
    missing.Count == 0,
    string.Join(", ", missing) + " 未注册进 IpcJsonContext");

// 2. 协议目录完整：每个定义的 FrameType 都有解析器。
//    新加帧类型忘写 case 的后果是 AOT 下运行时才炸——这里静态拦下。
var frameless = Enum.GetValues<FrameType>()
    .Where(t => !MessageCatalog.TryGetParser(t, out _))
    .Select(t => t.ToString())
    .ToList();
Check("FrameType 全部有 MessageCatalog 解析器", frameless.Count == 0, string.Join(", ", frameless));

// 3. L1-04：PublishAot=true 只允许 Host；其余库项目靠 IsAotCompatible 在 build 期红。
var srcRoot = Path.Combine(RepoRoot(), "src");
var wrongAot = Directory.EnumerateFiles(srcRoot, "*.csproj", SearchOption.AllDirectories)
    .Where(f => Path.GetFileNameWithoutExtension(f) != "FileSync.Host"
                && File.ReadAllText(f).Contains("<PublishAot>true</PublishAot>"))
    .Select(Path.GetFileNameWithoutExtension)
    .ToList();
Check("PublishAot=true 只出现在 Host", wrongAot.Count == 0, string.Join(", ", wrongAot));

// 4. 安全 §19.1：IPC 命名管道必须按当前用户隔离。删掉 CurrentUserOnly 不会让编译失败，
//    只会让同机其它用户能连上 daemon —— 只能静态守住（这段守卫跑在 CI 的 windows · full）。
var pipeServers = Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
    .Where(f => File.ReadAllText(f).Contains("new NamedPipeServerStream(", StringComparison.Ordinal))
    .ToList();
var unguarded = pipeServers
    .Where(f => !File.ReadAllText(f).Contains("PipeOptions.CurrentUserOnly", StringComparison.Ordinal))
    .Select(Path.GetFileName)
    .ToList();
Check(
    $"IPC 命名管道服务端全部按当前用户隔离（{pipeServers.Count} 处）",
    pipeServers.Count > 0 && unguarded.Count == 0,
    pipeServers.Count == 0 ? "未找到 NamedPipeServerStream，守卫失效" : string.Join(", ", unguarded) + " 缺少 PipeOptions.CurrentUserOnly");

Console.WriteLine(failures == 0 ? $"反射断言通过：{checks} 项" : $"反射断言失败：{failures}/{checks} 项");
return failures == 0 ? 0 : 1;

// ───────────────────────── AOT 冒烟（publish 模式） ─────────────────────────

async Task SmokePublishedAsync()
{
    var hostCsproj = Path.Combine(RepoRoot(), "src", "FileSync.Host", "FileSync.Host.csproj");

    Console.WriteLine("  … 正在 AOT 发布 FileSync.Host（几分钟）");
    var publish = await RunAsync("dotnet", $"publish \"{hostCsproj}\" -c Release -p:PublishAot=true -v q --nologo", timeoutSec: 600);
    if (!CheckStop("AOT 发布成功", publish.Exit == 0,
            publish.Err.Length > 300 ? publish.Err[..300] : publish.Err.Trim()))
    {
        return;
    }

    // 搜索根用 bin/ 而非 bin/Release：带 vcvars 的环境会让 MSBuild 走 bin/x64/Release。
    // 取最近写入的 publish 目录，就是本次发布产物。
    var publishDir = Directory.EnumerateFiles(
            Path.Combine(RepoRoot(), "src", "FileSync.Host", "bin"),
            "FileSync.Host.exe", SearchOption.AllDirectories)
        .Select(Path.GetDirectoryName)
        .Where(d => d!.EndsWith("publish", StringComparison.Ordinal))
        .OrderByDescending(d => Directory.GetLastWriteTime(d!))
        .First()!;

    var totalBytes = Directory.EnumerateFiles(publishDir, "*", SearchOption.AllDirectories)
        .Sum(f => new FileInfo(f).Length);
    Check("整包 ≤ 30 MiB", totalBytes <= 30 * 1024 * 1024, $"{totalBytes / 1024.0 / 1024.0:F1} MiB");

    // e_sqlite3.dll 是 SQLitePCLRaw 的原生库（ADR-006 的代价，白名单唯一成员）。
    var whitelist = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "e_sqlite3.dll" };
    var illegal = Directory.EnumerateFiles(publishDir, "*.dll", SearchOption.AllDirectories)
        .Select(Path.GetFileName)
        .Where(n => n is not null && !whitelist.Contains(n))
        .ToList();
    Check("白名单外 0 个 dll", illegal.Count == 0, string.Join(", ", illegal));

    // --selftest 含真实 SQLite 落库：裁剪后的 SQLite 真的能用，就在这一项里证明。
    var exe = Path.Combine(publishDir, "FileSync.Host.exe");
    var selftest = await RunAsync(exe, "--selftest", timeoutSec: 180);
    var selftestLine = selftest.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.Trim()).LastOrDefault(l => l.Contains("checks=")) ?? selftest.Out.Trim();
    Check("AOT 产物 --selftest 通过", selftest.Exit == 0, selftestLine);

    // 反证开关在 AOT 下也活着：注入失败必须真的把退出码变红，否则自检等于 echo PASS。
    var inject = await RunAsync(exe, "--selftest --inject-failure=2", timeoutSec: 180);
    Check("AOT 产物 --inject-failure=2 返回 2", inject.Exit == 2, $"exit={inject.Exit}");

    // 真同步一小批文件（架构 §8.3：不是"能启动"就算冒烟通过）。
    await SyncSmokeAsync(exe);
}

async Task SyncSmokeAsync(string exe)
{
    var root = Path.Combine(Path.GetTempPath(), "fsync-aot-" + Guid.NewGuid().ToString("N")[..8]);
    var serveHome = Path.Combine(root, "serve-home");
    var pullHome = Path.Combine(root, "pull-home");
    var serveDir = Path.Combine(root, "serve-dir");
    var pullDir = Path.Combine(root, "pull-dir");
    Directory.CreateDirectory(serveHome);
    Directory.CreateDirectory(pullHome);
    Directory.CreateDirectory(serveDir);

    try
    {
        File.WriteAllText(Path.Combine(serveDir, "hello.txt"), "你好，AOT 世界");
        await File.WriteAllBytesAsync(Path.Combine(serveDir, "blob.bin"),
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(256 * 1024));

        foreach (var home in new[] { serveHome, pullHome })
        {
            await File.WriteAllTextAsync(Path.Combine(home, "fsync.json"), $$"""
                {
                  "schemaVersion": 1,
                  "device": { "id": "", "name": "aot-smoke" },
                  "server": { "port": 8385, "bind": "127.0.0.1" },
                  "index": { "file": "index.db" },
                  "folders": [ { "id": "test", "label": "test", "path": "{{(home == serveHome ? serveDir : pullDir).Replace("\\", "\\\\")}}", "mode": "sendReceive" } ],
                  "peers": [],
                  "limits": {},
                  "versioning": {}
                }
                """);
        }

        var scan = await RunAsync(exe,
            $"--scan \"{serveDir}\" --db \"{Path.Combine(serveHome, "index.db")}\" --folder test --config \"{Path.Combine(serveHome, "fsync.json")}\"",
            timeoutSec: 120);
        if (!CheckStop("AOT 双端：扫描 serve 端", scan.Exit == 0, scan.Err.Trim()))
        {
            return;
        }

        var port = FreePort();
        var idFile = Path.Combine(serveHome, "peer.id");
        var serve = await StartServeAsync(exe,
            // --allow-unpaired：这里没有配对步骤（两个临时身份、无 peers），
            // 共享策略默认会拒绝任何设备 —— 写出来才是"我知道我在对谁开放"。
            $"--serve --path \"{serveDir}\" --db \"{Path.Combine(serveHome, "index.db")}\" --folder test " +
            $"--config \"{Path.Combine(serveHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\" --once --allow-unpaired",
            idFile);
        try
        {
            var peerId = (await File.ReadAllTextAsync(idFile)).Trim();
            var pull = await RunAsync(exe,
                $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {port} --folder test " +
                $"--db \"{Path.Combine(pullHome, "index.db")}\" --config \"{Path.Combine(pullHome, "fsync.json")}\" --json",
                timeoutSec: 120);
            Check("AOT 双端：拉取退出码 0", pull.Exit == 0, pull.Err.Trim());
            Check("AOT 双端：文件字节级一致",
                File.Exists(Path.Combine(pullDir, "hello.txt"))
                && (await File.ReadAllTextAsync(Path.Combine(pullDir, "hello.txt"))) == "你好，AOT 世界"
                && FilesEqual(Path.Combine(serveDir, "blob.bin"), Path.Combine(pullDir, "blob.bin")));
        }
        finally
        {
            if (!serve.HasExited)
            {
                serve.Kill(entireProcessTree: true);
            }
        }
    }
    finally
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { /* 进程句柄延迟，留给系统清理 */ }
    }
}

// ───────────────────────── 基础设施 ─────────────────────────

string RepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FSync.slnx")))
    {
        dir = dir.Parent;
    }
    return dir?.FullName ?? throw new InvalidOperationException("找不到 FSync.slnx");
}

bool CheckStop(string name, bool ok, string detail)
{
    Check(name, ok, detail);
    return ok;
}

/// <summary>启动 serve --once。listener 先于 id 文件绑定，文件一出现即可拨号。</summary>
async Task<Process> StartServeAsync(string exe, string args, string idFile, int waitSec = 15)
{
    var p = Process.Start(new ProcessStartInfo(exe, args)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    }) ?? throw new InvalidOperationException("serve 启动失败");

    for (var i = 0; i < waitSec * 10; i++)
    {
        if (File.Exists(idFile))
        {
            return p;
        }

        if (p.HasExited)
        {
            throw new InvalidOperationException($"serve 提前退出（exit {p.ExitCode}）");
        }

        await Task.Delay(100);
    }

    p.Kill(entireProcessTree: true);
    throw new InvalidOperationException("serve 未在时限内写出 peer-id");
}

async Task<(int Exit, string Out, string Err)> RunAsync(string exe, string args, int timeoutSec)
{
    using var p = new Process();
    p.StartInfo = new ProcessStartInfo(exe, args)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };
    p.Start();
    var outTask = p.StandardOutput.ReadToEndAsync();
    var errTask = p.StandardError.ReadToEndAsync();

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
    try
    {
        await p.WaitForExitAsync(cts.Token);
    }
    catch (OperationCanceledException)
    {
        p.Kill(entireProcessTree: true);
        return (-999, "超时", "超时");
    }

    return (p.ExitCode, await outTask, await errTask);
}

int FreePort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    var port = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return port;
}

bool FilesEqual(string a, string b)
{
    if (!File.Exists(a) || !File.Exists(b))
    {
        return false;
    }

    using var left = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read);
    using var right = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (left.Length != right.Length)
    {
        return false;
    }

    Span<byte> lb = stackalloc byte[8192];
    Span<byte> rb = stackalloc byte[8192];
    while (left.Position < left.Length)
    {
        var n = Math.Min(left.Read(lb), right.Read(rb));
        if (!lb[..n].SequenceEqual(rb[..n]))
        {
            return false;
        }
    }

    return true;
}
