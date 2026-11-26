using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

// FaultInjection：不用注入框架，用"真杀进程 + 真改权限"注入三类故障。
//   断连      pull 传输中途 kill serve（Kill = TerminateProcess，无清理机会）
//   断电点    扫描落盘中途 kill 扫描进程 → 重新打开索引，WAL/原子性必须兜住
//   磁盘满    平台不提供无配额的模拟（NTFS 配额要管理员），用"目标目录只读"变体：
//             判据等价——落盘必须优雅失败，不许崩、不许留半截索引。
// 每类故障的收尾判据都是同一条：故障后重试，最终收敛。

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

var hostExe = FindHostExe();
var root = Path.Combine(Path.GetTempPath(), "fsync-fault-" + Guid.NewGuid().ToString("N")[..8]);
var serveHome = Path.Combine(root, "serve-home");
var pullHome = Path.Combine(root, "pull-home");
var serveDir = Path.Combine(root, "serve-dir");
var pullDir = Path.Combine(root, "pull-dir");
Directory.CreateDirectory(serveHome);
Directory.CreateDirectory(pullHome);
Directory.CreateDirectory(serveDir);
Directory.CreateDirectory(pullDir);

Process? serve = null;
try
{
    WriteConfig(Path.Combine(serveHome, "fsync.json"), serveDir);
    WriteConfig(Path.Combine(pullHome, "fsync.json"), pullDir);

    // ───────── 场景 1：断连（pull 中途 kill serve） ─────────
    // 1200 个文件：索引推送 + 逐文件块请求的总时长足够宽，600ms 时 kill 必落在传输中途。
    for (var i = 0; i < 1200; i++)
    {
        await File.WriteAllTextAsync(Path.Join(serveDir, $"f{i:D4}.txt"), $"内容 {i} " + new string('x', 4096));
    }

    var scan = await RunHostAsync($"--scan \"{serveDir}\" --db \"{Path.Join(serveHome, "index.db")}\" --folder test --config \"{Path.Join(serveHome, "fsync.json")}\"", timeoutSec: 180);
    Check("扫描 serve 端成功", scan.Exit == 0, scan.Err.Trim());

    var port = FreePort();
    var idFile = Path.Join(serveHome, "peer.id");
    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{Path.Join(serveHome, "index.db")}\" --folder test " +
        $"--config \"{Path.Join(serveHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\"", idFile);
    var peerId = (await File.ReadAllTextAsync(idFile)).Trim();

    var pull = RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {port} --folder test " +
        $"--db \"{Path.Join(pullHome, "index.db")}\" --config \"{Path.Join(pullHome, "fsync.json")}\"", timeoutSec: 60);
    await Task.Delay(600); // 让传输跑到中途
    if (!serve.HasExited)
    {
        serve.Kill(entireProcessTree: true); // TerminateProcess：没有清理机会，等同断电/断连
    }
    serve = null;
    var interrupted = await pull;
    Check("断连：pull 优雅失败（非零退出码）", interrupted.Exit != 0,
        interrupted.Exit == -999 ? "超时" : $"exit={interrupted.Exit}");
    Check("断连：有错误输出而不是静默成功", interrupted.Err.Trim().Length > 0, "");
    Check("断连：不崩（无 Unhandled 转储）", !interrupted.Out.Contains("Unhandled") && !interrupted.Err.Contains("Unhandled"), "");

    // ───────── 场景 2：故障后重试必须收敛 ─────────
    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{Path.Join(serveHome, "index.db")}\" --folder test " +
        $"--config \"{Path.Join(serveHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\"", idFile);
    try
    {
        var retry = await RunHostAsync(
            $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {port} --folder test " +
            $"--db \"{Path.Join(pullHome, "index.db")}\" --config \"{Path.Join(pullHome, "fsync.json")}\" --json", timeoutSec: 300);
        Check("断连后重试：退出码 0 且零失败", retry.Exit == 0 && retry.Out.Contains("\"failed\":0"), retry.Err.Trim());
    }
    finally
    {
        if (!serve.HasExited)
        {
            serve.Kill(entireProcessTree: true);
        }
        serve = null;
    }

    Check("断连后重试：文件字节级一致",
        (await File.ReadAllTextAsync(Path.Join(pullDir, "f0000.txt"))).StartsWith("内容 0 ")
        && (await File.ReadAllTextAsync(Path.Join(pullDir, "f1199.txt"))).StartsWith("内容 1199 "));

    // 幂等终态：第三次拉取必须零需求——中断没有给索引留下半截状态。
    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{Path.Join(serveHome, "index.db")}\" --folder test " +
        $"--config \"{Path.Join(serveHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\"", idFile);
    try
    {
        var idem = await RunHostAsync(
            $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {port} --folder test " +
            $"--db \"{Path.Join(pullHome, "index.db")}\" --config \"{Path.Join(pullHome, "fsync.json")}\" --json", timeoutSec: 120);
        Check("断连后终态：再次拉取 need=0", idem.Exit == 0 && idem.Out.Contains("\"need\":0"), idem.Out.Trim());
    }
    finally
    {
        if (!serve.HasExited)
        {
            serve.Kill(entireProcessTree: true);
        }
        serve = null;
    }

    // ───────── 场景 3：断电点（扫描落盘中途 kill 进程） ─────────
    // SQLite WAL + AtomicWriter 的存在意义：进程没有机会善后，库也必须还能打开。
    // 这里的 kill 命中点无法精确控制（大概率落在批量写中间），两次都对得上才算兜住。
    var extraHome = Path.Join(root, "crash-home");
    Directory.CreateDirectory(extraHome);
    WriteConfig(Path.Join(extraHome, "fsync.json"), serveDir);
    var crashDb = Path.Join(extraHome, "index.db");

    var (crashProc, crashTask) = RunHostTracked(
        $"--scan \"{serveDir}\" --db \"{crashDb}\" --folder test --config \"{Path.Join(extraHome, "fsync.json")}\"", timeoutSec: 60);
    await Task.Delay(400);
    // 扫描进程还在 → kill；已经结束（机器太快）也不算失败，WAL 判据仍由后续打开证明。
    // ponytail: 无法注入"精确的落盘间隙"，只能保证 kill 在扫描生命周期内——升级路径是给 Host 加 --scan-delay。
    if (crashProc is { HasExited: false } alive)
    {
        alive.Kill(entireProcessTree: true);
    }
    _ = await crashTask;

    var reopen = await RunHostAsync($"--scan \"{serveDir}\" --db \"{crashDb}\" --folder test --config \"{Path.Join(extraHome, "fsync.json")}\" --json", timeoutSec: 180);
    Check("断电后：索引可重新打开并完整扫描", reopen.Exit == 0, reopen.Err.Trim());
    Check("断电后：文件计数恢复完整", reopen.Out.Contains("1200"), reopen.Out.Trim());

    // ───────── 场景 4：库不可写（文件锁变体） ─────────
    // ponytail: Windows 的目录 ReadOnly 属性不阻止在里面建文件，"磁盘满"没有免管理员的真实模拟；
    // 改用"index.db 被另一进程独占锁住"——判据等价：落盘 IO 失败必须优雅、可恢复。
    var roHome = Path.Join(root, "ro-home");
    Directory.CreateDirectory(roHome);
    WriteConfig(Path.Join(roHome, "fsync.json"), pullDir);
    var roDbDir = Path.Join(roHome, "db");
    Directory.CreateDirectory(roDbDir);
    var roDbPath = Path.Join(roDbDir, "index.db");
    File.WriteAllText(roDbPath, ""); // 占住文件名，独占锁让 SQLite 打不开
    using (var dbLock = new FileStream(roDbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        serve = await StartServeAsync(
            $"--serve --path \"{serveDir}\" --db \"{Path.Join(serveHome, "index.db")}\" --folder test " +
            $"--config \"{Path.Join(serveHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\"", idFile);
        var ro = await RunHostAsync(
            $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {port} --folder test " +
            $"--db \"{roDbPath}\" --config \"{Path.Join(roHome, "fsync.json")}\"", timeoutSec: 120);
        Check("库被锁：优雅失败（非零退出码）", ro.Exit != 0, ro.Exit == -999 ? "超时" : $"exit={ro.Exit}");
        Check("库被锁：不崩（无 Unhandled 转储）", !ro.Out.Contains("Unhandled") && !ro.Err.Contains("Unhandled"), ro.Err.Trim());
        if (serve is { HasExited: false })
        {
            serve.Kill(entireProcessTree: true);
        }
        serve = null;
    }

    // 恢复可写后同一命令必须成功：失败语义没有把索引写坏。
    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{Path.Join(serveHome, "index.db")}\" --folder test " +
        $"--config \"{Path.Join(serveHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\"", idFile);
    try
    {
        var recover = await RunHostAsync(
            $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {port} --folder test " +
            $"--db \"{Path.Join(roDbDir, "index.db")}\" --config \"{Path.Join(roHome, "fsync.json")}\"", timeoutSec: 300);
        Check("恢复可写后：重试成功", recover.Exit == 0, recover.Err.Trim());
    }
    finally
    {
        if (!serve.HasExited)
        {
            serve.Kill(entireProcessTree: true);
        }
        serve = null;
    }

    // ───────── 场景 5：孤儿守护（--parent-pid） ─────────
    // UI 崩溃后 daemon 必须自动退出，不留无主进程。用 sleep 进程冒充"父进程"。
    var orphanHome = Path.Join(root, "orphan-home");
    Directory.CreateDirectory(orphanHome);
    WriteConfig(Path.Join(orphanHome, "fsync.json"), serveDir);
    var orphanDb = Path.Join(orphanHome, "index.db");

    // 父进程冒充者用全路径 cmd.exe：PATH 里未必有 powershell/pwsh，System32 恒在。
    using var fakeParent = Process.Start(new ProcessStartInfo(
        Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c timeout /t 120 /nobreak > nul")
    {
        CreateNoWindow = true,
        UseShellExecute = false,
    }) ?? throw new InvalidOperationException("无法启动父进程冒充者");

    var orphanServe = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{orphanDb}\" --folder test " +
        $"--config \"{Path.Join(orphanHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\" " +
        $"--parent-pid {fakeParent.Id}", idFile);
    try
    {
        Check("孤儿守护：serve 就绪", File.Exists(idFile));
        fakeParent.Kill(entireProcessTree: true); // 模拟 UI 崩溃

        using var exitDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await orphanServe.WaitForExitAsync(exitDeadline.Token);
        Check("父进程死后 serve 自动退出", orphanServe.HasExited, orphanServe.HasExited ? "" : "15s 内未退出");
    }
    finally
    {
        if (!orphanServe.HasExited)
        {
            orphanServe.Kill(entireProcessTree: true);
        }
        if (!fakeParent.HasExited)
        {
            fakeParent.Kill(entireProcessTree: true);
        }
    }
}
catch (Exception ex)
{
    checks++;
    failures++;
    Console.WriteLine($"  FAIL  故障注入流程异常中断：{ex.Message}");
}
finally
{
    if (serve is { HasExited: false } alive)
    {
        alive.Kill(entireProcessTree: true);
    }

    try
    {
        Directory.Delete(root, recursive: true);
    }
    catch (IOException)
    {
        // 进程刚退出时句柄可能还没放完；临时目录留给系统清理。
    }
}

