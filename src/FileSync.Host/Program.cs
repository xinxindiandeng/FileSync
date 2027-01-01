using FileSync.Core;
using FileSync.Host;
using FileSync.Ipc;
using System.Diagnostics;

// 演示 daemon 入口（HOST-M01：入口分派）。
// 真实产品的 daemon 还会做 SCM 集成与日志落盘；这里保持最小。
// 崩溃兜底必须最先装：它要覆盖后面所有初始化失败（包括下面这一行编码设置）。
CrashGuard.Install(CrashGuardOptions.FromEnvironment());
ConsoleOut.EnsureUtf8();

try
{
    // 门禁探针：只用来在 CI 里制造一次真崩溃（tools/check-crash.sh），正常调用走不到。
    if (ArgValue(args, "--crash-probe") is { Length: > 0 } crashMode)
    {
        return await CrashGuard.RunProbeAsync(crashMode);
    }

    if (args.Contains("--version") || args.Contains("-v"))
    {
        ConsoleOut.Line("fsyncd 0.1.0-demo (ipc v" + IpcProtocol.Version + ")");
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

    // 分段对比探针（离线命令，只读）：算两份真实文件的行级差异，逐页翻完并校验。
    //   fsyncd --diff-probe <旧文件> --new <新文件> [--max-bytes N] [--json]
    // 校验三件事：所有改动块一个不多一个不少、每块文本逐行等于源文件、每页序列化后仍在一帧内。
    var diffOld = ArgValue(args, "--diff-probe");
    if (diffOld is not null)
    {
        var diffNew = ArgValue(args, "--new");
        if (diffNew is null)
        {
            ConsoleOut.Error("--diff-probe 需要同时给 --new <新文件>");
            return 2;
        }

        return await DiffProbe.RunAsync(
            diffOld,
            diffNew,
            int.TryParse(ArgValue(args, "--max-bytes"), out var diffMax)
                ? diffMax
                : PreviewSection.DefaultBytes,
            json,
            CancellationToken.None);
    }

    if (args.Contains("--folders"))
    {
        return await IndexerCommand.ListFoldersAsync(configPath, ArgValue(args, "--db"), json, CancellationToken.None);
    }

    // 分页预览探针（离线命令，只读）：把真实文件逐页读完，报告页数/字节数/最大帧字节。
    //   fsyncd --preview-probe <文件> [--max-bytes N] [--mutate] [--line N | --at <字节>] [--json]
    // --mutate 在第一页后改动文件，用来验证"跨页内容变了会被判 FS-4090"。
    // --line 先从第 N 行定位再读到本段结束（验 seek）；--at 直接给字节位置（验行首对齐）。
    var probePath = ArgValue(args, "--preview-probe");
    if (probePath is not null)
    {
        return await PreviewProbe.RunAsync(
            new PreviewProbeRequest(
                probePath,
                int.TryParse(ArgValue(args, "--max-bytes"), out var probeMax)
                    ? probeMax
                    : PreviewSection.DefaultBytes,
                long.TryParse(ArgValue(args, "--line"), out var probeLine) ? probeLine : 0,
                long.TryParse(ArgValue(args, "--at"), out var probeAt) ? probeAt : -1,
                args.Contains("--mutate")),
            json,
            CancellationToken.None);
    }

    // 冲突证据查询（只读）：未解决冲突 + 两侧设备/大小/时间/全文哈希。
    //   fsyncd --conflicts [--folder <id>] [--db] [--config] [--json]
    if (args.Contains("--conflicts"))
    {
        return await IndexerCommand.ListConflictsAsync(
            configPath, ArgValue(args, "--db"), ArgValue(args, "--folder"), json, CancellationToken.None);
    }

    // 冷启动诊断（离线命令，不联网）：只建索引快照 + 块表，回答"首次 --serve 慢在哪"。
    //   fsyncd --snapshot [--folder <id>|--path <目录>] [--db] [--config] [--json]
    if (args.Contains("--snapshot"))
    {
        return await SnapshotCommand.RunAsync(
            new SnapshotRequest(
                ArgValue(args, "--db"),
                configPath,
                ArgValue(args, "--folder"),
                ArgValue(args, "--path"),
                json),
            CancellationToken.None);
    }

    // 失败项的人工出口（离线命令）：看一眼，然后按 R3 复检修复。
    //   fsyncd --failures [--folder <id>] [--db] [--config] [--json]
    //   fsyncd --repair [--folder <id>] [--rel <相对路径>] [--db] [--config] [--json]
    if (args.Contains("--failures"))
    {
        return await FailureListCommand.RunAsync(
            new FailureListRequest(ArgValue(args, "--db"), configPath, ArgValue(args, "--folder"), json),
            CancellationToken.None);
    }

    if (args.Contains("--repair"))
    {
        return await RepairCommand.RunAsync(
            new RepairRequest(
                ArgValue(args, "--db"),
                configPath,
                ArgValue(args, "--folder"),
                ArgValue(args, "--rel"),
                json),
            CancellationToken.None);
    }

    // 真网络通路（离线命令，与互斥体无关）：
    //   被拉方：fsyncd --serve [--folder <id>|--path <目录>] [--port 22000] [--bind 127.0.0.1] [--id-file f] [--once]
    //                    [--allow-unpaired]（临时发布/门禁：显式允许未配对设备读取，
    //                                       这一档同时放开 TLS 准入与共享闸）
    //                    [--allow-public]（--bind 非回环 + 上述开关并存时的第二把锁）
    //   拉取方：fsyncd --pull <主机> --peer-id <Base32> --into <目录> [--port] [--folder] [--limit-kbps] [--json]
    //           退出码 8 = 对端明确拒绝（收到 Close，例如 403 无共享权限），
    //           与 7（协议/超时）分开：前者是"对方说了不行"，后者是"对方没说话"。
    if (args.Contains("--serve"))
    {
        var portText = ArgValue(args, "--port");

        // 孤儿守护：UI（或其它启动方）崩溃后 daemon 不能永久留存。
        // 给了 --parent-pid 就盯着父进程，父进程一死 serve 优雅退出。
        var ct = CancellationToken.None;
        var parentPidText = ArgValue(args, "--parent-pid");
        if (int.TryParse(parentPidText, out var parentPid))
        {
            var orphanCts = new CancellationTokenSource();
            _ = WatchParentAsync(parentPid, orphanCts);
            ct = orphanCts.Token;
        }

        return await PeerCommand.ServeAsync(
            new PeerServeRequest(
                ArgValue(args, "--db"),
                configPath,
                ArgValue(args, "--folder"),
                ArgValue(args, "--path"),
                int.TryParse(portText, out var servePort) ? servePort : 22000,
                ArgValue(args, "--bind"),
                ArgValue(args, "--id-file"),
                args.Contains("--once"),

                // 显式放宽设备限制。默认关闭；只有临时发布与门禁脚本会打开。
                args.Contains("--allow-unpaired"),

                // 公网 + 未配对放行必须再加一把锁，见 PeerServeRequest.AllowPublic。
                args.Contains("--allow-public")),
            ct);
    }

    /// <summary>轮询父进程存活，死亡即触发退出信号。轮询 1s 粒度足够——UI 重启会重拉 daemon。</summary>
    static async Task WatchParentAsync(int pid, CancellationTokenSource orphanCts)
    {
        while (true)
        {
            await Task.Delay(1000, orphanCts.Token).ConfigureAwait(false);
            try
            {
                using var parent = Process.GetProcessById(pid);
                if (parent.HasExited)
                {
                    orphanCts.Cancel();
                    return;
                }
            }
            catch (ArgumentException)
            {
                // 进程已不存在（GetProcessById 找不到）→ 父进程死了。
                orphanCts.Cancel();
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                // 监控本身失败（如权限被收回）：放弃监控，但不能让异常打在无人观察的 Task 上。
                return;
            }
        }
    }

    var pullHost = ArgValue(args, "--pull");
    if (pullHost is not null)
    {
        var peerId = ArgValue(args, "--peer-id");
        var into = ArgValue(args, "--into");
        if (peerId is null || into is null)
        {
            ConsoleOut.Error("--pull 需要 --peer-id <Base32> 与 --into <目录>");
            return 2;
        }

        var portText = ArgValue(args, "--port");
        var limitText = ArgValue(args, "--limit-kbps");
        var intervalText = ArgValue(args, "--interval");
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
                args.Contains("--allow-deletes"),
                args.Contains("--watch"),
                int.TryParse(intervalText, out var interval) ? interval : 2),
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

    // 冲突裁决（离线命令，只走 CLI）：本地保留哪一份由用户明确选择。
    //   fsyncd --resolve-conflict <id> --choice local|remote|both [--db] [--config] [--json]
    var resolveText = ArgValue(args, "--resolve-conflict");
    if (resolveText is not null)
    {
        if (!long.TryParse(resolveText, out var conflictId) || conflictId <= 0)
        {
            ConsoleOut.Error($"冲突 id 必须是正整数：{resolveText}");
            return 2;
        }

        var choice = ArgValue(args, "--choice");
        if (choice is null)
        {
            ConsoleOut.Error("--resolve-conflict 需要 --choice local|remote|both");
            return 2;
        }

        return await PeerCommand.ResolveConflictAsync(
            new PeerResolveRequest(conflictId, choice, ArgValue(args, "--db"), configPath, json),
            CancellationToken.None);
    }

    // 诊断包（离线命令）：把版本/schema/folder 统计/日志尾打成一份脱敏 JSON，可直接贴进工单。
    //   fsyncd --diagnostics [--out <文件>] [--db] [--config] [--json]
    if (args.Contains("--diagnostics"))
    {
        return await DiagnosticsCommand.RunAsync(
            new DiagnosticsRequest(configPath, ArgValue(args, "--db"), ArgValue(args, "--out"), json),
            CancellationToken.None);
    }

    // daemon 模式：无参数，或只带 --config/--db。
    // 之前"有参数就打印用法"把 --config/--db 挡在 daemon 外，UI 想用非默认配置就无路可走。
    if (args.Length > 0 && !IsDaemonInvocation(args))
    {
        ConsoleOut.Line("用法：FileSync.Host [--version | --selftest [--inject-failure=N]]");
        ConsoleOut.Line("      FileSync.Host [--config <配置路径>] [--db <索引库路径>] [--parent-pid <pid>]   # 启动 daemon");
        ConsoleOut.Line("      FileSync.Host --scan <目录> [--db <索引库路径>] [--folder <文件夹id>] [--config <配置路径>] [--json]");
        ConsoleOut.Line("      FileSync.Host --scan-all [--db] [--config] [--json]");
        ConsoleOut.Line("      FileSync.Host --folders [--db] [--config] [--json]");
        ConsoleOut.Line("      FileSync.Host --conflicts [--folder <id>] [--db] [--config] [--json]");
        ConsoleOut.Line("      FileSync.Host --snapshot [--folder <id>|--path <目录>] [--db] [--config] [--json]");
        ConsoleOut.Line("      FileSync.Host --failures [--folder <id>] [--db] [--config] [--json]");
        ConsoleOut.Line("      FileSync.Host --repair [--folder <id>] [--rel <相对路径>] [--db] [--config] [--json]");
        ConsoleOut.Line("      FileSync.Host --serve [--folder <id>|--path <目录>] [--port <端口>] [--bind <地址>] [--id-file <路径>] [--once]");
        ConsoleOut.Line("                          [--allow-unpaired]（临时发布：允许未配对设备读取）");
        ConsoleOut.Line("                          [--allow-public]（--bind 非回环 + 允许未配对时必须显式加）");
        ConsoleOut.Line("      FileSync.Host --pull <主机> --peer-id <Base32> --into <目录> [--port] [--folder <id>] [--limit-kbps N] [--allow-deletes] [--watch] [--interval 秒] [--json]");
        ConsoleOut.Line("                          （--watch 时 --interval 是「等通知的上限/保底」，不是发现延迟：对端一变立刻拉）");
        ConsoleOut.Line("      FileSync.Host --delete <相对路径> [--folder <id>|--path <目录>] [--db] [--config] [--json]");
        ConsoleOut.Line("      FileSync.Host --resolve-conflict <id> --choice local|remote|both [--db] [--config] [--json]");
        ConsoleOut.Line("      FileSync.Host --diagnostics [--out <文件>] [--db] [--config] [--json]");
    ConsoleOut.Line("      FileSync.Host --crash-probe main|thread   # 仅门禁用：制造一次真崩溃");
        ConsoleOut.Line($"      默认配置：{ConfigLoader.DefaultPath}");
        return 2;
    }

    static bool IsDaemonInvocation(string[] argv)
    {
        for (var i = 0; i < argv.Length; i++)
        {
            var arg = argv[i];
            // --parent-pid 是 UI 拉起 daemon 时必带的参数：不认它会让 UI 永远连不上（见下）。
            if (arg is "--config" or "--db" or "--parent-pid")
            {
                if (i + 1 >= argv.Length)
                {
                    return false;
                }

                i++;
                continue;
            }

            if (arg.StartsWith("--config=", StringComparison.Ordinal)
                || arg.StartsWith("--db=", StringComparison.Ordinal)
                || arg.StartsWith("--parent-pid=", StringComparison.Ordinal))
            {
                continue;
            }

            return false;
        }

        return true;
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
    ConsoleOut.OnCancel(cts.Cancel);

    // 孤儿守护（daemon 模式）：UI 拉起时带的 --parent-pid 在这里生效。
    // 之前只有 --serve 分支处理它，daemon 模式既会把它当未知参数退出，也没有守护。
    if (int.TryParse(ArgValue(args, "--parent-pid"), out var daemonParentPid))
    {
        _ = WatchParentAsync(daemonParentPid, cts);
    }

    // 单实例互斥：UI 每次启动都会尝试拉起 daemon，
    // 已有实例时新进程应立刻退出，而不是再开一组管道实例。
    using var mutex = new Mutex(true, @"Local\FSync.Host.Demo", out var createdNew);
    if (!createdNew)
    {
        ConsoleOut.Line("FSync 演示服务已在运行。");
        return 0;
    }

    DaemonData data;
    try
    {
        data = await DaemonData.OpenAsync(configPath, ArgValue(args, "--db"), CancellationToken.None);
    }
    catch (ConfigException ex)
    {
        ConsoleOut.Error($"配置无效（{ex.Code}）：{ex.Message}");
        return 5;
    }
    catch (StorageException ex)
    {
        ConsoleOut.Error($"打开索引失败：{ex.Message}");
        return 4;
    }

    await using var dataLifetime = data;

    // 后台协调与 IPC 接受循环并行；取消由同一个 cts 驱动。
    data.StartBackground(cts.Token);

    // 停止服务走 IPC：先回执，再稍等一拍让响应写完，然后取消接受循环。
    var server = new IpcServer(data, () => _ = Task.Delay(200).ContinueWith(_ => cts.Cancel()));

    ConsoleOut.Line($"FSync 演示服务已启动，管道：{IpcProtocol.PipePath}");
    ConsoleOut.Line($"配置：{data.ConfigPath}");
    ConsoleOut.Line($"索引：{data.DbPath}");
    ConsoleOut.Line("按 Ctrl+C 退出。");

    try
    {
        await server.RunAsync(cts.Token);
    }
    catch (OperationCanceledException)
    {
        // 正常退出（Ctrl+C 或 daemon.shutdown）。
    }

    ConsoleOut.Line("FSync 演示服务已停止。");
    return 0;
}
catch (OperationCanceledException)
{
    // 取消不是崩溃：不写崩溃包。否则每次关程序都多一份，真崩溃会被淹没在噪声里。
    return 0;
}
catch (Exception ex)
{
    // 「退出码 70」的唯一来源。AppDomain 钩子改不了退出码 —— 只有回到 Main 才有机会
    // 把它交给 shell，所以这条 catch 不是"顺手兜一下"，是那个数字的出处。
    return CrashGuard.HandleFatal(ex);
}
