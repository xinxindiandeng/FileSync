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

    var conflictId = await conflicts.RecordAsync("work", "报表.xlsx", "报表.sync-conflict-1.xlsx", 1_700_000_000_000, default);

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

Console.WriteLine(failures == 0 ? $"全部通过：{checks} 项检查" : $"失败 {failures} / {checks} 项");
return failures == 0 ? 0 : 1;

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
