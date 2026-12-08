using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

// 多实例自检（tests/FileSync.MultiInstance.Tests）：同一台机器同时跑多个真实 FileSync.Host 进程。
// 覆盖四件事：
//   ① 多开：两个 --serve 同时在线，第三个实例分别从两边拉；
//   ② 并发：两个客户端同时拉同一个源；
//   ③ 三端并发写不同文件，三轮互拉后收敛到同一份字节；
//   ④ 三端并发改同一文件：冲突双保留，副本还能传播收敛。
// 跨平台：Host 以 `dotnet FileSync.Host.dll` 启动（Debug 产物），扫描走 FullScanner
// （非 Windows 上 FileId=0 不影响同步），所以三个平台跑的是同一套代码。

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

// 三个设备身份：Crockford Base32（不含 I/L/O/U），首字符不同 → ShortId 必然不同。
var deviceA = new string('0', 52);
var deviceB = new string('1', 52);
var deviceC = new string('2', 52);

var root = Path.Combine(Path.GetTempPath(), "fsync-multi-" + Guid.NewGuid().ToString("N")[..8]);
var (homeA, dirA) = NewHome(root, "A", deviceA);
var (homeB, dirB) = NewHome(root, "B", deviceB);
var (homeC, dirC) = NewHome(root, "C", deviceC);

