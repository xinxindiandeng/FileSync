using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

// 自动同步自检（tests/FileSync.AutoSync.Tests，P0-1）。验证两条"不用人工再敲命令"的链路：
//   ① serve 侧自刷新：serve 起来之后再改源目录，新文件/新内容无需重启 serve 就能被拉走；
//   ② --pull --watch：常驻拉取，源端新增/修改/删除都会自动收敛到目标目录。
// 跨平台：两个进程都用 `dotnet FileSync.Host.dll` 启动，扫描走 FullScanner（非 Windows 上 FileId=0 不影响）。
// 时间断言一律用"轮询 + 宽上限"（15 s），避免 CI 上因调度抖动误报。

var failures = 0;
var checks = 0;

void Check(string name, bool condition, string? detail = null)
{
    checks++;
    if (condition)
    {
        Console.WriteLine($"  PASS  {name}");
        return;
    }

    failures++;
    Console.WriteLine($"  FAIL  {name}" + (detail is null ? "" : $"（{detail}）"));
}

var hostDll = FindHostDll();
var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";

var root = Path.Combine(Path.GetTempPath(), "fsync-auto-" + Guid.NewGuid().ToString("N")[..8]);
var (homeS, src) = NewHome(root, "S", new string('0', 52));
var (homeC, dst) = NewHome(root, "C", new string('1', 52));

Process? serve = null;
Process? watch = null;

try
{
    // 基线：一条已入库的文件，保证首轮 pull 有活干。
    await File.WriteAllTextAsync(Path.Combine(src, "base.txt"), "base-v1");
    var scan = await ScanAsync(homeS, src);
    Check("源端扫描成功", scan.Exit == 0, scan.Err.Trim());

    var node = await StartServeNodeAsync(homeS, src, "auto");
    serve = node.Serve;

    var first = await PullAsync(homeC, dst, node.Port, node.PeerId);
    Check("基线拉取成功", first.Exit == 0, Describe(first));
    Check("基线内容一致", Read(Path.Combine(dst, "base.txt")) == "base-v1");

    // ---------- ① serve 自刷新 ----------
    // serve 已在运行，此时才出现的新文件：过去索引在启动时就冻结了，对端永远看不到它。
    await File.WriteAllTextAsync(Path.Combine(src, "late.txt"), "late-v1");
    var lateSeen = await PullUntilAsync(
        () => Read(Path.Combine(dst, "late.txt")) == "late-v1",
        () => PullAsync(homeC, dst, node.Port, node.PeerId),
        TimeSpan.FromSeconds(15));
    Check("serve 运行期间新增的文件无需重启即可拉取", lateSeen);
    Check("新增文件内容一致", Read(Path.Combine(dst, "late.txt")) == "late-v1");

    // ---------- ② 常驻 --pull --watch ----------
    watch = StartWatch(homeC, dst, node.Port, node.PeerId);
    Check("watch 进程已启动", !watch.HasExited);

    // 新增：源端 a.txt 出现后，目标端应在若干秒内自动出现。
    await File.WriteAllTextAsync(Path.Combine(src, "a.txt"), "v1");
    var created = await WaitAsync(() => Read(Path.Combine(dst, "a.txt")) == "v1", TimeSpan.FromSeconds(15));
    Check("watch：源端新增自动同步", created, "a.txt 未在时限内到达目标端");

    // 修改：内容变化后自动覆盖（大小不同，确保不是只比 mtime 的巧合）。
    await File.WriteAllTextAsync(Path.Combine(src, "a.txt"), "v2-changed-len");
    var updated = await WaitAsync(() => Read(Path.Combine(dst, "a.txt")) == "v2-changed-len", TimeSpan.FromSeconds(15));
    Check("watch：源端修改自动同步", updated, Read(Path.Combine(dst, "a.txt")) ?? "<缺失>");

    // 删除：源端墓碑传播后目标端自动删除。
    File.Delete(Path.Combine(src, "a.txt"));
    var deleted = await WaitAsync(() => !File.Exists(Path.Combine(dst, "a.txt")), TimeSpan.FromSeconds(15));
    Check("watch：源端删除自动同步", deleted, "目标端 a.txt 未在时限内删除");

    Check("watch 全程未退出", !watch.HasExited);
    Check("同步后无 .part 残留", NoParts(dst));
}
finally
{
    await StopAsync(watch);
    await StopAsync(serve);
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

// ---------- helpers ----------

static (string Home, string Dir) NewHome(string root, string name, string deviceId)
{
    var home = Path.Combine(root, name + "-home");
    var dir = Path.Combine(root, name);
    Directory.CreateDirectory(home);
    Directory.CreateDirectory(dir);
    WriteConfig(Path.Combine(home, "fsync.json"), dir, deviceId);
    return (home, dir);
}

Process StartHost(string args) =>
    Process.Start(new ProcessStartInfo(dotnet, $"\"{hostDll}\" {args}")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    }) ?? throw new InvalidOperationException("Host 进程启动失败");

