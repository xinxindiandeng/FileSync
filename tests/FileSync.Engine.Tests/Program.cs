using FileSync.Core;
using FileSync.Engine;
using FileSync.Storage;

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

Check("本地墓碑 + 远端墓碑 → None",
    NeedCalculator.Calculate(new LocalEntry(V(v1), true, false, []), new FileEntry("a.txt", V(v1), true, false, [])).Kind == NeedKind.None);

Check("本地墓碑 + 远端未更新 → DeletePropagate（删除是意图，需传播）",
    NeedCalculator.Calculate(new LocalEntry(V(v1v2), true, false, []), new FileEntry("a.txt", V(v1), false, false, remoteBlocks)).Kind == NeedKind.DeletePropagate);

Check("本地墓碑 + 远端删除后又改过 → PushToPeer（事实优先于意图）",
    NeedCalculator.Calculate(new LocalEntry(V(v1), true, false, []), new FileEntry("a.txt", V(v1v2), false, false, remoteBlocks)).Kind == NeedKind.PushToPeer);

Check("本地墓碑 + 远端并发 → PushToPeer（删除不覆盖并发修改）",
    NeedCalculator.Calculate(new LocalEntry(V(v1), true, false, []), new FileEntry("a.txt", V(v2only), false, false, remoteBlocks)).Kind == NeedKind.PushToPeer);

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

    var writer = new EntryBatchWriter(store);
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

    var conflictId = await conflicts.RecordAsync("work", "报表.xlsx", "报表.sync-conflict-1.xlsx", 1_700_000_000_000, default);

    var status = new StatusReader(store, conflicts, failureStore);
    var folderStatus = await status.GetFolderStatusAsync("work", default);

    Check("M07：文件数只数未删除", folderStatus is { Files: 2 });
    Check("M07：字节数只累加活文件", folderStatus is { TotalBytes: 350 });
    Check("M07：待办数来自 journal", folderStatus is { Pending: 2 });
    Check("M07：冲突数来自 conflict 表", folderStatus is { Conflicts: 1 });
    Check("M07：最近活动时间来自最大 mtime",
        folderStatus is not null && folderStatus.LastActivity.Year >= 2024);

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

    var global = await status.GetGlobalStatusAsync(["work"], default);
    Check("M07：全局状态聚合文件夹", global is { Folders: 1, Files: 2, TotalBytes: 350 });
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

Console.WriteLine();
Console.WriteLine(failures == 0 ? $"全部通过：{checks} 项检查" : $"失败 {failures} / {checks} 项");
return failures == 0 ? 0 : 1;
