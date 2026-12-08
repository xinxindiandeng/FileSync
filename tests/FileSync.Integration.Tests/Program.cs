using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

// 集成自检（tests/FileSync.Integration.Tests）：起两个真实 FileSync.Host 进程，
// 走 --serve / --pull 完整网络通路，验证字节级收敛、幂等、增量与删除传播。
// 不引入测试框架；host 进程内部抛的 StorageException 不归这里管（那是单项目自检的职责）。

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

// 26 个 Crockford 合法字符重复到 52 位，刚好是 DeviceId.TryParse 接受的完整形态。
// A/B 首字符不同 → Short（版本向量里的 64 位分量）必然不同。
const string DeviceA = "0123456789ABCDEFGHJKMNPQRSTVWXYZ0123456789ABCDEFGHJK";
const string DeviceB = "ZYXWVTSRQPNMKJHGFEDCBA9876543210ZYXWVTSRQPNMKJHGFEDC";

var root = Path.Combine(Path.GetTempPath(), "fsync-int-" + Guid.NewGuid().ToString("N")[..8]);
var serveHome = Path.Combine(root, "serve-home");
var pullHome = Path.Combine(root, "pull-home");
var serveDir = Path.Combine(root, "serve-dir");
var pullDir = Path.Combine(root, "pull-dir");
Directory.CreateDirectory(serveHome);
Directory.CreateDirectory(pullHome);
Directory.CreateDirectory(serveDir);