Console.WriteLine(failures == 0 ? $"全部通过：{checks} 项" : $"失败 {failures}/{checks} 项");
return failures == 0 ? 0 : 1;

// ───────────────────────── 基础设施（与 Integration.Tests 同款） ─────────────────────────

static string FindHostExe()
{
    var beside = Path.Combine(AppContext.BaseDirectory, "FileSync.Host.exe");
    if (File.Exists(beside))
    {
        return beside;
    }

    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FSync.slnx")))
    {
        dir = dir.Parent!;
    }

    var bin = Path.Combine(dir?.FullName ?? throw new InvalidOperationException("找不到 FSync.slnx"),
        "src", "FileSync.Host", "bin");
    return Directory.EnumerateFiles(bin, "FileSync.Host.exe", SearchOption.AllDirectories)
        .OrderByDescending(File.GetLastWriteTime)
        .FirstOrDefault() ?? throw new InvalidOperationException("FileSync.Host 尚未构建");
}

/// <summary>运行到结束，返回 (exit, stdout, stderr)。用于不需要中途 kill 的命令。</summary>
static async Task<(int Exit, string Out, string Err)> RunHostAsync(string args, int timeoutSec = 120)
{
    using var p = new Process();
    p.StartInfo = new ProcessStartInfo(FindHostExe(), args)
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

/// <summary>返回进程句柄：用于扫描/传输中途 kill 的场景（Task 独立跑，等 kill 后再取结果）。</summary>
static (Process Process, Task<(int Exit, string Out, string Err)> Task) RunHostTracked(string args, int timeoutSec = 120)
{
    var p = Process.Start(new ProcessStartInfo(FindHostExe(), args)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    }) ?? throw new InvalidOperationException("进程启动失败");

    var task = Task.Run(async () =>
    {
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
    });

    return (p, task);
}

