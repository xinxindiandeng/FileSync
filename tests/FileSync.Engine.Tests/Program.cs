using System.Diagnostics;
using FileSync.Core;
using FileSync.Engine;
using FileSync.Scanner;
using FileSync.Storage;
using FileSync.Transport;
using Microsoft.Data.Sqlite;

// ENGN-M02 需求计算的自检。判定树每一支至少一条，外加两条属性：
// 对称性（Calculate(a,b) 与 Calculate(b,a) 互为镜像）与"缓冲不足返回负需求量"。

var failures = 0;
var checks = 0;

void Check(string name, bool condition)
{
    checks++;
    if (condition)
    {
        Console.WriteLine($"  PASS  {name}");
        return;
    }

    failures++;
    Console.WriteLine($"  FAIL  {name}");
}

void Throws<T>(string name, Action action) where T : Exception
{
    checks++;
    try
    {
        action();
    }
    catch (T)
    {
        Console.WriteLine($"  PASS  {name}");
        return;
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"  FAIL  {name}  （抛了 {ex.GetType().Name}，期望 {typeof(T).Name}）");
        return;
    }

    failures++;
    Console.WriteLine($"  FAIL  {name}  （没有抛异常）");
}

static BlockHash H(ulong seed) => new(seed, seed + 1, seed + 2, seed + 3);

static FileVersion V(VersionVector vector, long mtime = 0) => new(vector, mtime);

// junction 用 mklink /J：不需要管理员权限，也不要求开发者模式。
static bool TryMakeJunction(string link, string target)
{
    try
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (process is null)
        {
            return false;
        }

        _ = process.StandardOutput.ReadToEnd();
        _ = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }
    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
    {
        return false;
    }
}

var v1 = VersionVector.Empty.Increment(1);
var v1v2 = v1.Increment(2);
var v2only = VersionVector.Empty.Increment(2);

var b1 = H(1);
var b2 = H(2);
var b3 = H(3);
var remoteBlocks = new[] { b1, b2, b3 };

var aliveRemote = new FileEntry("a.txt", V(v1), Deleted: false, Unreadable: false, remoteBlocks);
var localSame = new LocalEntry(V(v1), Deleted: false, Unreadable: false, remoteBlocks);

Console.WriteLine("== 判定树：基础分支 ==");

Check("本地没有 + 远端活着 → All",
    NeedCalculator.Calculate(null, aliveRemote).Kind == NeedKind.All);

Check("本地没有 + 远端是墓碑 → None",
    NeedCalculator.Calculate(null, new FileEntry("a.txt", V(v1), true, false, [])).Kind == NeedKind.None);

Check("本地不可读 → Unreadable（不推断删除）",
    NeedCalculator.Calculate(new LocalEntry(V(v1), false, true, remoteBlocks), aliveRemote).Kind == NeedKind.Unreadable);

Check("远端不可读 → Unreadable",
    NeedCalculator.Calculate(localSame, new FileEntry("a.txt", V(v1), false, true, remoteBlocks)).Kind == NeedKind.Unreadable);

// 这一条是 B5 的负向对照逼出来的：对端把"读不到"标成 Invalid（没有块表），
// 本地又没有同名条目 —— 判定顺序若先走"本地没有 → 整份拉"，就会拉到 0 块，
// 然后提交一个 **0 字节文件**。对端只是暂时读不了，这边却把文件变成了空的。
Check("本地没有 + 远端不可读 → Unreadable（不是 All：会拉成 0 字节）",
    NeedCalculator.Calculate(null, new FileEntry("a.txt", V(v1), false, true, [])).Kind == NeedKind.Unreadable);

Check("本地没有 + 远端不可读且是墓碑 → Unreadable（不可读优先于墓碑，反正不拉内容）",
    NeedCalculator.Calculate(null, new FileEntry("a.txt", V(v1), true, true, [])).Kind == NeedKind.Unreadable);

Check("本地墓碑 + 远端墓碑 → None",
    NeedCalculator.Calculate(new LocalEntry(V(v1), true, false, []), new FileEntry("a.txt", V(v1), true, false, [])).Kind == NeedKind.None);

Check("本地墓碑 + 远端未更新 → DeletePropagate（删除是意图，需传播）",
    NeedCalculator.Calculate(new LocalEntry(V(v1v2), true, false, []), new FileEntry("a.txt", V(v1), false, false, remoteBlocks)).Kind == NeedKind.DeletePropagate);

Check("本地墓碑 + 远端删除后又改过 → All（修改赢：把内容拉回来，撤销本机删除）",
    NeedCalculator.Calculate(new LocalEntry(V(v1), true, false, []), new FileEntry("a.txt", V(v1v2), false, false, remoteBlocks)).Kind == NeedKind.All);

Check("本地墓碑 + 远端并发 → All（删除不覆盖并发修改，内容赢）",
    NeedCalculator.Calculate(new LocalEntry(V(v1), true, false, []), new FileEntry("a.txt", V(v2only), false, false, remoteBlocks)).Kind == NeedKind.All);

Check("远端墓碑 + 本地未动 → RemoteDeleted",
    NeedCalculator.Calculate(localSame, new FileEntry("a.txt", V(v1), true, false, [])).Kind == NeedKind.RemoteDeleted);

Check("远端墓碑 + 本地更新过 → PushToPeer（不删用户的新内容）",
    NeedCalculator.Calculate(new LocalEntry(V(v1v2), false, false, remoteBlocks), new FileEntry("a.txt", V(v2only), true, false, [])).Kind == NeedKind.PushToPeer);

Check("远端墓碑 + 本地并发 → PushToPeer（修改 vs 删除：修改赢）",
    NeedCalculator.Calculate(new LocalEntry(V(v2only), false, false, remoteBlocks), new FileEntry("a.txt", V(v1), true, false, [])).Kind == NeedKind.PushToPeer);

Check("版本相等 → None",
    NeedCalculator.Calculate(localSame, aliveRemote).Kind == NeedKind.None);

Check("本地更新 → PushToPeer",
    NeedCalculator.Calculate(new LocalEntry(V(v1v2), false, false, remoteBlocks), aliveRemote).Kind == NeedKind.PushToPeer);

var partial = NeedCalculator.Calculate(
    new LocalEntry(V(v1), false, false, [b1, b3]),
    new FileEntry("a.txt", V(v1v2), false, false, remoteBlocks));
Check("本地较旧 → Partial",
    partial.Kind == NeedKind.Partial && partial.BlockIndexes is { Length: 1 } idx && idx[0] == 1);

var conflict = NeedCalculator.Calculate(
    new LocalEntry(V(v2only), false, false, remoteBlocks),
    aliveRemote);
Check("并发 → Conflict 且带对端版本",
    conflict.Kind == NeedKind.Conflict && conflict.ConcurrentWith == V(v1));

Console.WriteLine();
Console.WriteLine("== 输入矛盾必须炸，不能静默 ==");

Throws<InvalidOperationException>("远端已删除却仍有块 → InvalidOperationException",
    () => NeedCalculator.Calculate(null, new FileEntry("a.txt", V(v1), true, false, remoteBlocks)));

Console.WriteLine();
Console.WriteLine("== MissingBlocks ==");

var span = new int[4];
NeedCalculator.MissingBlocks(new LocalEntry(V(v2only), false, false, [b1]), aliveRemote, span, out var missingCount);
Check("缺块下标精确", missingCount == 2 && span[0] == 1 && span[1] == 2);

var tiny = new int[1];
NeedCalculator.MissingBlocks(new LocalEntry(V(v2only), false, false, [b1]), aliveRemote, tiny, out var negative);
Check("缓冲不足返回负需求量", negative == -2);

NeedCalculator.MissingBlocks(new LocalEntry(V(v1), false, false, remoteBlocks), aliveRemote, span, out var none);
Check("全部命中时 0 缺失", none == 0);

Console.WriteLine();
Console.WriteLine("== CalculateAll：批量与全库块复用 ==");

var entries = new Dictionary<string, LocalEntry>(StringComparer.Ordinal)
{
    ["a.txt"] = new LocalEntry(V(v1), false, false, [b1, b3]),
    ["b.txt"] = new LocalEntry(V(v1), false, false, [b2]),
    ["gone.txt"] = new LocalEntry(V(v1), true, false, []),
};

var local = LocalIndexView.FromEntries(entries);
var remoteList = new List<FileEntry>
{
    new("a.txt", V(v1v2), false, false, remoteBlocks),
    new("gone.txt", V(v1), true, false, []),
    new("new.txt", V(v1), false, false, [H(9)]),
};

var all = NeedCalculator.CalculateAll(local, remoteList);
Check("批量结果覆盖远端 + 仅本地",
    all.Count == 4 && all.Any(x => x.Path == "b.txt"));

var needA = all.First(x => x.Path == "a.txt").Need;
Check("全库块复用：b.txt 的 b2 抵掉一次缺块",
    needA.Kind == NeedKind.Partial && needA.BlockIndexes is { Length: 0 });

Check("远端新增 → All",
    all.First(x => x.Path == "new.txt").Need.Kind == NeedKind.All);

Check("双侧墓碑 → None",
    all.First(x => x.Path == "gone.txt").Need.Kind == NeedKind.None);

Check("仅本地存在 → PushToPeer",
    all.First(x => x.Path == "b.txt").Need.Kind == NeedKind.PushToPeer);

Check("结果按路径有序", all.Select(x => x.Path).SequenceEqual(new[] { "a.txt", "b.txt", "gone.txt", "new.txt" }));

Console.WriteLine();
Console.WriteLine("== 对称性属性（仅活条目） ==");

// 只对"两侧都活着"的组合做镜像断言：带墓碑时"删除是意图、内容优先"会让方向本身改变，
// 不存在单一映射（墓碑组合由上面的具名用例逐个覆盖）。
// 活条目下的镜像关系是固定的：Push ↔ Partial、All ↔ Push（本地缺失时）、其余自反。
var vectors = new[] { VersionVector.Empty, v1, v2only, v1v2 };
var symmetryOk = true;
var cases = 0;

foreach (var va in vectors)
{
    foreach (var vb in vectors)
    {
        var forward = NeedCalculator.Calculate(
            new LocalEntry(V(va), false, false, [b1]),
            new FileEntry("p", V(vb), false, false, [b2])).Kind;

        var backward = NeedCalculator.Calculate(
            new LocalEntry(V(vb), false, false, [b2]),
            new FileEntry("p", V(va), false, false, [b1])).Kind;

        var mirrored = forward switch
        {
            NeedKind.All => NeedKind.PushToPeer,
            NeedKind.Partial => NeedKind.PushToPeer,
            NeedKind.PushToPeer => NeedKind.Partial,
            var same => same,
        };

        // Push 的镜像既可能是 Partial（因果更旧）也可能是 All（本地根本没有）：
        // 这里两侧都有条目，所以只接受 Partial。
        cases++;
        if (backward != mirrored)
        {
            symmetryOk = false;
            Console.WriteLine($"        反例：va.Count={va.Count} vb.Count={vb.Count} → forward={forward} backward={backward}");
        }
    }
}