Process? serve = null;
try
{
    // 两侧必须是不同的设备 id：版本向量靠它区分"谁改的"。写空 id 会让两端都退回
    // LocalDeviceId 的兜底值 1，并发修改被判成同一设备的线性更新，冲突永远不会触发。
    WriteConfig(Path.Combine(serveHome, "fsync.json"), serveDir, DeviceA);
    WriteConfig(Path.Combine(pullHome, "fsync.json"), pullDir, DeviceB);

    // ── 场景 1：首次全量同步 ──
    var bigFile = Path.Combine(serveDir, "big.bin");
    File.WriteAllBytes(bigFile, RandomNumberGenerator.GetBytes(2 * 1024 * 1024)); // 多块，走分块选择路径
    Directory.CreateDirectory(Path.Combine(serveDir, "sub"));
    var subFile = Path.Combine(serveDir, "sub", "note.txt");
    File.WriteAllText(subFile, "你好，同步世界\nsecond line\n");
    File.WriteAllText(Path.Combine(serveDir, "empty-marker.txt"), "");
    Directory.CreateDirectory(Path.Combine(serveDir, "empty-dir"));

    var scan = await RunHostAsync($"--scan \"{serveDir}\" --db \"{Path.Combine(serveHome, "index.db")}\" --folder test --config \"{Path.Combine(serveHome, "fsync.json")}\"");
    Check("扫描 serve 端成功", scan.Exit == 0, scan.Err.Trim());

    var port = FreePort();
    var idFile = Path.Combine(serveHome, "peer.id");
    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{Path.Combine(serveHome, "index.db")}\" --folder test " +
        $"--config \"{Path.Combine(serveHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\" --once", idFile);
    Check("serve 写出 peer-id", File.Exists(idFile));
    var peerId = (await File.ReadAllTextAsync(idFile)).Trim();

    var pull = await RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {port} --folder test " +
        $"--db \"{Path.Combine(pullHome, "index.db")}\" --config \"{Path.Combine(pullHome, "fsync.json")}\" --json");
    Check("首次拉取退出码 0", pull.Exit == 0, pull.Err.Trim());
    Check("对端报告 3 个文件级需求", pull.Out.Contains("\"need\":3"), pull.Out.Trim());

    Check("大文件字节级一致", FilesEqual(bigFile, Path.Combine(pullDir, "big.bin")));
    Check("子目录文件内容一致",
        File.Exists(Path.Combine(pullDir, "sub", "note.txt")) &&
        (await File.ReadAllTextAsync(subFile)) == (await File.ReadAllTextAsync(Path.Combine(pullDir, "sub", "note.txt"))));
    Check("空目录被建出", Directory.Exists(Path.Combine(pullDir, "empty-dir")));
    // 原子落盘的中间文件必须收干净：只判"拉取成功"会漏掉 .part 残留这类副作用。
    Check("落盘后无 .part 残留", !Directory.EnumerateFiles(pullDir, "*.part", SearchOption.AllDirectories).Any());

    // ── 场景 2：幂等（再拉一次，无新需求） ──
    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{Path.Combine(serveHome, "index.db")}\" --folder test " +
        $"--config \"{Path.Combine(serveHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\" --once", idFile);
    var idem = await RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {port} --folder test " +
        $"--db \"{Path.Combine(pullHome, "index.db")}\" --config \"{Path.Combine(pullHome, "fsync.json")}\" --json");
    Check("二次拉取退出码 0", idem.Exit == 0, idem.Err.Trim());
    Check("二次拉取无新增需求", idem.Out.Contains("\"need\":0"), idem.Out.Trim());

    // ── 场景 3：增量（serve 端新增一个文件） ──
    var added = Path.Combine(serveDir, "added.txt");
    File.WriteAllText(added, "增量文件内容");
    scan = await RunHostAsync($"--scan \"{serveDir}\" --db \"{Path.Combine(serveHome, "index.db")}\" --folder test --config \"{Path.Combine(serveHome, "fsync.json")}\"");
    Check("增量扫描成功", scan.Exit == 0, scan.Err.Trim());
    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{Path.Combine(serveHome, "index.db")}\" --folder test " +
        $"--config \"{Path.Combine(serveHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\" --once", idFile);
    var incr = await RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {port} --folder test " +
        $"--db \"{Path.Combine(pullHome, "index.db")}\" --config \"{Path.Combine(pullHome, "fsync.json")}\" --json");
    Check("增量拉取退出码 0", incr.Exit == 0, incr.Err.Trim());
    Check("新文件已同步", (await File.ReadAllTextAsync(Path.Combine(pullDir, "added.txt"))) == "增量文件内容");

    // ── 场景 4：删除传播（墓碑 + 删除保护）──
    // DeleteGuard 规则：条目 < 50 时删过半才要确认。此刻 pull 端活条目 6（4 文件 + 2 目录），
    // 删 4 个文件 → 过半 → 未批准必须拦下；这也顺带覆盖"批量误删不静默扩散"的主场景。
    File.Delete(subFile);
    File.Delete(bigFile);
    File.Delete(added);
    File.Delete(Path.Combine(serveDir, "empty-marker.txt"));
    foreach (var relative in new[] { "sub/note.txt", "big.bin", "added.txt", "empty-marker.txt" })
    {
        var del = await RunHostAsync($"--delete {relative} --folder test --db \"{Path.Combine(serveHome, "index.db")}\" --config \"{Path.Combine(serveHome, "fsync.json")}\"");
        Check($"墓碑 {relative} 退出码 0", del.Exit == 0, del.Err.Trim());
    }

    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{Path.Combine(serveHome, "index.db")}\" --folder test " +
        $"--config \"{Path.Combine(serveHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\" --once", idFile);
    var blocked = await RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {port} --folder test " +
        $"--db \"{Path.Combine(pullHome, "index.db")}\" --config \"{Path.Combine(pullHome, "fsync.json")}\" --json");
    Check("未批准时删除被拦下（不执行）", blocked.Out.Contains("\"blockedDeletes\":4"), blocked.Out.Trim());
    Check("未批准时文件仍在", File.Exists(Path.Combine(pullDir, "big.bin")) && File.Exists(Path.Combine(pullDir, "sub", "note.txt")));

    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{Path.Combine(serveHome, "index.db")}\" --folder test " +
        $"--config \"{Path.Combine(serveHome, "fsync.json")}\" --port {port} --id-file \"{idFile}\" --once", idFile);
    var approved = await RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {port} --folder test --allow-deletes " +
        $"--db \"{Path.Combine(pullHome, "index.db")}\" --config \"{Path.Combine(pullHome, "fsync.json")}\" --json");
    Check("批准后拉取退出码 0", approved.Exit == 0, approved.Err.Trim());
    Check("删除已传播", !File.Exists(Path.Combine(pullDir, "big.bin")) && !File.Exists(Path.Combine(pullDir, "sub", "note.txt")) && !File.Exists(Path.Combine(pullDir, "added.txt")));

    // ── 场景 5：反向同步（pull 端改动回流到 serve 端）──
    // 前面全是 serve → pull 单向。双向同步必须证明 pull 端也能当源：
    // 改本地文件 → 扫描 → 由它 --serve → 原 serve 端 --pull 回来，字节级一致才算通。
    var serveDb = Path.Combine(serveHome, "index.db");
    var serveCfg = Path.Combine(serveHome, "fsync.json");
    var pullDb = Path.Combine(pullHome, "index.db");
    var pullCfg = Path.Combine(pullHome, "fsync.json");

    var back = Path.Combine(pullDir, "back.txt");
    await File.WriteAllTextAsync(back, "从 pull 端回传\n");
    var scanPull = await RunHostAsync($"--scan \"{pullDir}\" --db \"{pullDb}\" --folder test --config \"{pullCfg}\"");
    Check("反向：pull 端扫描成功", scanPull.Exit == 0, scanPull.Err.Trim());

    var backPort = FreePort();
    var pullId = Path.Combine(pullHome, "peer-5a.id");
    serve = await StartServeAsync(
        $"--serve --path \"{pullDir}\" --db \"{pullDb}\" --folder test " +
        $"--config \"{pullCfg}\" --port {backPort} --id-file \"{pullId}\" --once", pullId);
    var pullPeerId = (await File.ReadAllTextAsync(pullId)).Trim();
    var backPull = await RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {pullPeerId} --into \"{serveDir}\" --port {backPort} --folder test " +
        $"--db \"{serveDb}\" --config \"{serveCfg}\" --json");
    Check("反向：serve 端拉取退出码 0", backPull.Exit == 0, backPull.Err.Trim());
    Check("反向：只请求 1 个文件", JsonNum(backPull.Out, "need") == 1, backPull.Out.Trim());
    Check("反向：回传文件落盘且内容一致",
        File.Exists(Path.Combine(serveDir, "back.txt")) &&
        (await File.ReadAllTextAsync(Path.Combine(serveDir, "back.txt"))) == "从 pull 端回传\n");

    var backId = Path.Combine(pullHome, "peer-5b.id");
    serve = await StartServeAsync(
        $"--serve --path \"{pullDir}\" --db \"{pullDb}\" --folder test " +
        $"--config \"{pullCfg}\" --port {backPort} --id-file \"{backId}\" --once", backId);
    var backIdem = await RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {pullPeerId} --into \"{serveDir}\" --port {backPort} --folder test " +
        $"--db \"{serveDb}\" --config \"{serveCfg}\" --json");
    Check("反向：二次拉取 0 需求（幂等）",
        backIdem.Exit == 0 && JsonNum(backIdem.Out, "need") == 0, backIdem.Out.Trim());

    // ── 场景 6：冲突双保留（两侧并发修改同一文件）──
    // 先让两侧共享同一份基线版本，再各自修改；否则两份"独立新建"的文件没有共同祖先，
    // 引擎不会判成并发冲突。这一步正是 check-conflict.sh 里缺了就会假通过的前提。
    var serveDoc = Path.Combine(serveDir, "doc.txt");
    var pullDoc = Path.Combine(pullDir, "doc.txt");
    await File.WriteAllTextAsync(serveDoc, "baseline");
    Check("冲突：基线扫描成功",
        (await RunHostAsync($"--scan \"{serveDir}\" --db \"{serveDb}\" --folder test --config \"{serveCfg}\"")).Exit == 0);

    var baselinePort = FreePort();
    var baselineId = Path.Combine(serveHome, "peer-6base.id");
    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{serveDb}\" --folder test " +
        $"--config \"{serveCfg}\" --port {baselinePort} --id-file \"{baselineId}\" --once", baselineId);
    var baseline = await RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {baselinePort} --folder test " +
        $"--db \"{pullDb}\" --config \"{pullCfg}\" --json");
    Check("冲突：基线已同步到 pull 端",
        baseline.Exit == 0 && File.Exists(pullDoc) && (await File.ReadAllTextAsync(pullDoc)) == "baseline", baseline.Out.Trim());

    // 两侧并发修改：serve 端 mtime 更新（胜方），pull 端为败方。
    await File.WriteAllTextAsync(serveDoc, "winner-from-A");
    await File.WriteAllTextAsync(pullDoc, "loser-from-B-longer");
    File.SetLastWriteTimeUtc(serveDoc, DateTime.UtcNow);
    File.SetLastWriteTimeUtc(pullDoc, DateTime.UtcNow.AddHours(-1));
    Check("冲突：两侧扫描成功",
        (await RunHostAsync($"--scan \"{serveDir}\" --db \"{serveDb}\" --folder test --config \"{serveCfg}\"")).Exit == 0 &&
        (await RunHostAsync($"--scan \"{pullDir}\" --db \"{pullDb}\" --folder test --config \"{pullCfg}\"")).Exit == 0);

    var conflictPort = FreePort();
    var conflictServeId = Path.Combine(serveHome, "peer-6a.id");
    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{serveDb}\" --folder test " +
        $"--config \"{serveCfg}\" --port {conflictPort} --id-file \"{conflictServeId}\" --once", conflictServeId);
    var conflict = await RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {conflictPort} --folder test " +
        $"--db \"{pullDb}\" --config \"{pullCfg}\" --json");
    Check("冲突：检测 1 条并保留 1 份副本",
        JsonNum(conflict.Out, "conflicts") == 1 && JsonNum(conflict.Out, "conflictCopies") == 1, conflict.Out.Trim());
    Check("冲突：原名下换成胜方内容", (await File.ReadAllTextAsync(pullDoc)) == "winner-from-A");
    var conflictFile = Directory.EnumerateFiles(pullDir, "doc.sync-conflict-*.txt").FirstOrDefault();
    Check("冲突：败方内容按确定性名字保留",
        conflictFile is not null && (await File.ReadAllTextAsync(conflictFile)) == "loser-from-B-longer");

    // 反向拉取：冲突副本被带到 serve 端，两侧文件名集合必须完全相等（P0-4 收敛）。
    var conflictPullId = Path.Combine(pullHome, "peer-6b.id");
    serve = await StartServeAsync(
        $"--serve --path \"{pullDir}\" --db \"{pullDb}\" --folder test " +
        $"--config \"{pullCfg}\" --port {conflictPort} --id-file \"{conflictPullId}\" --once", conflictPullId);
    var conflictPeerId = (await File.ReadAllTextAsync(conflictPullId)).Trim();
    var reverse = await RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {conflictPeerId} --into \"{serveDir}\" --port {conflictPort} --folder test " +
        $"--db \"{serveDb}\" --config \"{serveCfg}\" --json");
    Check("冲突：反向只带 1 个文件且无冲突",
        reverse.Exit == 0 && JsonNum(reverse.Out, "files") == 1 && JsonNum(reverse.Out, "conflicts") == 0, reverse.Out.Trim());
    var serveNames = VisibleNames(serveDir);
    var pullNames = VisibleNames(pullDir);
    Check("冲突：两侧文件名集合完全相等",
        serveNames.Length > 0 && serveNames.SequenceEqual(pullNames),
        $"A=[{string.Join(' ', serveNames)}] B=[{string.Join(' ', pullNames)}]");
    Check("冲突：两侧两份内容逐字节一致",
        (await File.ReadAllTextAsync(serveDoc)) == "winner-from-A" &&
        conflictFile is not null && File.Exists(Path.Combine(serveDir, Path.GetFileName(conflictFile))) &&
        (await File.ReadAllTextAsync(Path.Combine(serveDir, Path.GetFileName(conflictFile)))) == "loser-from-B-longer");

    // 幂等：再拉一次不应再传、再冲突。
    var conflictIdemServe = Path.Combine(serveHome, "peer-6c.id");
    serve = await StartServeAsync(
        $"--serve --path \"{serveDir}\" --db \"{serveDb}\" --folder test " +
        $"--config \"{serveCfg}\" --port {conflictPort} --id-file \"{conflictIdemServe}\" --once", conflictIdemServe);
    var conflictIdem = await RunHostAsync(
        $"--pull 127.0.0.1 --peer-id {peerId} --into \"{pullDir}\" --port {conflictPort} --folder test " +
        $"--db \"{pullDb}\" --config \"{pullCfg}\" --json");
    Check("冲突：再拉一次 0 文件 0 冲突（幂等）",
        conflictIdem.Exit == 0 && JsonNum(conflictIdem.Out, "files") == 0 && JsonNum(conflictIdem.Out, "conflicts") == 0,
        conflictIdem.Out.Trim());
}
catch (Exception ex)
{
    checks++;
    failures++;
    Console.WriteLine($"  FAIL  集成流程异常中断：{ex.Message}");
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

/// <summary>启动 --serve --once。listener 在写 id 文件**之前**已绑定，id 文件一出现就可以拨号。</summary>
static async Task<Process> StartServeAsync(string args, string idFile, int waitSec = 15)
{
    var p = Process.Start(new ProcessStartInfo(FindHostExe(), args)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    }) ?? throw new InvalidOperationException("serve 进程启动失败");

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
    throw new InvalidOperationException("serve 没有在时限内写出 peer-id 文件");
}

