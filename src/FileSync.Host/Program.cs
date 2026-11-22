using FileSync.Host;
using FileSync.Ipc;

// 演示 daemon 入口（HOST-M01：入口分派）。
// 真实产品的 daemon 还会做 SCM 集成与日志落盘；这里保持最小。
Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Contains("--version") || args.Contains("-v"))
{
    Console.WriteLine("fsyncd 0.1.0-demo (ipc v" + IpcProtocol.Version + ")");
    return 0;
}

// 门禁入口：不依赖 UI 与测试框架，安装包/CI 可直接判定。
// --inject-failure=N 是反证开关：把第 N 项断言判红，退出码 = N。
// CI 必须同时断言"正常跑返回 0"与"注入后返回 N"，只测前者等于没测（架构 §17.E.3）。
var injectArg = args.FirstOrDefault(a => a.StartsWith("--inject-failure=", StringComparison.Ordinal));
var injectFailure = 0;
if (injectArg is not null)
{
    _ = int.TryParse(injectArg.AsSpan("--inject-failure=".Length), out injectFailure);
}

if (args.Contains("--selftest") || injectArg is not null)
{
    var passed = await HostSelfTest.RunAsync(injectFailure);
    if (passed)
    {
        return 0;
    }

    return injectFailure > 0 ? injectFailure : 1;
}

// 真实落库通路（离线命令，与"daemon 只能有一个实例"无关）：
//   fsyncd --scan <目录> [--db <库路径>] [--folder <id>] [--config <配置>] [--json]
//   fsyncd --scan-all  [--db] [--config] [--json]
//   fsyncd --folders   [--db] [--config] [--json]
var configPath = ArgValue(args, "--config");
var json = args.Contains("--json");
var scanPath = ArgValue(args, "--scan");

if (scanPath is not null)
{
    return await IndexerCommand.ScanAsync(
        new ScanRequest(scanPath, ArgValue(args, "--db"), ArgValue(args, "--folder"), json, configPath),
        CancellationToken.None);
}

if (args.Contains("--scan-all"))
{
    return await IndexerCommand.ScanAllAsync(configPath, ArgValue(args, "--db"), json, CancellationToken.None);
}

if (args.Contains("--folders"))
{
    return await IndexerCommand.ListFoldersAsync(configPath, ArgValue(args, "--db"), json, CancellationToken.None);
}

// 真网络通路（离线命令，与互斥体无关）：
//   被拉方：fsyncd --serve [--folder <id>|--path <目录>] [--port 22000] [--bind 127.0.0.1] [--id-file f] [--once]
//   拉取方：fsyncd --pull <主机> --peer-id <Base32> --into <目录> [--port] [--folder] [--limit-kbps] [--json]
if (args.Contains("--serve"))
{
    var portText = ArgValue(args, "--port");
    return await PeerCommand.ServeAsync(
        new PeerServeRequest(
            ArgValue(args, "--db"),
            configPath,
            ArgValue(args, "--folder"),
            ArgValue(args, "--path"),
            int.TryParse(portText, out var servePort) ? servePort : 22000,
            ArgValue(args, "--bind"),
            ArgValue(args, "--id-file"),
            args.Contains("--once")),
        CancellationToken.None);
}

var pullHost = ArgValue(args, "--pull");
if (pullHost is not null)
{
    var peerId = ArgValue(args, "--peer-id");
    var into = ArgValue(args, "--into");
    if (peerId is null || into is null)
    {
        Console.Error.WriteLine("--pull 需要 --peer-id <Base32> 与 --into <目录>");
        return 2;
    }

    var portText = ArgValue(args, "--port");
    var limitText = ArgValue(args, "--limit-kbps");
    return await PeerCommand.PullAsync(
        new PeerPullRequest(
            pullHost,
            int.TryParse(portText, out var pullPort) ? pullPort : 22000,
            peerId,
            into,
            ArgValue(args, "--folder"),
            ArgValue(args, "--label"),
            ArgValue(args, "--db"),
            configPath,
            int.TryParse(limitText, out var limit) ? limit : 0,
            json,
            args.Contains("--allow-deletes")),
        CancellationToken.None);
}

// 显式删除确认（离线命令）：把"用户确认这个路径已删除"变成一条墓碑。
//   fsyncd --delete <相对路径> [--folder <id>|--path <目录>] [--db] [--config] [--json]
var deletePath = ArgValue(args, "--delete");
if (deletePath is not null)
{
    return await PeerCommand.DeleteAsync(
        new PeerDeleteRequest(
            deletePath,
            ArgValue(args, "--folder"),
            ArgValue(args, "--path"),
            ArgValue(args, "--db"),
            configPath,
            json),
        CancellationToken.None);
}

if (args.Length > 0)
{
    Console.WriteLine("用法：FileSync.Host [--version | --selftest [--inject-failure=N]]");
    Console.WriteLine("      FileSync.Host --scan <目录> [--db <索引库路径>] [--folder <文件夹id>] [--config <配置路径>] [--json]");
    Console.WriteLine("      FileSync.Host --scan-all [--db] [--config] [--json]");
    Console.WriteLine("      FileSync.Host --folders [--db] [--config] [--json]");
    Console.WriteLine("      FileSync.Host --serve [--folder <id>|--path <目录>] [--port <端口>] [--bind <地址>] [--id-file <路径>] [--once]");
    Console.WriteLine("      FileSync.Host --pull <主机> --peer-id <Base32> --into <目录> [--port] [--folder <id>] [--limit-kbps N] [--allow-deletes] [--json]");
    Console.WriteLine("      FileSync.Host --delete <相对路径> [--folder <id>|--path <目录>] [--db] [--config] [--json]");
    Console.WriteLine($"      默认配置：{ConfigLoader.DefaultPath}");
    return 2;
}

static string? ArgValue(string[] argv, string name)
{
    var inline = name + "=";
    for (var i = 0; i < argv.Length; i++)
    {
        if (argv[i].StartsWith(inline, StringComparison.Ordinal))
        {
            return argv[i][inline.Length..];
        }

        if (argv[i] == name && i + 1 < argv.Length)
        {
            return argv[i + 1];
        }
    }

    return null;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

// 单实例互斥：UI 每次启动都会尝试拉起 daemon，
// 已有实例时新进程应立刻退出，而不是再开一组管道实例。
using var mutex = new Mutex(true, @"Local\FSync.Host.Demo", out var createdNew);
if (!createdNew)
{
    Console.WriteLine("FSync 演示服务已在运行。");
    return 0;
}

var data = new DemoData();

// 停止服务走 IPC：先回执，再稍等一拍让响应写完，然后取消接受循环。
var server = new IpcServer(data, () => _ = Task.Delay(200).ContinueWith(_ => cts.Cancel()));

Console.WriteLine($"FSync 演示服务已启动，管道：{IpcProtocol.PipePath}");
Console.WriteLine("按 Ctrl+C 退出。");

try
{
    await server.RunAsync(cts.Token);
}
catch (OperationCanceledException)
{
    // 正常退出（Ctrl+C 或 daemon.shutdown）。
}

Console.WriteLine("FSync 演示服务已停止。");
return 0;
