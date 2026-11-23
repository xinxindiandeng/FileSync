using System.Diagnostics;
using FileSync.Core;
using FileSync.Scanner;

// 自检入口：失败即非零退出码，与 Core / Storage 的自检保持一致。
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
        Console.WriteLine($"  FAIL  {name}（抛了 {ex.GetType().Name}）");
        return;
    }

    failures++;
    Console.WriteLine($"  FAIL  {name}（没有抛异常）");
}

static bool CreateJunction(string link, string target)
{
    using var process = Process.Start(new ProcessStartInfo(
        "cmd.exe",
        $"/c mklink /J \"{link}\" \"{target}\"")
    {
        CreateNoWindow = true,
        UseShellExecute = false,
    });

    process!.WaitForExit();
    return process.ExitCode == 0;
}

static async Task<List<RawEntry>> CollectAsync(FullScanner scanner, string root, ScanOptions options)
{
    var entries = new List<RawEntry>();
    await foreach (var entry in scanner.EnumerateAsync(root, options, default))
    {
        entries.Add(entry);
    }

    return entries;
}

static async Task<ChangeEvent?> WaitForAsync(
    List<ChangeEvent> events,
    Func<ChangeEvent, bool> predicate,
    int timeoutMs = 4000)
{
    var deadline = Environment.TickCount64 + timeoutMs;
    while (Environment.TickCount64 < deadline)
    {
        lock (events)
        {
            foreach (var e in events)
            {
                if (predicate(e))
                {
                    return e;
                }
            }
        }

        await Task.Delay(25);
    }

    return null;
}

static List<ChangeEvent> Snapshot(List<ChangeEvent> events)
{
    lock (events)
    {
        return [.. events];
    }
}

static ChangeEvent Ev(
    ChangeKind kind,
    ulong fileId,
    string name,
    string? oldName = null,
    bool isDirectory = false) =>
    new(kind, fileId, 0, name, oldName, isDirectory);

static async Task<IReadOnlyList<ChangeEvent>?> TakeFirstBatchAsync(ChangeFeed feed, int timeoutMs = 2000)
{
    using var cts = new CancellationTokenSource(timeoutMs);
    try
    {
        await foreach (var batch in feed.DrainAsync(cts.Token))
        {
            return batch;
        }
    }
    catch (OperationCanceledException)
    {
    }

    return null;
}

// 造 V2/V3 原始记录：字段偏移与 Windows 定义一致，解析器按真实布局验证。
static byte[] BuildUsnV2(ulong fileId, ulong parentId, uint reason, string name, bool directory)
{
    var nameBytes = System.Text.Encoding.Unicode.GetBytes(name);
    var buffer = new byte[60 + nameBytes.Length];
    BitConverter.TryWriteBytes(buffer.AsSpan(0), (uint)buffer.Length);
    BitConverter.TryWriteBytes(buffer.AsSpan(4), (ushort)2);
    BitConverter.TryWriteBytes(buffer.AsSpan(8), fileId);
    BitConverter.TryWriteBytes(buffer.AsSpan(16), parentId);
    BitConverter.TryWriteBytes(buffer.AsSpan(40), reason);
    BitConverter.TryWriteBytes(buffer.AsSpan(52), directory ? 0x10u : 0x80u);
    BitConverter.TryWriteBytes(buffer.AsSpan(56), (ushort)nameBytes.Length);
    BitConverter.TryWriteBytes(buffer.AsSpan(58), (ushort)60);
    nameBytes.CopyTo(buffer, 60);
    return buffer;
}

static byte[] BuildUsnV3(ulong fileId, ulong parentId, uint reason, string name)
{
    var nameBytes = System.Text.Encoding.Unicode.GetBytes(name);
    var buffer = new byte[76 + nameBytes.Length];
    BitConverter.TryWriteBytes(buffer.AsSpan(0), (uint)buffer.Length);
    BitConverter.TryWriteBytes(buffer.AsSpan(4), (ushort)3);
    BitConverter.TryWriteBytes(buffer.AsSpan(8), fileId);
    BitConverter.TryWriteBytes(buffer.AsSpan(24), parentId);
    BitConverter.TryWriteBytes(buffer.AsSpan(56), reason);
    BitConverter.TryWriteBytes(buffer.AsSpan(68), 0x80u);
    BitConverter.TryWriteBytes(buffer.AsSpan(72), (ushort)nameBytes.Length);
    BitConverter.TryWriteBytes(buffer.AsSpan(74), (ushort)76);
    nameBytes.CopyTo(buffer, 76);
    return buffer;
}