try
{
    // ---------- ① 多开：两个 serve 同时在线 ----------

    File.WriteAllText(Path.Combine(dirA, "a.txt"), "from-A");
    File.WriteAllText(Path.Combine(dirB, "b.txt"), "from-B");

    // serve 只发索引里的内容：不先扫描，A/B 的库是空的，拉取会是 need=0。
    var openScans = await Task.WhenAll(ScanAsync(homeA, dirA), ScanAsync(homeB, dirB));
    Check("多开：两个源扫描成功", openScans.All(scan => scan.Exit == 0),
        string.Join(" | ", openScans.Select(scan => scan.Err.Trim())));

    var openA = await StartServeNodeAsync(homeA, dirA, "open-a");
    var openB = await StartServeNodeAsync(homeB, dirB, "open-b");
    try
    {
        Check("多开：两个 serve 同时在线", !openA.Serve.HasExited && !openB.Serve.HasExited);

        var fromA = await PullAsync(homeC, dirC, openA.Port, openA.PeerId);
        Check("多开：C 从 A 拉取成功", fromA.Exit == 0 && JsonNum(fromA.Out, "need") == 1, DescribePull(fromA));

        var fromB = await PullAsync(homeC, dirC, openB.Port, openB.PeerId);
        Check("多开：C 从 B 拉取成功", fromB.Exit == 0 && JsonNum(fromB.Out, "need") == 1, DescribePull(fromB));

        Check("多开：C 同时拿到两边的文件",
            Read(Path.Combine(dirC, "a.txt")) == "from-A" &&
            Read(Path.Combine(dirC, "b.txt")) == "from-B");
        Check("多开：两次拉取后两个 serve 都还活着", !openA.Serve.HasExited && !openB.Serve.HasExited);
    }
    finally
    {
        await StopAsync(openA.Serve);
        await StopAsync(openB.Serve);
    }

    // ---------- ② 并发：两个客户端同时拉同一个源 ----------

    Directory.CreateDirectory(Path.Combine(dirA, "sub"));
    Directory.CreateDirectory(Path.Combine(dirA, "empty-dir"));
    File.WriteAllBytes(Path.Combine(dirA, "big.bin"), RandomNumberGenerator.GetBytes(2 * 1024 * 1024));
    File.WriteAllText(Path.Combine(dirA, "sub", "note.txt"), "nested");
    File.WriteAllText(Path.Combine(dirA, "empty-marker.txt"), "");

    var fan = await RoundAsync("fan", (homeA, dirA), (homeB, dirB), (homeC, dirC));
    Check("并发：源扫描成功", fan.ScanExit == 0, fan.ScanErr.Trim());
    Check("并发：两个客户端同时拉取都成功", fan.Exits.All(exit => exit == 0), string.Join(" | ", fan.Errs));
    // B 还没有 a.txt（上一轮是 C 去拉的），所以 B 需要 4 个、C 需要 3 个。
    Check("并发：两端 need 分别为 4 / 3", fan.Needs.SequenceEqual([4L, 3L]), string.Join(",", fan.Needs));
    Check("并发：大文件逐字节一致",
        FilesEqual(Path.Combine(dirA, "big.bin"), Path.Combine(dirB, "big.bin")) &&
        FilesEqual(Path.Combine(dirA, "big.bin"), Path.Combine(dirC, "big.bin")));
    Check("并发：子目录文件一致",
        Read(Path.Combine(dirB, "sub", "note.txt")) == "nested" &&
        Read(Path.Combine(dirC, "sub", "note.txt")) == "nested");
    Check("并发：空目录也建出来", Directory.Exists(Path.Combine(dirB, "empty-dir")) && Directory.Exists(Path.Combine(dirC, "empty-dir")));
    Check("并发：无 .part 残留", NoParts(dirB) && NoParts(dirC));

    // ---------- ③ 三端并发写不同文件，三轮互拉收敛 ----------

    var nodes = new[] { ("A", homeA, dirA), ("B", homeB, dirB), ("C", homeC, dirC) };
    foreach (var (tag, _, dir) in nodes)
    {
        for (var i = 1; i <= 4; i++)
        {
            File.WriteAllText(Path.Combine(dir, $"node-{tag}-{i}.txt"), $"{tag}-{i}");
        }
    }

    var scans = await Task.WhenAll(nodes.Select(node => ScanAsync(node.Item2, node.Item3)));
    Check("三端：并发扫描成功", scans.All(scan => scan.Exit == 0), string.Join(" | ", scans.Select(scan => scan.Err.Trim())));

    // 每轮：一台作源，另外两台**同时**拉。源在每轮开始前重扫，保证服务端索引是最新的。
    var r1 = await RoundAsync("r1", (homeA, dirA), (homeB, dirB), (homeC, dirC));
    Check("三端：第 1 轮（A 作源）", r1.ScanExit == 0 && r1.Exits.All(exit => exit == 0), string.Join(" | ", r1.Errs));

    var r2 = await RoundAsync("r2", (homeB, dirB), (homeA, dirA), (homeC, dirC));
    Check("三端：第 2 轮（B 作源）", r2.ScanExit == 0 && r2.Exits.All(exit => exit == 0), string.Join(" | ", r2.Errs));

    var r3 = await RoundAsync("r3", (homeC, dirC), (homeA, dirA), (homeB, dirB));
    Check("三端：第 3 轮（C 作源）", r3.ScanExit == 0 && r3.Exits.All(exit => exit == 0), string.Join(" | ", r3.Errs));

    var sa = Snapshot(dirA);
    var sb = Snapshot(dirB);
    var sc = Snapshot(dirC);
    Check("三端：文件集合完全一致", SameSet(sa, sb) && SameSet(sa, sc), $"{sa.Count}/{sb.Count}/{sc.Count}");
    Check("三端：内容逐字节一致", SameContent(sa, sb) && SameContent(sa, sc));
    Check("三端：无 .part 残留", NoParts(dirA) && NoParts(dirB) && NoParts(dirC));

    // ---------- ④ 三端并发改同一文件：冲突双保留 ----------

    File.WriteAllText(Path.Combine(dirA, "doc.txt"), "baseline");
    var baseline = await RoundAsync("base", (homeA, dirA), (homeB, dirB), (homeC, dirC));
    Check("冲突：基线同步到 B/C",
        baseline.Exits.All(exit => exit == 0) &&
        Read(Path.Combine(dirB, "doc.txt")) == "baseline" &&
        Read(Path.Combine(dirC, "doc.txt")) == "baseline",
        string.Join(" | ", baseline.Errs));

    var now = DateTime.UtcNow;
    File.WriteAllText(Path.Combine(dirA, "doc.txt"), "winner-from-A");
    File.SetLastWriteTimeUtc(Path.Combine(dirA, "doc.txt"), now);
    File.WriteAllText(Path.Combine(dirB, "doc.txt"), "loser-from-B");
    File.SetLastWriteTimeUtc(Path.Combine(dirB, "doc.txt"), now.AddHours(-1));
    File.WriteAllText(Path.Combine(dirC, "doc.txt"), "loser-from-C");
    File.SetLastWriteTimeUtc(Path.Combine(dirC, "doc.txt"), now.AddHours(-2));

    var conflictScans = await Task.WhenAll(nodes.Select(node => ScanAsync(node.Item2, node.Item3)));
    Check("冲突：三端并发扫描成功", conflictScans.All(scan => scan.Exit == 0));

    var rad = await RoundAsync("conflict-a", (homeA, dirA), (homeB, dirB), (homeC, dirC));
    Check("冲突：B/C 并发拉取成功", rad.Exits.All(exit => exit == 0), string.Join(" | ", rad.Errs));
    Check("冲突：两端都保留胜方内容",
        Read(Path.Combine(dirB, "doc.txt")) == "winner-from-A" &&
        Read(Path.Combine(dirC, "doc.txt")) == "winner-from-A");

    var bCopies = ConflictCopies(dirB);
    var cCopies = ConflictCopies(dirC);
    Check("冲突：B 保留自己的败方副本", bCopies.Length == 1 && Read(bCopies[0]) == "loser-from-B", string.Join(",", bCopies));
    Check("冲突：C 保留自己的败方副本", cCopies.Length == 1 && Read(cCopies[0]) == "loser-from-C", string.Join(",", cCopies));

    var rb = await RoundAsync("conflict-b", (homeB, dirB), (homeA, dirA), (homeC, dirC));
    Check("冲突：第 2 轮（B 作源）", rb.Exits.All(exit => exit == 0), string.Join(" | ", rb.Errs));

    var rc = await RoundAsync("conflict-c", (homeC, dirC), (homeA, dirA), (homeB, dirB));
    Check("冲突：第 3 轮（C 作源）", rc.Exits.All(exit => exit == 0), string.Join(" | ", rc.Errs));

    var fa = Snapshot(dirA);
    var fb = Snapshot(dirB);
    var fc = Snapshot(dirC);
    Check("冲突：三端收敛到同一集合", SameSet(fa, fb) && SameSet(fa, fc), $"{fa.Count}/{fb.Count}/{fc.Count}");
    Check("冲突：doc.txt 三端都是胜方",
        Read(Path.Combine(dirA, "doc.txt")) == "winner-from-A" &&
        Read(Path.Combine(dirB, "doc.txt")) == "winner-from-A" &&
        Read(Path.Combine(dirC, "doc.txt")) == "winner-from-A");
    Check("冲突：两个败方副本都传播到三端",
        ConflictCopies(dirA).Length == 2 && ConflictCopies(dirB).Length == 2 && ConflictCopies(dirC).Length == 2,
        $"{ConflictCopies(dirA).Length}/{ConflictCopies(dirB).Length}/{ConflictCopies(dirC).Length}");

    var idem = await RoundAsync("idem", (homeC, dirC), (homeA, dirA));
    Check("收敛后再次拉取 need = 0", idem.Exits.All(exit => exit == 0) && idem.Needs.All(need => need == 0),
        string.Join(",", idem.Needs));
}
finally
{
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
    var config = Path.Combine(home, "fsync.json");
    WriteConfig(config, dir, deviceId);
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

async Task<(int Exit, string Out, string Err)> RunHostAsync(string args, int timeoutSec = 180)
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

/// <summary>启动常驻 --serve（不带 --once，供并发连接复用），并等它写出 peer-id。</summary>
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

    for (var i = 0; i < 250; i++)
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

/// <summary>一轮同步：源重扫 → 源起 serve → 所有客户端**同时**拉 → 关 serve。</summary>
async Task<RoundResult> RoundAsync(string tag, (string Home, string Dir) server, params (string Home, string Dir)[] clients)
{
    var scan = await ScanAsync(server.Home, server.Dir);
    var node = await StartServeNodeAsync(server.Home, server.Dir, tag);
    try
    {
        var pulls = await Task.WhenAll(clients.Select(client => PullAsync(client.Home, client.Dir, node.Port, node.PeerId)));
        return new RoundResult(
            scan.Exit,
            scan.Err,
            pulls.Select(pull => pull.Exit).ToArray(),
            pulls.Select(pull => (long)JsonNum(pull.Out, "need")).ToArray(),
            pulls.Select(pull => pull.Err.Trim()).ToArray());
    }
    finally
    {
        await StopAsync(node.Serve);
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

/// <summary>从 --json 输出里取一个整数键（缺键返回 -1，便于断言直接失败）。</summary>
static int JsonNum(string json, string key)
{
    var marker = "\"" + key + "\":";
    var at = json.IndexOf(marker, StringComparison.Ordinal);
    if (at < 0)
    {
        return -1;
    }

    var i = at + marker.Length;
    var start = i;
    while (i < json.Length && (char.IsDigit(json[i]) || json[i] == '-'))
    {
        i++;
    }

    return i > start && int.TryParse(json[start..i], out var value) ? value : -1;
}

static string? Read(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

/// <summary>失败时把退出码、need、stdout/stderr 一起带出来，CI 日志里不用再猜。</summary>
static string DescribePull((int Exit, string Out, string Err) pull) =>
    $"exit={pull.Exit} need={JsonNum(pull.Out, "need")} out={pull.Out.Trim()} err={pull.Err.Trim()}";

static bool NoParts(string dir) =>
    !Directory.EnumerateFiles(dir, "*.part", SearchOption.AllDirectories).Any();

/// <summary>冲突副本（<c>名字.sync-conflict-时间-设备.ext</c>）的完整路径。</summary>
static string[] ConflictCopies(string dir) =>
    Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
        .Where(path => Path.GetFileName(path).Contains(".sync-conflict-", StringComparison.Ordinal))
        .OrderBy(path => path, StringComparer.Ordinal)
        .ToArray();

/// <summary>相对路径 → SHA256；跳过 .part 与点目录（.fsync-* 内部数据）。</summary>
static Dictionary<string, string> Snapshot(string dir)
{
    var map = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
    {
        var relative = Path.GetRelativePath(dir, file).Replace('\\', '/');
        if (relative.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        if (relative.Split('/').Any(part => part.StartsWith('.')))
        {
            continue;
        }

        map[relative] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
    }

    return map;
}

static bool SameSet(Dictionary<string, string> left, Dictionary<string, string> right) =>
    left.Count == right.Count && left.Keys.All(right.ContainsKey);

static bool SameContent(Dictionary<string, string> left, Dictionary<string, string> right) =>
    left.All(pair => right.TryGetValue(pair.Key, out var hash) && hash == pair.Value);

static bool FilesEqual(string left, string right)
{
    if (!File.Exists(left) || !File.Exists(right))
    {
        return false;
    }

    var a = File.ReadAllBytes(left);
    var b = File.ReadAllBytes(right);
    return a.AsSpan().SequenceEqual(b);
}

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
          "device": { "id": "{{deviceId}}", "name": "multi-check" },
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

internal readonly record struct RoundResult(int ScanExit, string ScanErr, int[] Exits, long[] Needs, string[] Errs);