static int FreePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static bool FilesEqual(string a, string b)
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

    Span<byte> bufL = stackalloc byte[8192];
    Span<byte> bufR = stackalloc byte[8192];
    while (left.Position < left.Length)
    {
        var n = Math.Min(left.Read(bufL), right.Read(bufR));
        if (!bufL[..n].SequenceEqual(bufR[..n]))
        {
            return false;
        }
    }

    return true;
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

/// <summary>顶层可见文件名（排除 .fsync-* 等点目录），排序后用于两侧集合比较。</summary>
static string[] VisibleNames(string dir) =>
    Directory.EnumerateFileSystemEntries(dir)
        .Select(path => Path.GetFileName(path))
        .OfType<string>()
        .Where(name => name.Length > 0 && !name.StartsWith('.'))
        .OrderBy(name => name, StringComparer.Ordinal)
        .ToArray();

/// <summary>最小 fsync.json：schemaVersion + folders（camelCase，与 ConfigLoader 的写出格式一致）。</summary>
static void WriteConfig(string path, string folderPath, string deviceId)
{
    // allowUnpaired：这些用例没有配对步骤（两个临时身份、peers 为空），
    // 共享策略默认会拒绝任何设备。写在这里而不是命令行，是为了让“我知道在对谁开放”跟着配置走。
    var json = $$"""
        {
          "schemaVersion": 1,
          "device": { "id": "{{deviceId}}", "name": "integration-check" },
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