Check($"对称性：{cases} 组活条目组合互为镜像", symmetryOk);

Console.WriteLine();
Console.WriteLine("== M07 状态查询 / M01 协调器（真实 SQLite） ==");

var tempDir = Path.Combine(Path.GetTempPath(), "fsync-engine-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);

try
{
    var dbPath = Path.Combine(tempDir, "index.db");
    using var store = IndexStore.Open(dbPath);
    store.Migrate();

    // 两个文件夹：`work` 有数据，`home` 空。空的那个是**隔离断言的关键** ——
    // v0.4 之前 GetFolderStatusAsync 取全库聚合，两个文件夹会显示成同一个数字。
    var folders = new FolderStore(store);
    _ = await folders.UpsertAsync("work", "工作", tempDir, type: 0, blockPolicy: 0, default);
    _ = await folders.UpsertAsync("home", "家里", tempDir, type: 0, blockPolicy: 0, default);

    var writer = new EntryBatchWriter(store, "work");
    var version = FileVersion.Encode(V(v1));
    var nowTicks = DateTime.UtcNow.Ticks;

    await writer.Add(new EntryRow(1, 0, "a.txt", 0, 100, nowTicks - 3 * TimeSpan.TicksPerMinute, null, version, false, 0, 3), default);
    await writer.Add(new EntryRow(2, 0, "b.txt", 0, 250, nowTicks - 2 * TimeSpan.TicksPerMinute, null, version, false, 0, 3), default);
    await writer.Add(new EntryRow(3, 0, "gone.txt", 0, 999, nowTicks - TimeSpan.TicksPerMinute, null, version, true, 0, 3), default);
    await writer.FlushAsync(default);

    var journal = new JournalStore(store);
    var conflicts = new ConflictStore(store);
    var failureStore = new FailureStore(store);

    _ = await journal.EnqueueAsync(
        new JournalItem(0, "work", 1, JournalAction.Push, JournalState.Pending, 0, 0, null), default);
    _ = await journal.EnqueueAsync(
        new JournalItem(0, "work", 2, JournalAction.Pull, JournalState.Pending, 0, 0, null), default);

    var conflictId = await conflicts.RecordAsync(
        "work", "报表.xlsx", "报表.sync-conflict-1.xlsx", 1_700_000_000_000,
        new ConflictSideRow("device-a", 120, 1_700_000_000_000, Enumerable.Repeat((byte)0xA1, 32).ToArray()),
        new ConflictSideRow("device-b", 140, 1_700_000_001_000, Enumerable.Repeat((byte)0xB2, 32).ToArray()),
        default);

    var status = new StatusReader(store, folders, conflicts, failureStore);
    var folderStatus = await status.GetFolderStatusAsync("work", default);

    Check("M07：文件数只数未删除", folderStatus is { Files: 2 });
    Check("M07：字节数只累加活文件", folderStatus is { TotalBytes: 350 });
    Check("M07：待办数来自 journal", folderStatus is { Pending: 2 });
    Check("M07：冲突数来自 conflict 表", folderStatus is { Conflicts: 1 });
    Check("M07：最近活动时间来自最大 mtime",
        folderStatus is not null && folderStatus.LastActivity.Year >= 2024);

    // 隔离：`home` 一条都没写，它的状态必须是 0，而不是把 `work` 的数字抄一遍。
    var homeStatus = await status.GetFolderStatusAsync("home", default);
    Check("M07：另一个文件夹显示自己的 0，而不是全库数字",
        homeStatus is { Files: 0, TotalBytes: 0, Pending: 0, Conflicts: 0 });
    Check("M07：不存在的文件夹返回 null", await status.GetFolderStatusAsync("no-such-folder", default) is null);

    var conflictList = await status.ListConflictsAsync("work", default);
    Check("M07：冲突列表带路径与败方名",
        conflictList.Count == 1 && conflictList[0].Path == "报表.xlsx" && conflictList[0].LoserPath.Contains("sync-conflict"));

    Check("M07：裁决后不再出现在未解决列表",
        await conflicts.ResolveAsync(conflictId, ConflictChoice.KeepBoth, default)
        && (await status.ListConflictsAsync("work", default)).Count == 0);

    // 制造一条"上次崩溃遗留"的 Inflight，验证 M01 的启动恢复。
    var claimed = await journal.ClaimAsync(1, default);
    Check("前置：领取一条后存在 Inflight", claimed.Count == 1 && claimed[0].State == JournalState.Inflight);

    var reconciler = new FolderReconciler("work", journal, status);
    var step = await reconciler.StartAsync(default);
    Check("M01：启动恢复把 Inflight 退回", step.Recovered == 1);
    Check("M01：恢复后待办仍为 2", step.Status.Pending == 2);

    var next = await reconciler.StepAsync(default);
    Check("M01：单步只观察，不领取（待办不回退也不前进）", next.Recovered == 0 && next.Status.Pending == 2);

    var global = await status.GetGlobalStatusAsync(["work", "home"], default);
    Check("M07：全局状态 = 各文件夹之和", global is { Folders: 2, Files: 2, TotalBytes: 350 });
    Check("M07：未知文件夹不进全局聚合",
        (await status.GetGlobalStatusAsync(["work", "no-such-folder"], default)) is { Folders: 1 });
}
finally
{
    try
    {
        Directory.Delete(tempDir, recursive: true);
    }
    catch (IOException)
    {
        // 测试残留目录不影响结论；Windows 上文件句柄释放有延迟。
    }
}

// ===== 调度器（ENGN-M03 执行部分）=====
// 判据落在两张表的状态上：去重是否只留一条、结算后脏标记是否补扫、
// 失败退避是否真的挡住重领。Push/Pull 是"不该被领"的对照组。

Console.WriteLine();
Console.WriteLine("== M03 调度：去重 / 脏标记 / 只领 Scan ==");

var schedBase = Path.Combine(Path.GetTempPath(), "fsync-sched-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(schedBase);

try
{
    using var sstore = IndexStore.Open(Path.Combine(schedBase, "index.db"));
    sstore.Migrate();
    var sjournal = new JournalStore(sstore);

    _ = await sjournal.EnqueueAsync(
        new JournalItem(0, "sched", null, JournalAction.Push, JournalState.Pending, 0, 0, null), default);
    _ = await sjournal.EnqueueAsync(
        new JournalItem(0, "sched", null, JournalAction.Pull, JournalState.Pending, 0, 0, null), default);

    var scheduler = new JournalScheduler(sjournal);

    Check("调度：首次安排 → 新入队", await scheduler.ScheduleScanAsync("sched", default));
    Check("调度：未结算期间重复安排 → 不叠加",
        !await scheduler.ScheduleScanAsync("sched", default));

    var firstScan = await scheduler.ClaimScansAsync(10, default);
    Check("调度：只领 Scan，不碰 Push/Pull",
        firstScan.Count == 1 && firstScan[0].Action == JournalAction.Scan);
    Check("调度：扫描进行中到达的变更只记脏",
        !await scheduler.ScheduleScanAsync("sched", default));

    await scheduler.SettleAsync(firstScan[0], JournalState.Done, null, null, default);
    var secondScan = await scheduler.ClaimScansAsync(10, default);
    Check("调度：结算后脏标记补扫一次",
        secondScan.Count == 1 && secondScan[0].Id != firstScan[0].Id);

    await scheduler.SettleAsync(secondScan[0], JournalState.Done, null, null, default);
    Check("调度：没有新变更就不再补扫",
        (await scheduler.ClaimScansAsync(10, default)).Count == 0);

    Check("调度：再次出现变更 → 重新入队", await scheduler.ScheduleScanAsync("sched", default));
    var failingScan = await scheduler.ClaimScansAsync(10, default);
    var delay = JournalScheduler.NextDelay(failingScan[0].Attempts, TimeProvider.System);
    Check("调度：退避复用 RetryPolicy（有限、封顶为无限）",
        failingScan.Count == 1
        && delay > TimeSpan.Zero && delay <= TimeSpan.FromSeconds(4)
        && JournalScheduler.NextDelay(6, TimeProvider.System) == Timeout.InfiniteTimeSpan);

    await scheduler.SettleAsync(failingScan[0], JournalState.Failed, "模拟磁盘错误", delay, default);
    Check("调度：失败退避期间不重领",
        (await scheduler.ClaimScansAsync(10, default)).Count == 0);

    // 退避中又有新变更：复用**同一行**并把 not_before 提前（立即重试），attempts 保留。
    Check("调度：退避期内新变更可以重新安排", await scheduler.ScheduleScanAsync("sched", default));
    var retriedScan = await scheduler.ClaimScansAsync(10, default);
    Check("调度：退避期内新变更复用同一行（不再插 attempts=0 的新行，死信上限才有效）",
        retriedScan.Count == 1 && retriedScan[0].Id == failingScan[0].Id);

    await scheduler.SettleAsync(retriedScan[0], JournalState.Pending, null, TimeSpan.FromSeconds(1), default);
    Check("调度：Pending 退避期间保持占用",
        !await scheduler.ScheduleScanAsync("sched", default));

    // ── P0-2：网络同步任务（Pull）有独立去重键；对端离线 3 次仍按退避重试，恢复后收敛 ──
    // 用独立 journal：上面预置了 sched 文件夹的 Push/Pull 对照组，共用一个库会互相领取。
    using var pstore = IndexStore.Open(Path.Combine(schedBase, "p02.db"));
    pstore.Migrate();
    var pscheduler = new JournalScheduler(new JournalStore(pstore));

    Check("P0-2：安排一次网络同步", await pscheduler.SchedulePullAsync("dedupe", default));
    Check("P0-2：同步未结算期间重复安排 → 不叠加", !await pscheduler.SchedulePullAsync("dedupe", default));
    var dedupeFirst = await pscheduler.ClaimPullsAsync(4, default);
    Check("P0-2：只领 Pull",
        dedupeFirst.Count == 1 && dedupeFirst[0].Action == JournalAction.Pull);
    await pscheduler.SettleAsync(dedupeFirst[0], JournalState.Done, null, null, default);
    var dedupeSecond = await pscheduler.ClaimPullsAsync(4, default);
    Check("P0-2：结算后脏标记补一轮",
        dedupeSecond.Count == 1 && dedupeSecond[0].Id != dedupeFirst[0].Id);
    await pscheduler.SettleAsync(dedupeSecond[0], JournalState.Done, null, null, default);
    Check("P0-2：没有新变更就不再补", (await pscheduler.ClaimPullsAsync(4, default)).Count == 0);

    Check("P0-2：扫描与同步的去重键互不挤占",
        await pscheduler.ScheduleScanAsync("keys", default)
        && await pscheduler.SchedulePullAsync("keys", default));
    var keyScans = await pscheduler.ClaimScansAsync(4, default);
    var keyPulls = await pscheduler.ClaimPullsAsync(4, default);
    Check("P0-2：同一文件夹的扫描与同步各领各的", keyScans.Count == 1 && keyPulls.Count == 1);
    await pscheduler.SettleAsync(keyScans[0], JournalState.Done, null, null, default);
    await pscheduler.SettleAsync(keyPulls[0], JournalState.Done, null, null, default);

    // 对端离线 3 次：不重复安排（否则脏标记会在结算后补一条、把退避断言搅乱）。
    Check("P0-2：安排离线对端的同步", await pscheduler.SchedulePullAsync("offline", default));

    var backoff = new List<TimeSpan>();
    var offlineRounds = 0;
    for (var attempt = 0; attempt < 3; attempt++)
    {
        var pulls = await pscheduler.ClaimPullsAsync(4, default);
        if (pulls.Count != 1 || pulls[0].Action != JournalAction.Pull || pulls[0].Attempts != attempt)
        {
            Check($"P0-2：第 {attempt + 1} 次领取（尝试次数 {attempt}）", false);
            break;
        }

        offlineRounds++;
        var wait = JournalScheduler.NextDelay(pulls[0].Attempts, TimeProvider.System);
        backoff.Add(wait);
        await pscheduler.SettleAsync(pulls[0], JournalState.Failed, "对端离线", wait, default);

        // 退避期间不该重领，到点才允许下一次。
        Check($"P0-2：第 {attempt + 1} 次失败后，退避期内不重领",
            (await pscheduler.ClaimPullsAsync(4, default)).Count == 0);
        await Task.Delay(wait + TimeSpan.FromMilliseconds(150));
    }

    Check("P0-2：对端离线 3 次都在重试", offlineRounds == 3);
    Check("P0-2：退避指数增长（第 3 次明显大于第 1 次）",
        backoff.Count == 3 && backoff[2] > backoff[0] * 2);
    Check("P0-2：未到上限，退避仍是有限值", backoff.All(d => d != Timeout.InfiniteTimeSpan));

    var recoveredPull = await pscheduler.ClaimPullsAsync(4, default);
    Check("P0-2：第 4 次领到（尝试次数累计 3）",
        recoveredPull.Count == 1 && recoveredPull[0].Attempts == 3);
    await pscheduler.SettleAsync(recoveredPull[0], JournalState.Done, null, null, default);
    Check("P0-2：对端恢复后同步队列收敛", (await pscheduler.ClaimPullsAsync(4, default)).Count == 0);
    foreach (var leftover in await pscheduler.ClaimScansAsync(4, default))
    {
        await pscheduler.SettleAsync(leftover, JournalState.Done, null, null, default);
    }

    // 手动领取一条 Push 制造 Inflight（模拟上次崩溃遗留），验证启动恢复。
    _ = await sjournal.ClaimAsync(1, default);
    Check("调度：启动恢复把遗留 Inflight 退回", await scheduler.RecoverAsync(default) == 1);
}
finally
{
    try
    {
        Directory.Delete(schedBase, recursive: true);
    }
    catch (IOException)
    {
        // 测试残留目录不影响结论。
    }
}

// ===== 冲突双保留 + 冲突裁决（ENGN-M05 / ENGN-M07 写侧）=====
// 这一段同样用真实目录 + 真实 SQLite：判据是"文件到底还在不在、索引里是什么版本"，
// 用假文件系统测不出"先快照再改名"的顺序，也测不出"冲突副本是否进了索引"。

Console.WriteLine("== 冲突双保留（ENGN-M05） ==");

var conflictBase = Path.Combine(Path.GetTempPath(), "fsync-conflict-" + Guid.NewGuid().ToString("N"));
var conflictRoot = Path.Combine(conflictBase, "tree");
Directory.CreateDirectory(conflictRoot);

try
{
    var conflictDb = Path.Combine(conflictBase, "index.db");
    using var cstore = IndexStore.Open(conflictDb);
    cstore.Migrate();

    var cfolder = await new FolderStore(cstore)
        .UpsertAsync("c-folder", "冲突测试", conflictRoot, type: 0, blockPolicy: 0, default);
    var cconflicts = new ConflictStore(cstore);
    var coordinator = new ConflictCoordinator(
        new ConflictOptions(cfolder.Id, cfolder.RootEntryId, conflictRoot, DeviceShort: 0x10),
        cstore);

    // 本地 {1:2}，远端 {1:1,2:1} → Concurrent；远端 mtime 更新 → 本地败方。
    var localV = new FileVersion(VersionVector.Empty.Increment(1).Increment(1), 1_000);
    var remoteV = new FileVersion(VersionVector.Empty.Increment(1).Increment(2), 2_000);

    async ValueTask SeedLocalAsync(string relative, FileVersion version, string content)
    {
        var full = Path.Join(conflictRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content);
        await cstore.ApplyRemoteAsync(
            cfolder.Id,
            cfolder.RootEntryId,
            [new RemoteEntryWrite(relative, EntryType.File, content.Length, version.MtimeUtcTicks,
                FileVersion.Encode(version), false, [])],
            default);
    }

    // ── 1. 本地败方：先快照 → 改名 → 索引写冲突副本 + 记冲突行 ──
    await SeedLocalAsync("doc.txt", localV, "local-doc");
    var expected = ConflictResolver.Resolve(
        new ConflictSide(localV, 0x10, true, "doc.txt"),
        new ConflictSide(remoteV, 0x20, false, "doc.txt"));

    var outcome = await coordinator.HandleAsync(
        "doc.txt",
        new ConflictSide(localV, 0x10, true, "doc.txt"),
        new ConflictSide(remoteV, 0x20, false, "doc.txt"),
        default);

    Check("冲突：本地败方被改名（RemoteKeepsName）",
        outcome.Status == ConflictStatus.RemoteKeepsName
        && outcome.ConflictPath == expected.ConflictFileName);
    Check("冲突：原路径腾空、冲突名下有内容",
        !File.Exists(Path.Join(conflictRoot, "doc.txt"))
        && File.ReadAllText(Path.Join(conflictRoot, expected.ConflictFileName)) == "local-doc");
    Check("冲突：改名前进版本库（内容可恢复）",
        outcome.BackupPath is not null
        && File.Exists(outcome.BackupPath)
        && File.ReadAllText(outcome.BackupPath) == "local-doc");

    var conflictWrite = coordinator.BuildConflictWrite(outcome);
    await cstore.ApplyRemoteAsync(cfolder.Id, cfolder.RootEntryId, [conflictWrite], default);
    var conflictRowId = await coordinator.RecordAsync(outcome, default);
    var recorded = await cconflicts.GetAsync(conflictRowId, default);

    Check("冲突：副本进入索引（按冲突名可查到）",
        (await IndexSnapshot.BuildAsync(cstore, cfolder, provider: null, default, includeTombstones: true))
            is var afterWrite
        && afterWrite.TryGetFile(expected.ConflictFileName, out var conflictFile)
        && !conflictFile.Row.Deleted
        && conflictFile.Row.Size == "local-doc".Length);
    Check("冲突：conflict 表记录了原路径与败方路径",
        recorded is { Resolved: false }
        && recorded.Path == "doc.txt"
        && recorded.LoserPath == expected.ConflictFileName);

    // ── 1b. 证据：两侧设备/大小/时间/全文 SHA-256 ──
    const string EvidenceLocal = "local-evidence";
    const string EvidenceRemote = "remote-evidence";
    await SeedLocalAsync("evidence.txt", localV, EvidenceLocal);
    var evidenceOutcome = await coordinator.HandleAsync(
        "evidence.txt",
        new ConflictSide(localV, 0x10, true, "evidence.txt", Size: EvidenceLocal.Length, DeviceLabel: "device-local"),
        new ConflictSide(remoteV, 0x20, false, "evidence.txt", Size: EvidenceRemote.Length, DeviceLabel: "device-remote"),
        default);
    await File.WriteAllTextAsync(Path.Join(conflictRoot, "evidence.txt"), EvidenceRemote);
    var evidenceId = await coordinator.RecordAsync(evidenceOutcome, default);
    var evidence = await cconflicts.GetAsync(evidenceId, default);

    static string Sha256Hex(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    Check("冲突证据：两侧设备可读 ID",
        evidence is not null
        && evidence.Local.Device == "device-local"
        && evidence.Remote.Device == "device-remote");
    Check("冲突证据：两侧大小与 mtime",
        evidence is not null
        && evidence.Local.Size == EvidenceLocal.Length
        && evidence.Remote.Size == EvidenceRemote.Length
        && evidence.Local.MtimeUtc == localV.MtimeUtcTicks
        && evidence.Remote.MtimeUtc == remoteV.MtimeUtcTicks);
    Check("冲突证据：两侧全文哈希与内容一致",
        evidence is not null
        && evidence.Local.Hash is not null
        && evidence.Remote.Hash is not null
        && Convert.ToHexString(evidence.Local.Hash).ToLowerInvariant() == Sha256Hex(EvidenceLocal)
        && Convert.ToHexString(evidence.Remote.Hash).ToLowerInvariant() == Sha256Hex(EvidenceRemote));

    var again = await coordinator.HandleAsync(
        "doc.txt",
        new ConflictSide(localV, 0x10, true, "doc.txt"),
        new ConflictSide(remoteV, 0x20, false, "doc.txt"),
        default);
    Check("冲突：原路径已空但副本在 → AlreadyMoved（崩溃恢复）",
        again.Status == ConflictStatus.AlreadyMoved
        && again.ConflictPath == expected.ConflictFileName);

    // ── 2. 本地胜方：不改名、不动磁盘 ──
    await SeedLocalAsync("win.txt", new FileVersion(localV.Vector, 9_000), "local-win");
    var winOutcome = await coordinator.HandleAsync(
        "win.txt",
        new ConflictSide(new FileVersion(localV.Vector, 9_000), 0x10, true, "win.txt"),
        new ConflictSide(remoteV, 0x20, false, "win.txt"),
        default);
    Check("冲突：本地胜方只报状态，不碰磁盘",
        winOutcome.Status == ConflictStatus.LocalKeepsName
        && File.ReadAllText(Path.Join(conflictRoot, "win.txt")) == "local-win");

    // ── 3. 冲突名已被占用：不覆盖、不删除，挂起 ──
    await SeedLocalAsync("clash.txt", localV, "clash-local");
    var clashName = ConflictResolver.Resolve(
        new ConflictSide(localV, 0x10, true, "clash.txt"),
        new ConflictSide(remoteV, 0x20, false, "clash.txt")).ConflictFileName;
    await File.WriteAllTextAsync(Path.Join(conflictRoot, clashName), "someone-else");
    var clash = await coordinator.HandleAsync(
        "clash.txt",
        new ConflictSide(localV, 0x10, true, "clash.txt"),
        new ConflictSide(remoteV, 0x20, false, "clash.txt"),
        default);
    Check("冲突：冲突名被占用 → Deferred 且两份都没丢",
        clash.Status == ConflictStatus.Deferred
        && File.ReadAllText(Path.Join(conflictRoot, "clash.txt")) == "clash-local"
        && File.ReadAllText(Path.Join(conflictRoot, clashName)) == "someone-else");

    // ── 4. 回滚：胜方没传成功时，败方必须回到原名 ──
    await SeedLocalAsync("rollback.txt", localV, "rollback-local");
    var rollbackOutcome = await coordinator.HandleAsync(
        "rollback.txt",
        new ConflictSide(localV, 0x10, true, "rollback.txt"),
        new ConflictSide(remoteV, 0x20, false, "rollback.txt"),
        default);
    Check("前置：回滚前原路径已空",
        rollbackOutcome.Status == ConflictStatus.RemoteKeepsName
        && !File.Exists(Path.Join(conflictRoot, "rollback.txt")));
    Check("冲突：回滚把败方移回原名",
        await coordinator.RollbackAsync(rollbackOutcome, default)
        && File.ReadAllText(Path.Join(conflictRoot, "rollback.txt")) == "rollback-local"
        && !File.Exists(Path.Join(conflictRoot, rollbackOutcome.ConflictPath!)));

    // ── 5. 路径越界不产生改名 ──
    var escape = await coordinator.HandleAsync(
        "../escape.txt",
        new ConflictSide(localV, 0x10, true, "escape.txt"),
        new ConflictSide(remoteV, 0x20, false, "escape.txt"),
        default);
    Check("冲突：越界路径被拒", escape.Status == ConflictStatus.Failed);

    Check("收敛断言：文件名集合相同为 true",
        ConflictCoordinator.VerifyConverged(["a", "b.sync-conflict"], ["b.sync-conflict", "a"]));
    Check("收敛断言：名字不同为 false",
        !ConflictCoordinator.VerifyConverged(["a", "b.sync-conflict-x"], ["a", "b.sync-conflict-y"]));
    Check("收敛断言：数量不同为 false", !ConflictCoordinator.VerifyConverged(["a"], ["a", "b"]));

    // ── 6. 选择结果把冲突单独交出来，且不混进传送计划 ──
    var zBlock = new BlockRef(0, 5, H(90));
    var remoteZ = new RemoteFile(
        new FileEntry("z.txt", remoteV, false, false, [zBlock.Hash]), 2_000, [zBlock]);
    var remoteA = new RemoteFile(
        new FileEntry("a.txt", remoteV, false, false, [zBlock.Hash]), 2_000, [zBlock]);
    var view = new LocalIndexView(
        new Dictionary<string, LocalEntry>(StringComparer.Ordinal)
        {
            ["z.txt"] = new LocalEntry(localV, false, false, []),
        },
        new HashSet<BlockHash>());
    var selection = TransferPlanner.Select([remoteZ, remoteA], view);
    Check("选择：冲突只进 Conflicts，不进待传项",
        selection.Tally.Conflict == 1
        && selection.Conflicts.Count == 1
        && selection.Conflicts[0].File.Path == "z.txt"
        && selection.Items.Count == 1
        && selection.Items[0].Path == "a.txt");

    // ── 7. 三种裁决 ──
    async ValueTask<(long Id, FileVersion Local, FileVersion Remote, string Loser)> SeedResolveAsync(
        string stem)
    {
        var original = stem + ".txt";
        var loser = ConflictNaming.Build(original, localV.MtimeUtcTicks, 0x10);
        var originalFull = Path.Join(conflictRoot, original);
        var loserFull = Path.Join(conflictRoot, loser);

        await File.WriteAllTextAsync(originalFull, "remote-" + stem);
        await File.WriteAllTextAsync(loserFull, "local-" + stem);
        await cstore.ApplyRemoteAsync(
            cfolder.Id,
            cfolder.RootEntryId,
            [
                new RemoteEntryWrite(original, EntryType.File, ("remote-" + stem).Length,
                    remoteV.MtimeUtcTicks, FileVersion.Encode(remoteV), false, []),
                new RemoteEntryWrite(loser, EntryType.File, ("local-" + stem).Length,
                    localV.MtimeUtcTicks, FileVersion.Encode(localV), false, []),
            ],
            default);

        var id = await cconflicts.RecordAsync(
            cfolder.Id, original, loser, 1_700_000_000_000,
            new ConflictSideRow("device-local", ("local-" + stem).Length, localV.MtimeUtcTicks, null),
            new ConflictSideRow("device-remote", ("remote-" + stem).Length, remoteV.MtimeUtcTicks, null),
            default);
        return (id, localV, remoteV, loser);
    }

    var commands = new ConflictCommands(cstore, 0x10);

    var keepLocal = await SeedResolveAsync("keep-local");
    Check("裁决：KeepLocal 返回 true",
        await commands.ResolveAsync(keepLocal.Id, ConflictChoice.KeepLocal, default));
    Check("裁决：KeepLocal 原路径换成败方内容",
        File.ReadAllText(Path.Join(conflictRoot, "keep-local.txt")) == "local-keep-local"
        && !File.Exists(Path.Join(conflictRoot, keepLocal.Loser)));
    var keepLocalRow = await cstore.GetByParentName(cfolder.RootEntryId, "keep-local.txt".AsSpan(), default);
    Check("裁决：KeepLocal 版本支配双方（合并后本地 +1）",
        keepLocalRow is not null
        && FileVersion.TryDecode(keepLocalRow.Version, out var merged)
        && merged.Vector.Compare(keepLocal.Local.Vector) == VersionRelation.Greater
        && merged.Vector.Compare(keepLocal.Remote.Vector) == VersionRelation.Greater);
    var keepLocalTomb = await cstore.GetByParentName(cfolder.RootEntryId, keepLocal.Loser.AsSpan(), default);
    Check("裁决：KeepLocal 冲突副本写成墓碑",
        keepLocalTomb is { Deleted: true }
        && (await cconflicts.GetAsync(keepLocal.Id, default)) is { Resolved: true });
    Check("裁决：KeepLocal 覆盖前已备份远端内容",
        Directory.GetFiles(Path.Join(conflictRoot, ".fsync-versions", cfolder.Id, "keep-local.txt"))
            .Any(p => File.ReadAllText(p) == "remote-keep-local"));

    var keepRemote = await SeedResolveAsync("keep-remote");
    Check("裁决：KeepRemote 返回 true",
        await commands.ResolveAsync(keepRemote.Id, ConflictChoice.KeepRemote, default));
    Check("裁决：KeepRemote 保留原路径、删掉败方副本",
        File.ReadAllText(Path.Join(conflictRoot, "keep-remote.txt")) == "remote-keep-remote"
        && !File.Exists(Path.Join(conflictRoot, keepRemote.Loser)));
    var keepRemoteTomb = await cstore.GetByParentName(cfolder.RootEntryId, keepRemote.Loser.AsSpan(), default);
    Check("裁决：KeepRemote 败方行是墓碑",
        keepRemoteTomb is { Deleted: true }
        && (await cconflicts.GetAsync(keepRemote.Id, default)) is { Resolved: true });
    Check("裁决：KeepRemote 删除前已备份本地内容",
        Directory.GetFiles(Path.Join(conflictRoot, ".fsync-versions", cfolder.Id, keepRemote.Loser))
            .Any(p => File.ReadAllText(p) == "local-keep-remote"));

    var keepBoth = await SeedResolveAsync("keep-both");
    Check("裁决：KeepBoth 返回 true 且两份都在",
        await commands.ResolveAsync(keepBoth.Id, ConflictChoice.KeepBoth, default)
        && File.Exists(Path.Join(conflictRoot, "keep-both.txt"))
        && File.Exists(Path.Join(conflictRoot, keepBoth.Loser))
        && (await cconflicts.GetAsync(keepBoth.Id, default)) is { Resolved: true });

    Check("裁决：已解决的冲突再裁决返回 false",
        !await commands.ResolveAsync(keepBoth.Id, ConflictChoice.KeepBoth, default));
    Check("裁决：不存在的冲突返回 false",
        !await commands.ResolveAsync(999_999, ConflictChoice.KeepBoth, default));
}
catch (Exception ex)
{
    failures++;
    checks++;
    Console.WriteLine($"  FAIL  冲突用例异常：{ex.GetType().Name} {ex.Message}");
}
finally
{
    try
    {
        Directory.Delete(conflictBase, recursive: true);
    }
    catch (IOException)
    {
        // 句柄释放延迟。
    }
}

// ===== 扫描落库：RawEntry → entry 行（id 分配 / 版本 / 重命名 / 类型变化）=====
// 这一段用**真实的临时目录 + 真实的 SQLite 库**，不 mock 文件系统：
// 重命名能不能被识别成"移动"，取决于 NTFS FileId 与 mtime 是否真的没变 —— 假的测不出来。

ulong DeviceCounter(byte[] stored) =>
    FileVersion.TryDecode(stored, out var decoded) ? decoded.Vector[7] : 0;

void SeedBlock(IndexStore store, long entryId)
{
    using var command = store.Connection.CreateCommand();
    command.CommandText =
        "INSERT OR REPLACE INTO block(entry_id, idx, off, len, hash) VALUES($id, 0, 0, 5, $hash)";
    command.Parameters.AddWithValue("$id", entryId);
    command.Parameters.AddWithValue("$hash", new byte[32]);
    command.ExecuteNonQuery();
}

long BlockCount(IndexStore store, long entryId)
{
    using var command = store.Connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM block WHERE entry_id = $id";
    command.Parameters.AddWithValue("$id", entryId);
    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
}

var scanBase = Path.Combine(Path.GetTempPath(), "fsync-scan-" + Guid.NewGuid().ToString("N"));
var scanRoot = Path.Combine(scanBase, "tree");
var scanDb = Path.Combine(scanBase, "index.db");

Console.WriteLine("== 扫描落库（SCAN→STOR 接缝）==");

try
{
    Directory.CreateDirectory(Path.Combine(scanRoot, "sub"));
    await File.WriteAllTextAsync(Path.Combine(scanRoot, "a.txt"), "hello");
    await File.WriteAllTextAsync(Path.Combine(scanRoot, "b.txt"), "world!!");
    await File.WriteAllTextAsync(Path.Combine(scanRoot, "sub", "c.txt"), "nested");

    using (var scanStore = IndexStore.Open(scanDb))
    {
        scanStore.Migrate();
        Check("V4：meta 发号器随迁移建好", scanStore.PeekNextEntryId() >= 1);

        var folderStore = new FolderStore(scanStore);
        var folderRow = await folderStore.UpsertAsync("f-scan", "扫描测试", scanRoot, 0, 0, default);
        var rootRow = await scanStore.GetById(folderRow.RootEntryId, default);

        Check("folder：根条目 parent_id=0 且类型为目录",
            rootRow is { ParentId: 0, Type: EntryType.Directory });
        Check("folder：重复 Upsert 复用同一个根条目",
            (await folderStore.UpsertAsync("f-scan", "扫描测试", scanRoot, 0, 0, default)).RootEntryId
            == folderRow.RootEntryId);

        var scanner = new FullScanner();
        var writer = new EntryBatchWriter(scanStore, folderRow.Id);
        var ingestor = new ScanIngestor(scanStore, writer, folderRow.RootEntryId, device: 7);

        var summary = await scanner.ScanAsync(scanRoot, ingestor, default);
        Check("落库：扫到 3 文件 + 1 目录",
            summary is { Files: 3, Directories: 1, SkippedDirectories: 0 });
        Check("落库：新增 4 条，无更新/移动",
            ingestor.Stats is { Added: 4, Updated: 0, Moved: 0, Unchanged: 0 });

        var rootChildren = await scanStore.GetChildren(folderRow.RootEntryId, includeDeleted: false, default);
        Check("落库：根下 3 个直接子项", rootChildren.Count == 3);

        var aBefore = await scanStore.GetByParentName(folderRow.RootEntryId, "a.txt".AsSpan(), default);
        Check("落库：a.txt 的大小与 FileId 都想落地了",
            aBefore is { Size: 5, FsFileId.Length: 8 });

        var subRow = await scanStore.GetByParentName(folderRow.RootEntryId, "sub".AsSpan(), default);
        var subChildren = subRow is null
            ? (IReadOnlyList<EntryRow>)[]
            : await scanStore.GetChildren(subRow.Id, includeDeleted: false, default);
        Check("落库：子目录里的 c.txt 挂在 sub.id 下",
            subChildren.Count == 1 && subChildren[0].Name == "c.txt");
        Check("落库：block_size 按文件夹策略写入（此处 0=整文件单块）",
            rootChildren.All(x => x.BlockSize == 0));
        Check("落库：扫描出来的行都带这个文件夹的作用域",
            (await scanStore.GetStatsAsync(folderRow.Id, default)) is { Files: 3, TotalBytes: 18 });

        // ---- 重扫：什么都没变 ----
        var idsBefore = scanStore.PeekNextEntryId();
        ingestor.Reset();
        await scanner.ScanAsync(scanRoot, ingestor, default);
        Check("重扫：4 条全部 Unchanged（不写库、seq 不动）",
            ingestor.Stats is { Added: 0, Updated: 0, Moved: 0, Unchanged: 4 });
        Check("重扫：发号器没有前进（不白占 id）",
            scanStore.PeekNextEntryId() == idsBefore);

        // ---- 改内容 ----
        await File.WriteAllTextAsync(Path.Combine(scanRoot, "a.txt"), "hello world!!!");
        ingestor.Reset();
        await scanner.ScanAsync(scanRoot, ingestor, default);

        var aAfter = await scanStore.GetByParentName(folderRow.RootEntryId, "a.txt".AsSpan(), default);
        Check("改内容：id 不变、size 更新", aAfter is { Size: 14 } && aAfter.Id == aBefore!.Id);
        Check("改内容：版本计数器前进（本机 +1）",
            aAfter is not null && DeviceCounter(aAfter.Version) > DeviceCounter(aBefore!.Version));
        Check("改内容：seq 前进（会出现在 delta 里）",
            aAfter is not null && aAfter.Seq > aBefore!.Seq);
        Check("改内容：只变 1 条，其余仍 Unchanged",
            ingestor.Stats is { Added: 0, Updated: 1, Moved: 0, Unchanged: 3 });

        // ---- 重命名：FileId 命中，应判为移动而不是"删一个 + 建一个" ----
        var bBefore = await scanStore.GetByParentName(folderRow.RootEntryId, "b.txt".AsSpan(), default);
        Check("前置：b.txt 有 FileId（重命名识别的前提）", bBefore?.FsFileId is { Length: 8 });

        if (bBefore?.FsFileId is not null)
        {
            File.Move(
                Path.Combine(scanRoot, "b.txt"),
                Path.Combine(scanRoot, "b-renamed.txt"));

            ingestor.Reset();
            await scanner.ScanAsync(scanRoot, ingestor, default);

            var renamed = await scanStore.GetByParentName(
                folderRow.RootEntryId, "b-renamed.txt".AsSpan(), default);
            var oldName = await scanStore.GetByParentName(
                folderRow.RootEntryId, "b.txt".AsSpan(), default);

            Check("重命名：判为移动，未计为新增",
                ingestor.Stats is { Moved: 1, Added: 0 });
            Check("重命名：复用原 id、旧名消失",
                renamed is not null && renamed.Id == bBefore.Id && oldName is null);
            Check("重命名：版本前进但 size 不变（不重传块的前提）",
                renamed is { Size: 7 } && DeviceCounter(renamed.Version) > DeviceCounter(bBefore.Version));
        }

        // ---- 类型变化：文件 → 同名目录，旧块必须清掉 ----
        var subId = (await scanStore.GetByParentName(
            folderRow.RootEntryId, "sub".AsSpan(), default))!.Id;
        var cBefore = await scanStore.GetByParentName(subId, "c.txt".AsSpan(), default);
        SeedBlock(scanStore, cBefore!.Id);
        Check("前置：块种子行已写入", BlockCount(scanStore, cBefore.Id) == 1);

        var cPath = Path.Combine(scanRoot, "sub", "c.txt");
        File.Delete(cPath);
        Directory.CreateDirectory(cPath);

        ingestor.Reset();
        await scanner.ScanAsync(scanRoot, ingestor, default);

        var cAfter = await scanStore.GetByParentName(subId, "c.txt".AsSpan(), default);
        Check("类型变化：type 变目录、id 不变",
            cAfter is { Type: EntryType.Directory } && cAfter.Id == cBefore.Id);
        Check("类型变化：旧块被清空（否则目录行会挂着文件的块区间）",
            cAfter is not null && BlockCount(scanStore, cAfter.Id) == 0);

        // ---- 快照带墓碑（ENGN-M04 的删除面）----
        // 这一段的判据是"推出去的索引里有没有墓碑"，两个方向都要看：
        //   · 默认不带（恢复/自查只看活条目）；
        //   · 带了就必须连**被删目录的子项**一起带 —— 少了它，对端永远删不空那个目录。
        var liveSnapshot = await IndexSnapshot.BuildAsync(scanStore, folderRow, provider: null, default);
        Check("快照默认不含墓碑",
            liveSnapshot.Files.All(f => !f.Row.Deleted) && liveSnapshot.Directories.All(d => !d.Row.Deleted));

        var aRow = await scanStore.GetByParentName(folderRow.RootEntryId, "a.txt".AsSpan(), default);
        var tombVersion = FileVersion.Encode(new FileVersion(VersionVector.Empty.Increment(9), 0));
        Check("前置：a.txt 写成墓碑", await scanStore.MarkDeletedAsync(aRow!.Id, tombVersion, default));
        Check("前置：sub 整棵子树写成墓碑", await scanStore.MarkDeletedSubtreeAsync(subId, 9, default) == 2);

        var withTombstones = await IndexSnapshot.BuildAsync(
            scanStore, folderRow, provider: null, default, includeTombstones: true);

        Check("快照带墓碑：a.txt 在且标记为删除",
            withTombstones.TryGetFile("a.txt", out var aTomb) && aTomb.Row.Deleted);
        Check("快照带墓碑：活文件只剩 b-renamed.txt",
            withTombstones.Files.Count(f => !f.Row.Deleted) == 1);
        Check("快照带墓碑：被删目录本身在目录列表里",
            withTombstones.Directories.Any(d => d.Path == "sub" && d.Row.Deleted));
        Check("快照带墓碑：被删目录的子项也要发出去（否则对端删不空）",
            withTombstones.Directories.Any(d => d.Path == "sub/c.txt"));
    }
}
finally
{
    try
    {
        Directory.Delete(scanBase, recursive: true);
    }
    catch (IOException)
    {
        // 与上面的清理同理：残留目录不影响结论。
    }
}

Console.WriteLine();
// ---------- ENGN-M04 传输编排：计划 / 修复 / 执行 ----------

var peerX = new DeviceId(0x1111_1111_1111_1111, 1, 2, 3);
var peerY = new DeviceId(0x2222_2222_2222_2222, 4, 5, 6);
var versionA = new FileVersion(VersionVector.Empty.Increment(3), 7777);
var hashA = BlockHasher.Compute("aa"u8);
var hashB = BlockHasher.Compute("bb"u8);
var remoteRefs = new[] { new BlockRef(0, 2, hashA), new BlockRef(2, 2, hashB) };
var remoteFile = new RemoteFile(
    new FileEntry("a.txt", versionA, Deleted: false, Unreadable: false, [hashA, hashB]), 7777, remoteRefs);

var selectAll = TransferPlanner.Select([remoteFile], LocalIndexView.Empty);
Check("计划：本地没有 → 整份拉取，且取全部块",
    selectAll.Tally.All == 1 && selectAll.Items.Count == 1 && selectAll.Items[0].Wanted.Length == 2);

var localEqual = new Dictionary<string, LocalEntry>(StringComparer.Ordinal)
{
    ["a.txt"] = new LocalEntry(versionA, Deleted: false, Unreadable: false, [hashA, hashB]),
};
var selectNone = TransferPlanner.Select([remoteFile], LocalIndexView.FromEntries(localEqual));
Check("计划：版本相同 → 无需求", selectNone.Tally.None == 1 && selectNone.Items.Count == 0);

Check("计划：无可用对端 → 空计划（不是错误）", TransferPlanner.Plan("tree", selectAll.Items, []).IsEmpty);

TransferItem Make(string path, long size) => new(path, size, 0, [], default, [], []);

var multiPlan = TransferPlanner.Plan(
    "tree",
    [Make("f1", 100), Make("f2", 10), Make("f3", 10)],
    [new PeerCapacity(peerX), new PeerCapacity(peerY)]);
Check("计划：按已分字节摊派（大文件先占一个源）",
    multiPlan.Files.Count == 3 && multiPlan.Files[0].Source == peerX && multiPlan.Files[1].Source == peerY);

var repaired = TransferPlanner.Repair(multiPlan, "f1", BlockFetchStatus.Unavailable);
Check("修复：Unavailable → 摘掉该条并记入重取索引",
    repaired.Files.Count == 2 && repaired.ReindexPaths.Count == 1 && repaired.ReindexPaths[0] == "f1");

var afterTimeout = TransferPlanner.Repair(multiPlan, "f1", BlockFetchStatus.Timeout);
Check("修复：超时不摘条目（交给换源）", afterTimeout.Files.Count == 3 && afterTimeout.ReindexPaths.Count == 0);

// 执行器：真磁盘 + 内存块源
var xferRoot = Path.Join(Path.GetTempPath(), "fsync-exec-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(xferRoot);

var payload = new byte[] { 1, 2, 3, 4, 5 };
var payloadHash = BlockHasher.Compute(payload);
var fileVersion = new FileVersion(VersionVector.Empty.Increment(5), 424242);

var okItem = new TransferItem(
    "a.txt", payload.Length, 424242, FileVersion.Encode(fileVersion), fileVersion,
    [new BlockRef(0, payload.Length, payloadHash)], [0]);

var goodExec = new TransferExecutor(
    new Dictionary<DeviceId, IBlockSource> { [peerX] = new FakeBlockSource(peerX, _ => payload) },
    new TransferOptions(xferRoot));
var goodReport = await goodExec.ExecuteAsync(
    new TransferPlan("tree", [new PlannedFile(okItem, peerX)], []), default);

Check("执行：提交 1 个文件、字节数正确", goodReport.CommittedCount == 1 && goodReport.Bytes == payload.Length);
Check("执行：落盘内容与块一致",
    File.Exists(Path.Join(xferRoot, "a.txt"))
    && File.ReadAllBytes(Path.Join(xferRoot, "a.txt")).SequenceEqual(payload));

var tempLeft = Directory.Exists(Path.Join(xferRoot, TransferOptions.TempDirectoryName))
    ? Directory.GetFiles(Path.Join(xferRoot, TransferOptions.TempDirectoryName)).Length
    : 0;
Check("执行：临时文件不残留", tempLeft == 0);

var emptyItem = new TransferItem(
    "empty.bin", 0, 424242, FileVersion.Encode(fileVersion), fileVersion, [], []);
var emptyReport = await goodExec.ExecuteAsync(
    new TransferPlan("tree", [new PlannedFile(emptyItem, peerX)], []), default);
Check("执行：空文件也提交（0 块不是失败）",
    emptyReport.CommittedCount == 1 && File.Exists(Path.Join(xferRoot, "empty.bin")));

var badExec = new TransferExecutor(
    new Dictionary<DeviceId, IBlockSource> { [peerX] = new FakeBlockSource(peerX, _ => null) },
    new TransferOptions(xferRoot));
var badItem = new TransferItem(
    "b.txt", payload.Length, 424242, FileVersion.Encode(fileVersion), fileVersion,
    [new BlockRef(0, payload.Length, payloadHash)], [0]);
var badReport = await badExec.ExecuteAsync(
    new TransferPlan("tree", [new PlannedFile(badItem, peerX)], []), default);

Check("执行：Unavailable → 不提交、不留文件",
    badReport.Failures.Count == 1
    && badReport.Failures[0].Status == BlockFetchStatus.Unavailable
    && !File.Exists(Path.Join(xferRoot, "b.txt")));

var escapeItem = new TransferItem(
    "../escape.txt", payload.Length, 424242, FileVersion.Encode(fileVersion), fileVersion,
    [new BlockRef(0, payload.Length, payloadHash)], [0]);
var escapeReport = await goodExec.ExecuteAsync(
    new TransferPlan("tree", [new PlannedFile(escapeItem, peerX)], []), default);

Check("执行：../ 穿越被拒（且没有写到根外）",
    escapeReport.Failures.Count == 1
    && !File.Exists(Path.Join(Path.GetDirectoryName(xferRoot)!, "escape.txt")));

try
{
    Directory.Delete(xferRoot, recursive: true);
}
catch (IOException)
{
    // 句柄释放延迟。
}

// ---------- 句柄级路径闸（P0-3）----------
// 字符串层看这两个路径都"在根内"，只有真实属性/句柄能发现 junction 指向根外。
Console.WriteLine("== 句柄级路径闸 ==");
var jRoot = Path.Join(Path.GetTempPath(), "fsync-exec-j-" + Guid.NewGuid().ToString("N"));
var jOutside = Path.Join(Path.GetTempPath(), "fsync-exec-jo-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(jRoot);
Directory.CreateDirectory(jOutside);
File.WriteAllText(Path.Join(jOutside, "victim.txt"), "outside");
var jLink = Path.Join(jRoot, "jlink");
var jRootTmp = Path.Join(Path.GetTempPath(), "fsync-exec-jt-" + Guid.NewGuid().ToString("N"));
var jOutsideTmp = Path.Join(Path.GetTempPath(), "fsync-exec-jto-" + Guid.NewGuid().ToString("N"));
var tempLink = string.Empty;
try
{
    var madeJ = TryMakeJunction(jLink, jOutside);
    Check("junction 创建成功（执行器前置）", madeJ);
    if (madeJ)
    {
        Check("字符串层放行 junction 路径", PathGuard.Check("jlink/new.txt") == PathCheck.Ok);

        var jExec = new TransferExecutor(
            new Dictionary<DeviceId, IBlockSource> { [peerX] = new FakeBlockSource(peerX, _ => payload) },
            new TransferOptions(jRoot));
        var jItem = new TransferItem(
            "jlink/new.txt", payload.Length, 424242, FileVersion.Encode(fileVersion), fileVersion,
            [new BlockRef(0, payload.Length, payloadHash)], [0]);
        var jReport = await jExec.ExecuteAsync(
            new TransferPlan("tree", [new PlannedFile(jItem, peerX)], []), default);
        Check("junction 落点拒写且根外无文件",
            jReport.Failures.Count == 1 && !File.Exists(Path.Join(jOutside, "new.txt")));

        var jDeleter = new DeleteExecutor(new DeleteOptions(jRoot, DeviceShort: 0x7f3a));
        var jDel = await jDeleter.ExecuteAsync("f1", ["jlink/victim.txt"], dryRun: false, default);
        Check("junction 删除拒绝且根外文件仍在",
            jDel.Items[0].Status == DeleteStatus.Failed && File.Exists(Path.Join(jOutside, "victim.txt")));
    }

    // 临时目录被换成 junction：写正常路径也不能把临时数据放到根外。
    Directory.CreateDirectory(jRootTmp);
    Directory.CreateDirectory(jOutsideTmp);
    tempLink = Path.Join(jRootTmp, TransferOptions.TempDirectoryName);
    var madeTmp = TryMakeJunction(tempLink, jOutsideTmp);
    Check("临时目录 junction 创建成功", madeTmp);
    if (madeTmp)
    {
        var tExec = new TransferExecutor(
            new Dictionary<DeviceId, IBlockSource> { [peerX] = new FakeBlockSource(peerX, _ => payload) },
            new TransferOptions(jRootTmp));
        var tItem = new TransferItem(
            "ok.txt", payload.Length, 424242, FileVersion.Encode(fileVersion), fileVersion,
            [new BlockRef(0, payload.Length, payloadHash)], [0]);
        var tReport = await tExec.ExecuteAsync(
            new TransferPlan("tree", [new PlannedFile(tItem, peerX)], []), default);
        Check("临时目录是 junction → 整条失败，根内外都不落文件",
            tReport.Failures.Count == 1
            && !File.Exists(Path.Join(jRootTmp, "ok.txt"))
            && Directory.GetFiles(jOutsideTmp).Length == 0);
    }
}
finally
{
    // 先删链接本身（只删链接，不递归进目标），再删两侧目录。
    foreach (var link in new[] { jLink, tempLink })
    {
        if (link.Length == 0)
        {
            continue;
        }

        try
        {
            Directory.Delete(link);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    foreach (var dir in new[] { jRoot, jOutside, jRootTmp, jOutsideTmp })
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

// ---------- 删除保护（ENGN-M06）----------
// 判据是"该拦的拦住、不该拦的不拦"，尤其是两处容易写反的边界：
//   1. 小目录（<50 条）删过半要拦 —— 架构 §6.7 的 max(100,5%) 在这里等于永不触发；
//   2. 批准是一次性的，不是常驻开关。
Console.WriteLine("== 删除保护（ENGN-M06） ==");
{
    var policy = DeletePolicy.Default;
    // 这条不是凑数：`new DeletePolicy()` 在 struct 上取的是"全零默认值"，不是主构造函数的可选默认值。
    // 少了这条断言，默认阈值会静默变成 (0, 0)，保护还在但判据全错。
    Check("默认阈值是 10 条 / 5%", policy.MinAbsolute == 10 && Math.Abs(policy.Ratio - 0.05) < 1e-12);
    Check("大目录删 40/1000 放行", DeleteGuard.Evaluate(40, 1000, policy) == DeleteDecision.Allow);
    Check("大目录删 60/1000 要确认", DeleteGuard.Evaluate(60, 1000, policy) == DeleteDecision.RequireConfirmation);
    Check("小目录删 6/10 要确认（过半）", DeleteGuard.Evaluate(6, 10, policy) == DeleteDecision.RequireConfirmation);
    Check("小目录删 5/10 放行", DeleteGuard.Evaluate(5, 10, policy) == DeleteDecision.Allow);
    Check("删 0 条放行", DeleteGuard.Evaluate(0, 0, policy) == DeleteDecision.Allow);
    Check("总数为 0 却要删 → 拒绝", DeleteGuard.Evaluate(1, 0, policy) == DeleteDecision.Reject);
    Check("要删的比索引还多 → 拒绝", DeleteGuard.Evaluate(11, 10, policy) == DeleteDecision.Reject);
    Check("负数输入 → 拒绝", DeleteGuard.Evaluate(-1, 10, policy) == DeleteDecision.Reject);

    var nan = DeleteGuard.Evaluate(11, 1000, new DeletePolicy(10, double.NaN));
    Check("NaN 比例退化为绝对底线（不静默放行）", nan == DeleteDecision.RequireConfirmation);
    Check("阈值 = max(绝对线, 比例线)", policy.Threshold(1000) == 50 && policy.Threshold(100) == 10);

    var guard = new DeleteGuard();
    Check("未批准时 60/100 要确认", guard.Check("f1", 60, 1000) == DeleteDecision.RequireConfirmation);
    guard.RecordApproval("f1", 60);
    Check("批准后同数量放行", guard.Check("f1", 60, 1000) == DeleteDecision.Allow);
    Check("批准数量不够仍然要确认", guard.Check("f1", 61, 1000) == DeleteDecision.RequireConfirmation);
    Check("消费批准成功", guard.TryConsumeApproval("f1", 60));
    Check("批准是一次性的", guard.Check("f1", 60, 1000) == DeleteDecision.RequireConfirmation);
    Check("另一个文件夹不受影响", guard.PeekApproval("f2") == 0);
}

// ---------- 删除执行（ENGN-M04 删除面）----------
Console.WriteLine("== 删除执行（进版本库后删） ==");
var delRoot = Path.Join(Path.GetTempPath(), "fsync-engine-delete-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(delRoot);

try
{
    Directory.CreateDirectory(Path.Join(delRoot, "keep"));
    Directory.CreateDirectory(Path.Join(delRoot, "empty"));
    File.WriteAllText(Path.Join(delRoot, "a.txt"), "hello fsync");
    File.WriteAllText(Path.Join(delRoot, "keep", "b.txt"), "keep me");
    File.WriteAllText(Path.Join(delRoot, "dry.txt"), "untouched");

    var deleter = new DeleteExecutor(new DeleteOptions(delRoot, DeviceShort: 0x7f3a));

    var report = await deleter.ExecuteAsync("f1", ["a.txt"], dryRun: false, default);
    var only = report.Items[0];
    Check("文件删除成功", only.Status == DeleteStatus.Deleted && !File.Exists(Path.Join(delRoot, "a.txt")));
    Check("删除前进了版本库（内容还在）",
        only.BackupPath is not null
        && File.Exists(only.BackupPath)
        && File.ReadAllText(only.BackupPath) == "hello fsync");

    var again = await deleter.ExecuteAsync("f1", ["a.txt"], dryRun: false, default);
    Check("重复删除报 Missing（幂等）", again.Items[0].Status == DeleteStatus.Missing);

    var nonEmpty = await deleter.ExecuteAsync("f1", ["keep"], dryRun: false, default);
    Check("非空目录不动（Deferred）",
        nonEmpty.Items[0].Status == DeleteStatus.Deferred && File.Exists(Path.Join(delRoot, "keep", "b.txt")));

    var emptyDir = await deleter.ExecuteAsync("f1", ["empty"], dryRun: false, default);
    Check("空目录直接删掉", emptyDir.Items[0].Status == DeleteStatus.Deleted && !Directory.Exists(Path.Join(delRoot, "empty")));

    var escape = await deleter.ExecuteAsync("f1", ["../escape.txt"], dryRun: false, default);
    Check("越界路径拒绝执行", escape.Items[0].Status == DeleteStatus.Failed);

    var dry = await deleter.ExecuteAsync("f1", ["dry.txt"], dryRun: true, default);
    Check("预演不动磁盘",
        dry.Items[0].Status == DeleteStatus.WouldDelete
        && File.Exists(Path.Join(delRoot, "dry.txt"))
        && dry.Items[0].BackupPath is null);

    var off = new DeleteExecutor(new DeleteOptions(delRoot, 1, VersionStrategy.Off));
    var noBackup = await off.ExecuteAsync("f1", ["dry.txt"], dryRun: false, default);
    Check("关掉版本库仍能删，但没有副本",
        noBackup.Items[0].Status == DeleteStatus.Deleted && noBackup.Items[0].BackupPath is null);
}
catch (Exception ex)
{
    failures++;
    checks++;
    Console.WriteLine($"  FAIL  删除执行用例异常：{ex.GetType().Name} {ex.Message}");
}
finally
{
    try
    {
        Directory.Delete(delRoot, recursive: true);
    }
    catch (IOException)
    {
        // 句柄释放延迟。
    }
}

Console.WriteLine();
Console.WriteLine("== 快照块表批构建（冷启动） ==");
// 判据不是"块表算出来了"，而是四件决定冷启动量级的事：
//   1. 一批 200 个文件**只提交一次**（逐文件提交是 5 万次 BEGIN IMMEDIATE）；
//   2. 热跑一条都不建、一次都不提交（缓存真的生效）；
//   3. 读不到的文件**不落库**（把临时占用写成"空文件"会让对端白传一轮）；
//   4. 进度必须报到底（首次 --serve 不该看起来像卡死）。
var snapDbDir = Path.Join(Path.GetTempPath(), "fsync-snapdb-" + Guid.NewGuid().ToString("N"));
var snapRoot = Path.Join(Path.GetTempPath(), "fsync-snap-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(snapDbDir);
Directory.CreateDirectory(Path.Join(snapRoot, "sub"));

try
{
    // > 200 × 2 个文件 → 至少三批，才能证明"批"是真的存在，而不是碰巧一次装得下。
    const int Files = 450;
    for (var i = 0; i < Files; i++)
    {
        await File.WriteAllTextAsync(Path.Join(snapRoot, $"f{i:D3}.txt"), $"chunk-{i}");
    }

    await File.WriteAllTextAsync(Path.Join(snapRoot, "empty.bin"), string.Empty);
    await File.WriteAllTextAsync(Path.Join(snapRoot, "sub", "nested.txt"), "nested");

    using (var store = IndexStore.Open(Path.Join(snapDbDir, "index.db")))
    {
        store.Migrate();
        var folder = await new FolderStore(store).UpsertAsync("f-snap", "快照", snapRoot, 0, 0, default);
        var writer = new EntryBatchWriter(store, folder.Id);
        var ingestor = new ScanIngestor(store, writer, folder.RootEntryId, device: 7);
        await new FullScanner().ScanAsync(snapRoot, ingestor, default);
        await writer.FlushAsync(default);

        var provider = new BlockMapProvider(store);

        var coldReports = new List<SnapshotProgress>();
        var commitsBefore = store.BlockTableCommits;
        var cold = await IndexSnapshot.BuildAsync(
            store, folder, provider, default, includeTombstones: true, progress: new CollectingProgress(coldReports));
        var coldCommits = store.BlockTableCommits - commitsBefore;

        var live = cold.Files.Where(f => !f.Row.Deleted).ToList();
        var withBytes = live.Where(f => f.Row.Size > 0).ToList();
        var empty = live.Where(f => f.Row.Size == 0).ToList();

        Check("冷启动：每个活文件都拿到块表（没有 Missing/Locked）",
            live.Count > 0 && live.All(f => !f.Map.IsMissing && !f.Map.IsLocked));
        Check("冷启动：有内容的文件都切出了块",
            withBytes.Count == live.Count - empty.Count && withBytes.All(f => f.Map.Blocks.Count > 0));
        Check("冷启动：空文件是空块表而不是 Missing（否则每轮都重算）",
            empty.Count == 1 && empty[0].Map.IsEmpty && !empty[0].Map.IsMissing);

        var expectedCommits = (live.Count + 199) / 200;
        Check($"冷启动：提交 {coldCommits} 次 = ceil({live.Count}/200)，不是逐文件提交",
            coldCommits == expectedCommits && coldCommits > 1);

        Check("进度：报了不止一次", coldReports.Count > 1);
        Check("进度：最后一条覆盖全部文件且全部构建",
            coldReports[^1].FilesDone == cold.Files.Count
            && coldReports[^1].Built == live.Count
            && coldReports[^1].Cached == 0
            && coldReports[^1].Unreadable == 0);

        // ---- 热跑：同一个库再走一遍 ----
        var warmReports = new List<SnapshotProgress>();
        commitsBefore = store.BlockTableCommits;
        var warm = await IndexSnapshot.BuildAsync(
            store, folder, provider, default, includeTombstones: true, progress: new CollectingProgress(warmReports));
        Check("热启动：0 构建 / 全部命中缓存",
            warmReports[^1].Built == 0 && warmReports[^1].Cached == live.Count);
        Check("热启动：0 提交（块表没有被重写）", store.BlockTableCommits - commitsBefore == 0);
        Check("热启动：块表内容与冷启动一致",
            warm.TryGetFile("f000.txt", out var warmFile)
            && cold.TryGetFile("f000.txt", out var coldFile)
            && warmFile.Map.Blocks.Count == coldFile.Map.Blocks.Count
            && warmFile.Map.Blocks[0].Hash == coldFile.Map.Blocks[0].Hash);

        // ---- 读不到的文件：不落库、计入不可读、不影响别人 ----
        // 造"块表还没有、文件也没了"：删文件 + 把版本位清 0（模拟从未建过块表）。
        File.Delete(Path.Join(snapRoot, "f002.txt"));
        using (var reset = store.Connection.CreateCommand())
        {
            reset.CommandText = "UPDATE entry SET block_size = 0 WHERE name = 'f002.txt'";
            reset.ExecuteNonQuery();
        }

        var goneReports = new List<SnapshotProgress>();
        var gone = await IndexSnapshot.BuildAsync(
            store, folder, provider, default, includeTombstones: true, progress: new CollectingProgress(goneReports));
        Check("磁盘上没有了 → Missing", gone.TryGetFile("f002.txt", out var goneFile) && goneFile.Map.IsMissing);
        Check("Missing 不落库（版本位仍是 0）",
            gone.TryGetFile("f002.txt", out var goneRow) && (await store.GetById(goneRow.Row.Id, default))!.BlockSize == 0);
        Check("进度把不可读单独计数", goneReports[^1].Unreadable == 1);
        Check("一个文件读不到不影响其余命中", goneReports[^1].Cached == live.Count - 1);

        // ---- 被独占：这条链以前整段是空的 ----
        // `file_failure` 没有生产写入点、`stale` 没有任何读取方、`StaleMarker` 没有调用者 ——
        // 于是"文件读不到"在库里与"文件本来就没内容"长得一模一样。这一组断言钉住三件事：
        // 记一行失败、把条目置 stale、以及**可读之后 stale 要能被清掉**（否则它又变成只涨不落的账）。
        var failureStore = new FailureStore(store);
        using (var reset = store.Connection.CreateCommand())
        {
            reset.CommandText = "UPDATE entry SET block_size = 0 WHERE name = 'f004.txt'";
            reset.ExecuteNonQuery();
        }

        using (var hold = new FileStream(
            Path.Join(snapRoot, "f004.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var lockReports = new List<SnapshotProgress>();
            var locked = await IndexSnapshot.BuildAsync(
                store, folder, provider, default, includeTombstones: true,
                progress: new CollectingProgress(lockReports), failures: failureStore);

            Check("被独占 → Locked（不是 Missing，也不是空块表）",
                locked.TryGetFile("f004.txt", out var lockedFile) && lockedFile.Map.IsLocked);

            var rows = await failureStore.ListAsync(folder.Id, null, 20, default);
            Check("被独占 → 落一行 SharingViolation",
                rows.Count(r => r.RelPath == "f004.txt" && r.Code == ErrorCode.SharingViolation) == 1);
            Check("被独占 → 条目置 stale=1", await store.CountStaleAsync(folder.Id, default) == 1);

            // 仍然不落库：块表是"读到了才有"的东西，读不到就不能覆盖成空表。
            var lockedRow = (await store.GetByParentName(folder.RootEntryId, "f004.txt".AsSpan(), default))!;
            Check("被独占 → 块表不落库（版本位仍为 0）", lockedRow.BlockSize == 0);
        }

        // 释放后重跑：块表重建成功，同一次提交里把 stale 清掉（不是等下一次 repair）。
        var healed = await IndexSnapshot.BuildAsync(
            store, folder, provider, default, includeTombstones: true, failures: failureStore);
        Check("可读之后重建块表", healed.TryGetFile("f004.txt", out var healedFile) && !healedFile.Map.IsLocked);
        Check("块表重建成功 → stale 自动清零", await store.CountStaleAsync(folder.Id, default) == 0);
        Check("失败记录不因自愈而消失（要人确认才算回归）",
            (await failureStore.ListAsync(folder.Id, null, 20, default))
                .Count(r => r.RelPath == "f004.txt") == 1);

        // ---- 墓碑：出现在快照里，但不取块表、也不算不可读 ----
        var doomed = await store.GetByParentName(folder.RootEntryId, "f003.txt".AsSpan(), default);
        await store.MarkDeletedAsync(
            doomed!.Id, FileVersion.Encode(new FileVersion(VersionVector.Empty.Increment(9), 0)), default);

        var tombReports = new List<SnapshotProgress>();
        var tombSnapshot = await IndexSnapshot.BuildAsync(
            store, folder, provider, default, includeTombstones: true, progress: new CollectingProgress(tombReports));
        Check("墓碑在快照里但块表为空",
            tombSnapshot.TryGetFile("f003.txt", out var tombFile) && tombFile.Row.Deleted && tombFile.Map.IsMissing);
        Check("墓碑不取块表（不读盘、不算不可读）", tombReports[^1].Unreadable == 1);
    }
}
catch (Exception ex)
{
    failures++;
    checks++;
    Console.WriteLine($"  FAIL  快照块构建用例异常：{ex.GetType().Name} {ex.Message}");
}
finally
{
    foreach (var dir in new[] { snapRoot, snapDbDir })
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // 句柄释放延迟。
        }
    }
}

// ── SyncPlan：谁最新、往哪发 ────────────────────────────────────────────────
// 这组断言的目的是让"界面说的方向"与"实际字节流向"锁在一起：
// 计划与传输共用 NeedCalculator 的判定，任何一边改动都会在这里红。
Console.WriteLine();
Console.WriteLine("SyncPlan（谁最新 / 发往哪台设备）");

var selfId = new DeviceId(0x11, 0, 0, 0);
var peerId = new DeviceId(0x22, 0, 0, 0);
const string peerLabel = "客厅 NAS";

LocalEntry Local(FileVersion version, bool deleted = false) => new(version, deleted, false, []);
FileEntry Remote(string path, FileVersion version, bool deleted = false) => new(path, version, deleted, false, []);

var selfOnce = VersionVector.Empty.Increment(selfId.Short);
var selfTwice = selfOnce.Increment(selfId.Short);
var peerOnce = VersionVector.Empty.Increment(peerId.Short);

Dictionary<string, LocalEntry> Mine(params (string Path, LocalEntry Entry)[] items)
{
    var map = new Dictionary<string, LocalEntry>(StringComparer.Ordinal);
    foreach (var (path, entry) in items)
    {
        map[path] = entry;
    }

    return map;
}

SyncPlanView Plan(Dictionary<string, LocalEntry> local, FileEntry[] remote, AuthorityPolicy policy) =>
    SyncPlanner.Build("f1", LocalIndexView.FromEntries(local), remote, policy, selfId, peerId, peerLabel);

// 1. 只有本地有：要发出去，且方向指向对端。
var localOnly = Plan(Mine(("a.txt", Local(V(selfOnce)))), [], AuthorityPolicy.Peer);
Check("本地独有 → 推给对端",
    localOnly.Rows.Count == 1
    && localOnly.Rows[0].Action == PlanAction.Push
    && localOnly.Rows[0].Relation == PlanRelation.LocalOnly
    && localOnly.Rows[0].DirectionText.Contains('→'));

// 2. 只有远端有：要取回来。
var remoteOnly = Plan([], [Remote("b.txt", V(peerOnce))], AuthorityPolicy.Peer);
Check("远端独有 → 取回本地",
    remoteOnly.Rows.Count == 1
    && remoteOnly.Rows[0].Action == PlanAction.Pull
    && remoteOnly.Rows[0].Relation == PlanRelation.RemoteOnly
    && remoteOnly.Rows[0].DirectionText.Contains('←'));

// 3. 因果：本地版本严格更新。
var newer = Plan(Mine(("c.txt", Local(V(selfTwice)))), [Remote("c.txt", V(selfOnce))], AuthorityPolicy.Peer);
Check("因果上本地更新 → 推",
    newer.Rows[0].Relation == PlanRelation.LocalNewer && newer.Rows[0].Action == PlanAction.Push);

// 4. 因果：远端版本严格更新。
var older = Plan(Mine(("d.txt", Local(V(selfOnce)))), [Remote("d.txt", V(selfTwice))], AuthorityPolicy.Peer);
Check("因果上远端更新 → 拉",
    older.Rows[0].Relation == PlanRelation.RemoteNewer && older.Rows[0].Action == PlanAction.Pull);

// 5. 并发且无主：双保留，谁都不赢。
var peerPolicy = AuthorityPolicy.Peer;
var concurrent = Plan(Mine(("e.txt", Local(V(selfOnce)))), [Remote("e.txt", V(peerOnce))], peerPolicy);
Check("并发 + peer → 冲突双保留",
    concurrent.Rows[0].Relation == PlanRelation.Concurrent
    && concurrent.Rows[0].Action == PlanAction.Conflict
    && concurrent.Rows[0].Winner == PlanWinner.Both);

// 6. 并发 + 主端是本机：本地保留原名。
var selfIsPrimary = new AuthorityPolicy(AuthorityMode.Primary, selfId);
var concurrentSelf = Plan(Mine(("f.txt", Local(V(selfOnce)))), [Remote("f.txt", V(peerOnce))], selfIsPrimary);
Check("并发 + 主端是本机 → 本地保留原名",
    concurrentSelf.Rows[0].Action == PlanAction.Conflict
    && concurrentSelf.Rows[0].Winner == PlanWinner.Local);

// 7. 并发 + 主端是对端：对端保留原名。
var peerIsPrimary = new AuthorityPolicy(AuthorityMode.Primary, peerId);
var concurrentPeer = Plan(Mine(("g.txt", Local(V(selfOnce)))), [Remote("g.txt", V(peerOnce))], peerIsPrimary);
Check("并发 + 主端是对端 → 对端保留原名",
    concurrentPeer.Rows[0].Action == PlanAction.Conflict
    && concurrentPeer.Rows[0].Winner == PlanWinner.Remote);

// 8. **主端不覆盖因果**：这条是本项目最容易被"优化"掉的一条。
//    本机是主端，但远端版本因果更新 —— 必须仍然拉取，否则从端离线期间的修改被静默丢弃。
var causalWins = Plan(Mine(("h.txt", Local(V(selfOnce)))), [Remote("h.txt", V(selfTwice))], selfIsPrimary);
Check("主端不覆盖因果：远端更新时仍拉取",
    causalWins.Rows[0].Action == PlanAction.Pull && causalWins.Rows[0].Winner == PlanWinner.Remote);

// 9. 墓碑方向：远端删了且本地没改 → 删本地；本地删了且远端没改 → 删远端。
var remoteTomb = Plan(Mine(("i.txt", Local(V(selfOnce)))), [Remote("i.txt", V(selfOnce), deleted: true)], AuthorityPolicy.Peer);
Check("远端墓碑 → 删本地",
    remoteTomb.Rows[0].Action == PlanAction.DeleteLocal && remoteTomb.Rows[0].Relation == PlanRelation.RemoteDeleted);

var localTomb = Plan(Mine(("j.txt", Local(V(selfOnce), deleted: true))), [Remote("j.txt", V(selfOnce))], AuthorityPolicy.Peer);
Check("本地墓碑 → 把删除推出去",
    localTomb.Rows[0].Action == PlanAction.DeleteRemote && localTomb.Rows[0].Relation == PlanRelation.LocalDeleted);

// 9b. 方向列只说"往哪边走"：动作列已经写明删本地/双保留，
//     方向再带"（删除）""（双保留）"就会被 120px 的方向列截成"（双保…"（截图里踩过）。
Check("方向文本不带括号后缀",
    concurrent.Rows[0].DirectionText.Contains('⇄')
    && remoteTomb.Rows[0].DirectionText.Contains('←')
    && localTomb.Rows[0].DirectionText.Contains('→')
    && concurrent.Rows[0].DirectionText.IndexOf('（') < 0
    && remoteTomb.Rows[0].DirectionText.IndexOf('（') < 0
    && localTomb.Rows[0].DirectionText.IndexOf('（') < 0);

// 10. 版本相同：不产生任何动作。
var identical = Plan(Mine(("k.txt", Local(V(selfOnce)))), [Remote("k.txt", V(selfOnce))], AuthorityPolicy.Peer);
Check("版本相同 → 无动作",
    identical.Rows[0].Action == PlanAction.None && identical.Rows[0].Relation == PlanRelation.Same);

// 11. 统计与排序：冲突排最前，且三个计数各自正确。
var mixed = Plan(
    Mine(("1.txt", Local(V(selfOnce))), ("2.txt", Local(V(selfTwice)))),
    [Remote("1.txt", V(peerOnce)), Remote("3.txt", V(peerOnce))],
    AuthorityPolicy.Peer);
Check("统计：冲突 1 / 推 1 / 拉 1",
    mixed.Conflicts == 1 && mixed.Pushes == 1 && mixed.Pulls == 1);
Check("排序：冲突排在最前", mixed.Rows[0].Action == PlanAction.Conflict);

Console.WriteLine(failures == 0 ? $"全部通过：{checks} 项检查" : $"失败 {failures} / {checks} 项");
return failures == 0 ? 0 : 1;

internal sealed class CollectingProgress(List<SnapshotProgress> sink) : IProgress<SnapshotProgress>
{
    public void Report(SnapshotProgress value) => sink.Add(value);
}

/// <summary>内存块源：用委托决定某一块给什么字节，null 表示 Unavailable。</summary>
internal sealed class FakeBlockSource(DeviceId device, Func<int, byte[]?> read) : IBlockSource
{
    public DeviceId Device { get; } = device;

    public ValueTask<BlockFetchResult> FetchAsync(
        string folderId,
        string path,
        int blockIndex,
        BlockHash expected,
        CancellationToken ct)
    {
        var data = read(blockIndex);
        if (data is null)
        {
            return ValueTask.FromResult(BlockFetchResult.Fail(BlockFetchStatus.Unavailable));
        }

        var actual = BlockHasher.Compute(data);
        if (actual != expected)
        {
            // 模拟"对端块表过期"：收到的字节与期望 hash 不符。
            return ValueTask.FromResult(BlockFetchResult.Fail(BlockFetchStatus.PeerError));
        }

        return ValueTask.FromResult(new BlockFetchResult(BlockFetchStatus.Ok, BlockPayload.Copy(data, actual), null));
    }
}