var root = Path.Combine(Path.GetTempPath(), "fsync-scan-" + Guid.NewGuid().ToString("N"));
var link = Path.Combine(root, "link");
var junctionCreated = false;

try
{
    Directory.CreateDirectory(Path.Combine(root, "sub"));
    Directory.CreateDirectory(Path.Combine(root, ".fsync"));
    File.WriteAllBytes(Path.Combine(root, "a.txt"), new byte[5]);
    File.WriteAllBytes(Path.Combine(root, "sub", "b.bin"), new byte[100]);
    File.WriteAllBytes(Path.Combine(root, ".fsync", "state.db"), new byte[7]);

    var scanner = new FullScanner();

    Console.WriteLine("== 全量遍历 ==");
    var entries = await CollectAsync(scanner, root, ScanOptions.Default);
    var byPath = entries.ToDictionary(e => e.RelativePath, StringComparer.Ordinal);

    Check("文件与子目录都在",
        byPath.ContainsKey("a.txt") && byPath.ContainsKey("sub") && byPath.ContainsKey("sub/b.bin"));
    Check("相对路径统一用 '/'", entries.All(e => !e.RelativePath.Contains('\\')));
    Check(".fsync 目录整体跳过",
        entries.All(e => !e.RelativePath.StartsWith(".fsync", StringComparison.Ordinal)));
    Check("文件大小正确", byPath["a.txt"].Size == 5 && byPath["sub/b.bin"].Size == 100);
    Check("目录 size=0 且 IsDirectory", byPath["sub"].IsDirectory && byPath["sub"].Size == 0);
    Check("mtime 已填充", byPath["a.txt"].MtimeUtcTicks > 0);

    if (OperatingSystem.IsWindows())
    {
        Check("文件与目录都有 FileId",
            byPath["a.txt"].FileId != 0 && byPath["sub"].FileId != 0);
        Check("子项 ParentFileId 指向父目录",
            byPath["sub/b.bin"].ParentFileId == byPath["sub"].FileId);
        Check("顶层项共享根 FileId",
            byPath["a.txt"].ParentFileId == byPath["sub"].ParentFileId
            && byPath["a.txt"].ParentFileId != 0);
    }

    Console.WriteLine("== 内部目录忽略（.fsync* 前缀边界） ==");
    var internalRoot = Path.Combine(Path.GetTempPath(), "fsync-scan-internal-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(internalRoot, ".fsync-versions"));
    Directory.CreateDirectory(Path.Combine(internalRoot, ".fsync-trash"));
    Directory.CreateDirectory(Path.Combine(internalRoot, "sub", ".fsync-versions"));
    Directory.CreateDirectory(Path.Combine(internalRoot, ".fsync2"));
    File.WriteAllText(Path.Combine(internalRoot, ".fsync-versions", "f.txt"), "v");
    File.WriteAllText(Path.Combine(internalRoot, ".fsync-trash", "g.txt"), "t");
    File.WriteAllText(Path.Combine(internalRoot, "sub", ".fsync-versions", "h.txt"), "v");
    File.WriteAllText(Path.Combine(internalRoot, ".fsync2", "keep.txt"), "k");
    File.WriteAllText(Path.Combine(internalRoot, "ok.txt"), "o");

    try
    {
        var filtered = await CollectAsync(scanner, internalRoot, ScanOptions.Default);
        var paths = filtered.Select(e => e.RelativePath).ToList();

        // 版本库落在同步根里（`.fsync-versions/<folder>/...`）。扫描器若只认 `.fsync`，
        // 第一次"删除前备份"就会把版本库当业务内容推给所有设备 —— 这不是理论风险，是必然。
        Check("版本库目录被跳过", paths.All(p => !p.Contains(".fsync-versions", StringComparison.Ordinal)));
        Check("垃圾桶目录被跳过", paths.All(p => !p.Contains(".fsync-trash", StringComparison.Ordinal)));
        Check("嵌套的内部目录也被跳过",
            !paths.Contains("sub/.fsync-versions") && !paths.Contains("sub/.fsync-versions/h.txt"));
        Check("前缀必须停在分隔符（.fsync2 是用户目录）",
            paths.Contains(".fsync2") && paths.Contains(".fsync2/keep.txt"));
        Check("普通文件仍在", paths.Contains("ok.txt"));
    }
    finally
    {
        try
        {
            Directory.Delete(internalRoot, recursive: true);
        }
        catch (IOException)
        {
            // 句柄释放延迟。
        }
    }

    junctionCreated = CreateJunction(link, Path.Combine(root, "sub"));
    Check("junction 创建成功（环境要求）", junctionCreated);

    if (junctionCreated)
    {
        var withLink = await CollectAsync(scanner, root, ScanOptions.Default);
        var linkEntry = withLink.Single(e => e.RelativePath == "link");
        Check("junction 标记 IsReparsePoint", linkEntry.IsReparsePoint);
        Check("默认不进入 junction", withLink.All(e => e.RelativePath != "link/b.bin"));

        var followed = await CollectAsync(scanner, root, new ScanOptions { FollowReparsePoints = true });
        Check("FollowReparsePoints 开关生效",
            followed.Any(e => e.RelativePath == "link/b.bin"));
    }

    Console.WriteLine("== ScanAsync 与 sink ==");
    var sink = new RecordingSink();
    var summary = await scanner.ScanAsync(root, sink, default);
    Check("ScanSummary 文件数正确", summary.Files == 2);
    Check("ScanSummary 目录数正确", summary.Directories == (junctionCreated ? 2 : 1));
    Check("末尾必定 Flush", sink.Flushes >= 1);
    Check("sink 收到的条目数与摘要一致",
        sink.Items.Count == summary.Files + summary.Directories);
    Check("sink 未收到 .fsync",
        sink.Items.All(e => !e.RelativePath.StartsWith(".fsync", StringComparison.Ordinal)));

    Console.WriteLine("== 估算与失败语义 ==");
    var estimate = await scanner.EstimateCountAsync(root, default);
    Check("Estimate 返回正数且不小于实际条目数",
        estimate > 0 && estimate >= entries.Count + (junctionCreated ? 1 : 0));
    Check("Estimate 缺失根 → -1",
        await scanner.EstimateCountAsync(Path.Combine(root, "missing"), default) == -1);

    var missingThrew = false;
    try
    {
        await foreach (var _ in scanner.EnumerateAsync(Path.Combine(root, "missing"), ScanOptions.Default, default))
        {
        }
    }
    catch (DirectoryNotFoundException)
    {
        missingThrew = true;
    }

    Check("缺失根 → DirectoryNotFoundException", missingThrew);
}
finally
{
    if (junctionCreated && Directory.Exists(link))
    {
        Directory.Delete(link);
    }

    if (Directory.Exists(root))
    {
        Directory.Delete(root, recursive: true);
    }
}

Console.WriteLine("== USN 记录解析与映射 ==");
var v2 = BuildUsnV2(0x1122334455667788, 0x99, ChangeEvent.ReasonFileCreate, "a.txt", directory: false);
var parsedV2 = UsnReader.Parse(v2);
Check("V2 记录解析",
    parsedV2.Count == 1
    && parsedV2[0].FileId == 0x1122334455667788
    && parsedV2[0].ParentFileId == 0x99
    && parsedV2[0].Name == "a.txt"
    && !parsedV2[0].IsDirectory);

var v3 = BuildUsnV3(0xAABBCCDD, 0x1234, ChangeEvent.ReasonFileDelete, "dir");
var parsedV3 = UsnReader.Parse(v3);
Check("V3 记录解析（保留低 64 位 ID）",
    parsedV3.Count == 1 && parsedV3[0].FileId == 0xAABBCCDD && parsedV3[0].Name == "dir");

Check("V2/V3 混合流各解析一条", UsnReader.Parse([.. v2, .. v3]).Count == 2);
Check("长度越界即停止", UsnReader.Parse(v2.AsSpan(0, v2.Length - 4)).Count == 0);

var created = UsnReader.MapReason(
    new UsnRecordV3(1, 2, 3, ChangeEvent.ReasonFileCreate, "x", IsDirectory: true));
Check("MapReason 创建且保留目录标记", created.Kind == ChangeKind.Created && created.IsDirectory);
Check("MapReason 删除优先于创建",
    UsnReader.MapReason(new UsnRecordV3(
        1, 2, 3, ChangeEvent.ReasonFileDelete | ChangeEvent.ReasonFileCreate, "x", false)).Kind
    == ChangeKind.Deleted);
Check("MapReason 未知位 → MetadataOnly",
    UsnReader.MapReason(new UsnRecordV3(1, 2, 3, 0x80000000, "x", false)).Kind
    == ChangeKind.MetadataOnly);

Check("降级：JournalDeleted → 全量",
    UsnReader.DecideFallback(UsnStatus.JournalDeleted) == ScanFallback.FullReconcile);
Check("降级：AccessDenied → FSW",
    UsnReader.DecideFallback(UsnStatus.AccessDenied) == ScanFallback.Fsw);
Check("降级：Ok → None", UsnReader.DecideFallback(UsnStatus.Ok) == ScanFallback.None);

Console.WriteLine("== USN 断点 ==");
var checkpointDir = Path.Combine(Path.GetTempPath(), "fsync-usn-" + Guid.NewGuid().ToString("N"));
var checkpoint = Path.Combine(checkpointDir, "C.checkpoint");
try
{
    await UsnReader.WriteCheckpointAsync(checkpoint, 123456, default);
    Check("断点写入十进制", await File.ReadAllTextAsync(checkpoint) == "123456");
    await UsnReader.WriteCheckpointAsync(checkpoint, 999, default);
    Check("断点覆盖为最新值", await File.ReadAllTextAsync(checkpoint) == "999");
}
finally
{
    Directory.Delete(checkpointDir, recursive: true);
}

var blocker = checkpointDir + "-file";
File.WriteAllText(blocker, "x");
Throws<StorageException>(
    "断点写失败 → StorageException",
    () => UsnReader.WriteCheckpointAsync(Path.Combine(blocker, "x.checkpoint"), 1, default)
        .AsTask().GetAwaiter().GetResult());
File.Delete(blocker);

Console.WriteLine("== USN 会话 ==");
var opened = UsnReader.TryOpen('C', out var session, out var usnStatus);
Check("TryOpen 返回确定状态（不抛）",
    usnStatus is UsnStatus.Ok or UsnStatus.AccessDenied or UsnStatus.Unsupported
    or UsnStatus.IoError);

if (opened)
{
    using (session)
    {
        Check("Ok 时 journal id 非零", session.JournalId != 0);

        var reader = new UsnReader(session);
        var probe = await reader.ReadBatchAsync(0, TimeSpan.Zero, default);
        Check("读取返回 Ok 或 JournalDeleted（断点早于日志起点）",
            probe.Status is UsnStatus.Ok or UsnStatus.JournalDeleted);
    }
}
else
{
    Check("失败时给出降级建议", UsnReader.DecideFallback(usnStatus) != ScanFallback.None);
}

Console.WriteLine("== FSW 兜底 ==");
var fswRoot = Path.Combine(Path.GetTempPath(), "fsync-fsw-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fswRoot);
var events = new List<ChangeEvent>();
var errors = new List<Exception>();
var fsw = new FswWatcher();
var subscription = fsw.Start(
    fswRoot,
    e =>
    {
        lock (events)
        {
            events.Add(e);
        }
    },
    ex =>
    {
        lock (errors)
        {
            errors.Add(ex);
        }
    });

try
{
    File.WriteAllText(Path.Combine(fswRoot, "a.txt"), "x");
    var createdEvent = await WaitForAsync(events, e => e.Name == "a.txt" && e.Kind != ChangeKind.Deleted);
    Check("创建事件到达且路径为相对 '/' 形式",
        createdEvent is { Name: "a.txt" } && !createdEvent.Value.Name.Contains('\\'));

    File.AppendAllText(Path.Combine(fswRoot, "a.txt"), "y");
    var modified = await WaitForAsync(events, e => e.Name == "a.txt" && e.Kind == ChangeKind.Modified);
    Check("修改事件为 Modified", modified is not null);

    File.Move(Path.Combine(fswRoot, "a.txt"), Path.Combine(fswRoot, "b.txt"));
    var renamed = await WaitForAsync(events, e => e.Name == "b.txt" && e.Kind == ChangeKind.Renamed);
    Check("重命名带 OldName", renamed is { OldName: "a.txt" });

    File.Delete(Path.Combine(fswRoot, "b.txt"));
    var deleted = await WaitForAsync(events, e => e.Name == "b.txt" && e.Kind == ChangeKind.Deleted);
    Check("删除事件到达", deleted is not null);

    Directory.CreateDirectory(Path.Combine(fswRoot, ".fsync"));
    File.WriteAllText(Path.Combine(fswRoot, ".fsync", "junk"), "x");
    await Task.Delay(300);
    Check(".fsync 子树事件被忽略",
        Snapshot(events).All(e => !e.Name.StartsWith(".fsync", StringComparison.Ordinal)));

    fsw.Recover();
    File.WriteAllText(Path.Combine(fswRoot, "c.txt"), "z");
    Check("Recover 后仍能收到事件",
        await WaitForAsync(events, e => e.Name == "c.txt") is not null);

    subscription.Dispose();
    File.WriteAllText(Path.Combine(fswRoot, "d.txt"), "q");
    await Task.Delay(300);
    Check("Dispose 后不再投递", Snapshot(events).All(e => e.Name != "d.txt"));
    Check("整个过程没有 Error 事件", errors.Count == 0);

    Throws<DirectoryNotFoundException>(
        "Start 缺失根 → DirectoryNotFoundException",
        () => new FswWatcher().Start(Path.Combine(fswRoot, "missing"), _ => { }, _ => { }));
}
finally
{
    subscription.Dispose();
    fsw.Dispose();
    Directory.Delete(fswRoot, recursive: true);
}

Console.WriteLine("== FSW 根被删除 ==");
// 根消失时 FSW 自身会触发 Error；随后的自动 Recover 曾在线程池线程上抛
// DirectoryNotFoundException 直接崩进程——修复后必须安静保持分离。
var goneRoot = Path.Combine(Path.GetTempPath(), "fsync-scan-selftest-fsw-gone-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(goneRoot);
{
    var goneWatcher = new FswWatcher();
    var goneErrors = new List<Exception>();
    var goneSub = goneWatcher.Start(goneRoot, _ => { }, ex => { lock (goneErrors) goneErrors.Add(ex); });
    Directory.Delete(goneRoot, recursive: true);

    var goneDeadline = DateTime.UtcNow.AddSeconds(10);
    while (goneErrors.Count == 0 && DateTime.UtcNow < goneDeadline)
    {
        await Task.Delay(100);
    }

    Check("根被删 → onError 触发", goneErrors.Count > 0);
    await Task.Delay(500); // 留时间给线程池上的自动 Recover——它若抛异常，整个自检进程会死
    Check("Recover 对消失的根保持静默（进程存活到此）", true);
    goneSub.Dispose();
    goneWatcher.Dispose();
}

Console.WriteLine("== 去抖合并 ==");
var debounceClock = new TestClock();
var debouncer = new ChangeDebouncer(clock: debounceClock);

debouncer.Push(Ev(ChangeKind.Created, 7, "a"));
debouncer.Push(Ev(ChangeKind.Modified, 7, "a"));
debounceClock.Advance(TimeSpan.FromMilliseconds(600));
var due = debouncer.DrainDue();
Check("Created + Modified → Created", due.Count == 1 && due[0].Kind == ChangeKind.Created);

debouncer.Push(Ev(ChangeKind.Created, 8, "b"));
debouncer.Push(Ev(ChangeKind.Deleted, 8, "b"));
debounceClock.Advance(TimeSpan.FromMilliseconds(600));
Check("Created + Deleted → 丢弃", debouncer.DrainDue().Count == 0);

debouncer.Push(Ev(ChangeKind.Modified, 9, "c"));
debouncer.Push(Ev(ChangeKind.Deleted, 9, "c"));
debounceClock.Advance(TimeSpan.FromMilliseconds(600));
Check("Modified + Deleted → Deleted", debouncer.DrainDue() is [{ Kind: ChangeKind.Deleted }]);

debouncer.Push(Ev(ChangeKind.Renamed, 10, "new", "old"));
debouncer.Push(Ev(ChangeKind.Modified, 10, "new"));
debounceClock.Advance(TimeSpan.FromMilliseconds(600));
var renamedEvent = debouncer.DrainDue();
Check("Renamed + Modified → Renamed 且保留 OldName",
    renamedEvent.Count == 1
    && renamedEvent[0].Kind == ChangeKind.Renamed
    && renamedEvent[0].OldName == "old");

debouncer.Push(Ev(ChangeKind.Modified, 11, "d"));
debounceClock.Advance(TimeSpan.FromMilliseconds(400));
Check("窗口未到不产出", debouncer.DrainDue().Count == 0);
debouncer.Push(Ev(ChangeKind.Modified, 11, "d"));
debounceClock.Advance(TimeSpan.FromMilliseconds(400));
Check("重复修改重置窗口", debouncer.DrainDue().Count == 0);
debounceClock.Advance(TimeSpan.FromMilliseconds(200));
Check("窗口到期后产出", debouncer.DrainDue().Count == 1);

debouncer.Push(Ev(ChangeKind.Modified, 0, "x"));
debouncer.Push(Ev(ChangeKind.Modified, 0, "y"));
debounceClock.Advance(TimeSpan.FromMilliseconds(600));
Check("FileId=0（FSW）按路径区分", debouncer.DrainDue().Count == 2);

Console.WriteLine("== 投递与回声抑制 ==");
var feedClock = new TestClock();
var feed = new ChangeFeed(clock: feedClock);
feed.Suppress(new EchoFingerprint(42, "self"), TimeSpan.FromSeconds(2));
feed.Push(Ev(ChangeKind.Created, 42, "self"));
feed.Push(Ev(ChangeKind.Created, 43, "other"));
feedClock.Advance(TimeSpan.FromMilliseconds(600));
var delivered = await TakeFirstBatchAsync(feed);
Check("命中抑制指纹的事件被吞掉",
    delivered is { Count: 1 } && delivered[0].Name == "other");

feedClock.Advance(TimeSpan.FromSeconds(3));
feed.Push(Ev(ChangeKind.Created, 42, "self"));
feedClock.Advance(TimeSpan.FromMilliseconds(600));
var afterTtl = await TakeFirstBatchAsync(feed);
Check("TTL 过期后恢复投递",
    afterTtl is not null && afterTtl.Any(e => e.Name == "self"));

Console.WriteLine("== 批量上限 ==");
var bulkClock = new TestClock();
var bulkFeed = new ChangeFeed(clock: bulkClock);
for (var i = 0; i < 300; i++)
{
    bulkFeed.Push(Ev(ChangeKind.Modified, (ulong)(1000 + i), "f" + i));
}

bulkClock.Advance(TimeSpan.FromMilliseconds(600));
var firstBatch = await TakeFirstBatchAsync(bulkFeed);
var secondBatch = await TakeFirstBatchAsync(bulkFeed);
Check("单批不超过 256", firstBatch is { Count: ChangeFeed.BatchLimit });
Check("剩余条目下一批取出", secondBatch is { Count: 44 });

Console.WriteLine(failures == 0 ? $"\n全部通过：{checks} 项检查" : $"\n失败：{failures} / {checks}");
return failures == 0 ? 0 : 1;

internal sealed class RecordingSink : IEntrySink
{
    public List<RawEntry> Items { get; } = [];

    public int Flushes { get; private set; }

    public ValueTask AddAsync(RawEntry entry, CancellationToken ct)
    {
        Items.Add(entry);
        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken ct)
    {
        Flushes++;
        return ValueTask.CompletedTask;
    }
}

/// <summary>可拨动的时钟：去抖窗口 500 ms 不需要真的等。</summary>
internal sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