async Task<(int Exit, string Out, string Err)> RunHostAsync(string args, int timeoutSec = 120)
{
    using var process = StartHost(args);
    var outTask = process.StandardOutput.ReadToEndAsync();
    var errTask = process.StandardError.ReadToEndAsync();

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
    try
    {
        await process.WaitForExitAsync(cts.Token);
    }
    catch (OperationCanceledException)
    {
        process.Kill(entireProcessTree: true);
        return (-999, "超时", "超时");
    }

    return (process.ExitCode, await outTask, await errTask);
}

Task<(int Exit, string Out, string Err)> ScanAsync(string home, string dir) =>
    RunHostAsync($"--scan \"{dir}\" --db \"{Path.Combine(home, "index.db")}\" --folder test --config \"{Path.Combine(home, "fsync.json")}\"");

Task<(int Exit, string Out, string Err)> PullAsync(string home, string into, int port, string peerId) =>
    RunHostAsync($"--pull 127.0.0.1 --peer-id {peerId} --into \"{into}\" --port {port} --folder test " +
                 $"--db \"{Path.Combine(home, "index.db")}\" --config \"{Path.Combine(home, "fsync.json")}\" --json");

/// <summary>常驻拉取：--watch --interval 1，输出丢弃（断言只看文件状态）。</summary>
Process StartWatch(string home, string into, int port, string peerId)
{
    var process = StartHost(
        $"--pull 127.0.0.1 --peer-id {peerId} --into \"{into}\" --port {port} --folder test --watch --interval 1 " +
        $"--db \"{Path.Combine(home, "index.db")}\" --config \"{Path.Combine(home, "fsync.json")}\"");
    _ = process.StandardOutput.ReadToEndAsync();
    _ = process.StandardError.ReadToEndAsync();
    return process;
}

/// <summary>启动常驻 --serve（供多次连接复用），等它写出 peer-id。</summary>
async Task<(Process Serve, int Port, string PeerId)> StartServeNodeAsync(string home, string dir, string tag)
{
    var port = FreePort();
    var idFile = Path.Combine(home, $"peer-{tag}.id");
    File.Delete(idFile);

    var process = StartHost(
        $"--serve --path \"{dir}\" --db \"{Path.Combine(home, "index.db")}\" --folder test " +
        $"--config \"{Path.Combine(home, "fsync.json")}\" --port {port} --id-file \"{idFile}\"");
    _ = process.StandardOutput.ReadToEndAsync();
    _ = process.StandardError.ReadToEndAsync();

    for (var i = 0; i < 200; i++)
    {
        if (File.Exists(idFile))
        {
            return (process, port, (await File.ReadAllTextAsync(idFile)).Trim());
        }

        if (process.HasExited)
        {
            throw new InvalidOperationException($"serve 提前退出（exit {process.ExitCode}）");
        }

        await Task.Delay(100);
    }

    await StopAsync(process);
    throw new InvalidOperationException("serve 没有在时限内写出 peer-id 文件");
}

/// <summary>每轮重新拉一次，直到条件满足或超时。用于 serve 自刷新：拉取本身是探针。</summary>
static async Task<bool> PullUntilAsync(Func<bool> condition, Func<Task<(int Exit, string Out, string Err)>> pull, TimeSpan timeout)
{
    var deadline = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < deadline)
    {
        _ = await pull();
        if (condition())
        {
            return true;
        }

        await Task.Delay(500);
    }

    return condition();
}

static async Task<bool> WaitAsync(Func<bool> condition, TimeSpan timeout)
{
    var deadline = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < deadline)
    {
        if (condition())
        {
            return true;
        }

        await Task.Delay(200);
    }

    return condition();
}

static async Task StopAsync(Process? process)
{
    if (process is null)
    {
        return;
    }

    try
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }
    catch (InvalidOperationException)
    {
        // 已经退出。
    }
    catch (System.ComponentModel.Win32Exception)
    {
        // 进程在检查与杀之间自己退了。
    }
}

static int FreePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static string? Read(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

static string Describe((int Exit, string Out, string Err) pull) =>
    $"exit={pull.Exit} out={pull.Out.Trim()} err={pull.Err.Trim()}";

static bool NoParts(string dir) =>
    !Directory.EnumerateFiles(dir, "*.part", SearchOption.AllDirectories).Any();

static string FindHostDll()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FSync.slnx")))
    {
        dir = dir.Parent;
    }

    var bin = Path.Combine(dir?.FullName ?? throw new InvalidOperationException("找不到 FSync.slnx"),
        "src", "FileSync.Host", "bin");
    return Directory.EnumerateFiles(bin, "FileSync.Host.dll", SearchOption.AllDirectories)
        .OrderByDescending(File.GetLastWriteTime)
        .FirstOrDefault() ?? throw new InvalidOperationException("FileSync.Host 尚未构建");
}

/// <summary>最小 fsync.json：与 ConfigLoader 的 camelCase 写出格式一致。</summary>
static void WriteConfig(string path, string folderPath, string deviceId)
{
    var json = $$"""
        {
          "schemaVersion": 1,
          "device": { "id": "{{deviceId}}", "name": "auto-check" },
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