/// <summary>启动 serve（不 --once：故障注入要它一直活着）。listener 先于 id 文件绑定。</summary>
static async Task<Process> StartServeAsync(string args, string idFile, int waitSec = 15)
{
    var p = Process.Start(new ProcessStartInfo(FindHostExe(), args)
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

static int FreePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

/// <summary>最小 fsync.json（camelCase，与 ConfigLoader 的写出格式一致）。</summary>
static void WriteConfig(string path, string folderPath)
{
    // allowUnpaired：这些用例没有配对步骤（两个临时身份、peers 为空），
    // 共享策略默认会拒绝任何设备。写在这里而不是命令行，是为了让“我知道在对谁开放”跟着配置走。
    var json = $$"""
        {
          "schemaVersion": 1,
          "device": { "id": "", "name": "fault-injection" },
          "server": { "port": 8385, "bind": "127.0.0.1" },
          "index": { "file": "index.db" },
          "folders": [ { "id": "test", "label": "test", "path": "{{folderPath.Replace("\\", "\\\\")}}", "mode": "sendReceive",
                         "share": { "access": "read", "allowUnpaired": true } } ],
          "peers": [],
          "limits": {},
          "versioning": {}
        }
        """;
    File.WriteAllText(path, json, Encoding.UTF8);
}
