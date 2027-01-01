using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using FileSync.Storage;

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
    // --interval 60 是**故意**的：60 s 的保底间隔下，下面每条"15 s 内到达"只可能来自
    // 服务端的索引变化通知（IndexWatch 长轮询）。若通知链路坏了、退回轮询，这些断言会红，
    // 而不是像 --interval 1 那样"轮询也能过"。
    watch = StartWatch(homeC, dst, node.Port, node.PeerId, intervalSeconds: 60);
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

    // ---------- ④ 本地墓碑 vs 对端修改：修改赢，内容必须回来（审计 §67）----------
    // 旧实现返回 PushToPeer（本地是墓碑、没有内容可推），推送通路只计数不动作，
    // 结果对端的新内容永远不回来。这一段用真进程验证"拉回"这条路径。
    Console.WriteLine("== 墓碑 vs 修改（§67）==");
    var (homeTombS, srcTomb) = NewHome(root, "TS", new string('4', 52));
    var (homeTombC, dstTomb) = NewHome(root, "TC", new string('5', 52));

    await File.WriteAllTextAsync(Path.Combine(srcTomb, "revive.txt"), "v1");
    Check("墓碑前置：源端扫描成功", (await ScanAsync(homeTombS, srcTomb)).Exit == 0);
    var nodeTomb = await StartServeNodeAsync(homeTombS, srcTomb, "revive");
    var tombBase = await PullAsync(homeTombC, dstTomb, nodeTomb.Port, nodeTomb.PeerId);
    Check("墓碑前置：基线已同步", tombBase.Exit == 0 && Read(Path.Combine(dstTomb, "revive.txt")) == "v1");

    // 目标端删掉本地文件，并用 --delete 写墓碑（单纯 File.Delete 不会改索引，测不到墓碑分支）。
    File.Delete(Path.Combine(dstTomb, "revive.txt"));
    var tombDel = await RunHostAsync(
        $"--delete \"revive.txt\" --folder test --path \"{dstTomb}\" " +
        $"--db \"{Path.Combine(homeTombC, "index.db")}\" --config \"{Path.Combine(homeTombC, "fsync.json")}\"");
    Check("墓碑：本地删除已记入索引", tombDel.Exit == 0, tombDel.Err.Trim());

    // 源端随后修改：远端版本严格新于墓碑 → 修改赢，应把内容拉回来（而不是把删除推出去）。
    await File.WriteAllTextAsync(Path.Combine(srcTomb, "revive.txt"), "v2-after-delete");
    Check("墓碑：源端修改已重新扫描", (await ScanAsync(homeTombS, srcTomb)).Exit == 0);
    // serve 侧要靠 FSW 重扫才能看到新版本，pull 可能早于它完成 —— 用轮询而不是一次定生死。
    var revived = await PullUntilAsync(
        () => Read(Path.Combine(dstTomb, "revive.txt")) == "v2-after-delete",
        () => PullAsync(homeTombC, dstTomb, nodeTomb.Port, nodeTomb.PeerId),
        TimeSpan.FromSeconds(20));
    Check("本地墓碑 + 对端修改 → 内容被拉回（撤销本机删除）",
        revived,
        Read(Path.Combine(dstTomb, "revive.txt")) ?? "<缺失>");
    await StopAsync(nodeTomb.Serve);

    // ---------- ⑤ serve 停机期间的删除（幽灵条目）----------
    // FSW 只在 serve 运行期间看得见删除；停机期间删掉的文件不留任何事件。
    // 旧实现只信 FSW 事件，索引里就留下"磁盘上已经没有"的幽灵条目：对端永远以为文件还在。
    Console.WriteLine("== 停机期间删除（幽灵条目）==");
    var (homeGhostS, srcGhost) = NewHome(root, "GS", new string('6', 52));
    var (homeGhostC, dstGhost) = NewHome(root, "GC", new string('7', 52));

    await File.WriteAllTextAsync(Path.Combine(srcGhost, "stays.txt"), "keep");
    await File.WriteAllTextAsync(Path.Combine(srcGhost, "gone.txt"), "bye");
    Check("停机删除前置：源端扫描成功", (await ScanAsync(homeGhostS, srcGhost)).Exit == 0);

    var nodeGhost = await StartServeNodeAsync(homeGhostS, srcGhost, "ghost");
    var ghostBase = await PullAsync(homeGhostC, dstGhost, nodeGhost.Port, nodeGhost.PeerId);
    Check("停机删除前置：基线已同步",
        ghostBase.Exit == 0 && Read(Path.Combine(dstGhost, "gone.txt")) == "bye",
        Describe(ghostBase));

    // 关键：serve 停下之后才删 —— 这段时间没有任何 FSW 事件可依赖。
    await StopAsync(nodeGhost.Serve);
    File.Delete(Path.Combine(srcGhost, "gone.txt"));

    var nodeGhost2 = await StartServeNodeAsync(homeGhostS, srcGhost, "ghost2");
    var swept = await PullUntilAsync(
        () => !File.Exists(Path.Combine(dstGhost, "gone.txt")),
        () => PullAsync(homeGhostC, dstGhost, nodeGhost2.Port, nodeGhost2.PeerId),
        TimeSpan.FromSeconds(20));
    Check("serve 重启后：停机期间的删除被核对成墓碑并传到对端", swept, "目标端 gone.txt 仍在（幽灵条目）");
    Check("停机删除：没被删的文件不受影响", Read(Path.Combine(dstGhost, "stays.txt")) == "keep");
    await StopAsync(nodeGhost2.Serve);

    // ---------- ③ .part 跨会话续传（P0-3）----------
    // 判据是**第二段传输量**，不是"最终文件对不对"—— 整份重传也能让内容正确。
    // 用独立的一对 home：这一段的成败不能被"serve 什么时候扫到大文件"决定。
    Console.WriteLine("== 续传（P0-3）==");
    var (homeRS, srcR) = NewHome(root, "RS", new string('2', 52));
    var (homeRC, dstR) = NewHome(root, "RC", new string('3', 52));

    var bigSize = 32 << 20;
    var bigBytes = new byte[bigSize];
    Random.Shared.NextBytes(bigBytes);
    await File.WriteAllBytesAsync(Path.Combine(srcR, "big.bin"), bigBytes);
    var bigScan = await ScanAsync(homeRS, srcR);
    Check("续传前置：源端扫描成功", bigScan.Exit == 0, bigScan.Err.Trim());

    var nodeR = await StartServeNodeAsync(homeRS, srcR, "resume");
    // 限速 256 KiB/s。注意它只管"下一次请求之前"（BlockPipeline.PayDebtAsync），
    // 所以文件必须明显大于"在途窗口"（8 个并发 × 1 MiB 级块）—— 32 MiB 才真的会被拖慢。
    var slow = StartHost(
        $"--pull 127.0.0.1 --peer-id {nodeR.PeerId} --into \"{dstR}\" --port {nodeR.Port} --folder test " +
        $"--limit-kbps 2048 --db \"{Path.Combine(homeRC, "index.db")}\" --config \"{Path.Combine(homeRC, "fsync.json")}\"");
    _ = slow.StandardOutput.ReadToEndAsync();
    _ = slow.StandardError.ReadToEndAsync();

    var tempDir = Path.Combine(dstR, AtomicWriter.TempDirectoryName);
    var transferring = await WaitAsync(
        () => Directory.Exists(tempDir)
            && Directory.EnumerateFiles(tempDir, AtomicWriter.ResumePrefix + "*.part").Any(),
        TimeSpan.FromSeconds(30));
    Check("续传前置：限速拉取进行中（.part 已出现）", transferring);

    // 再等 2 秒：此时只落了"在途窗口"那几块，剩下的大头留给第二段。
    await Task.Delay(TimeSpan.FromSeconds(2));
    await StopAsync(slow); // Kill(entireProcessTree)：finally 不会跑，与断电同类

    var kept = Directory.Exists(tempDir)
        ? Directory.EnumerateFiles(tempDir, AtomicWriter.ResumePrefix + "*.part").Count()
        : 0;
    Check("杀进程后 .part 留在磁盘上（可续传的半成品）", kept == 1, $"残留 {kept} 个");

    var resumed = await PullAsync(homeRC, dstR, nodeR.Port, nodeR.PeerId);
    var resumedBytes = ParseBytes(resumed.Out);
    Check("续传拉取成功", resumed.Exit == 0, Describe(resumed));
    Check("续传后总传输字节 < 文件大小 × 1.5", resumedBytes > 0 && resumedBytes < bigSize * 1.5,
        $"续传传输 {resumedBytes} 字节 / 文件 {bigSize} 字节");
    Check("续传确实跳过了已校验的块（传输量 < 文件大小）", resumedBytes < bigSize,
        $"续传传输 {resumedBytes} 字节 / 文件 {bigSize} 字节");
    Check("续传后内容与原文件一致",
        File.Exists(Path.Combine(dstR, "big.bin"))
        && File.ReadAllBytes(Path.Combine(dstR, "big.bin")).SequenceEqual(bigBytes));
    Check("续传提交后 .part 不残留", NoParts(dstR));

    await StopAsync(nodeR.Serve);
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

/// <summary>常驻拉取：输出丢弃（断言只看文件状态）。</summary>
Process StartWatch(string home, string into, int port, string peerId, int intervalSeconds)
{
    var process = StartHost(
        $"--pull 127.0.0.1 --peer-id {peerId} --into \"{into}\" --port {port} --folder test --watch --interval {intervalSeconds} " +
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

static string? Read(string path)
{
    // 轮询助手：目标端文件可能正处在替换窗口里（原子写把新文件改名到位 / daemon 正在写），
    // 此时 File.Exists 刚为真，ReadAllText 却会抛共享冲突（Windows runner 实测：
    // "The process cannot access the file ... because it is being used by another process"）。
    // 轮询语义里这就是"还没就绪" —— 返回 null 让调用方下一轮再试，而不是整个测试进程崩掉。
    try
    {
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }
    catch (IOException)
    {
        return null;
    }
    catch (UnauthorizedAccessException)
    {
        return null;
    }
}

static string Describe((int Exit, string Out, string Err) pull) =>
    $"exit={pull.Exit} out={pull.Out.Trim()} err={pull.Err.Trim()}";

/// <summary>从 <c>--json</c> 输出里取本段真实传输字节数（取不到返回 -1，让断言直接红）。</summary>
static long ParseBytes(string json)
{
    var match = Regex.Match(json, "\"bytes\":(\\d+)");
    return match.Success ? long.Parse(match.Groups[1].Value) : -1;
}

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
