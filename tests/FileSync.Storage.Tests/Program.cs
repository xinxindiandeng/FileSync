using System.Diagnostics;
using FileSync.Core;
using FileSync.Core.Diagnostics;
using FileSync.Storage;
using Microsoft.Data.Sqlite;

// 自检入口：所有断言都在这里，失败即非零退出码。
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

// 确定性伪随机数据：xorshift，不依赖 Random，失败可复现。
static byte[] MakeData(int length, uint seed)
{
    var data = new byte[length];
    var state = seed == 0 ? 0x9E3779B9u : seed;
    for (var i = 0; i < data.Length; i++)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        data[i] = (byte)state;
    }

    return data;
}

// junction 不需要管理员权限，但要求 NTFS；创建失败时由调用方决定如何断言。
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

        // 必须先读走输出再等待，否则子进程可能因管道写满而卡住。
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

// 独立连接：用来验证 IndexStore 关闭后磁盘上的真实状态（WAL/版本号/表结构）。
static SqliteConnection OpenRaw(string path)
{
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Pooling = false,
    }.ToString());
    connection.Open();
    return connection;
}

static object? Scalar(SqliteConnection connection, string sql)
{
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return command.ExecuteScalar();
}

// 直接写 entry 表：M02 只读，用 SQL 造数据比等 M03 的批量写更早覆盖查询契约。
static void InsertEntry(
    SqliteConnection connection,
    SqliteTransaction transaction,
    long id,
    long parentId,
    string name,
    bool deleted,
    long seq,
    byte[]? fsFileId,
    byte[] version,
    string folderId = "",
    int type = EntryType.File)
{
    using var command = connection.CreateCommand();
    command.Transaction = transaction;

    // folder_id 与 type 是可选的：绝大多数用例只关心 (parent_id, name) 这棵树，
    // 但 `CountStaleAsync` 按 folder 过滤、目录条目要能被 ResolvePath 下探，
    // 这两件事都必须由测试自己如实写进库，不能靠"反正用不到"。
    command.CommandText = """
        INSERT INTO entry(id, parent_id, name, type, size, mtime_utc, fs_file_id, version, deleted, seq, block_size, folder_id)
        VALUES($id, $parent, $name, $type, 10, 0, $fid, $ver, $deleted, $seq, 3, $folder)
        """;
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$parent", parentId);
    command.Parameters.AddWithValue("$name", name);
    command.Parameters.AddWithValue("$type", type);
    command.Parameters.AddWithValue("$fid", (object?)fsFileId ?? DBNull.Value);
    command.Parameters.AddWithValue("$ver", version);
    command.Parameters.AddWithValue("$deleted", deleted ? 1 : 0);
    command.Parameters.AddWithValue("$seq", seq);
    command.Parameters.AddWithValue("$folder", folderId);
    command.ExecuteNonQuery();
}

static void InsertBlock(
    SqliteConnection connection,
    SqliteTransaction transaction,
    long entryId,
    int index,
    long offset,
    int length,
    byte[] hash)
{
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "INSERT INTO block(entry_id, idx, off, len, hash) VALUES($e, $i, $o, $l, $h)";
    command.Parameters.AddWithValue("$e", entryId);
    command.Parameters.AddWithValue("$i", index);
    command.Parameters.AddWithValue("$o", offset);
    command.Parameters.AddWithValue("$l", length);
    command.Parameters.AddWithValue("$h", hash);
    command.ExecuteNonQuery();
}

// 带 folder_id / type 的插入：墓碑用例要按文件夹统计，还要区分文件与目录。
static void InsertScoped(
    SqliteConnection connection,
    SqliteTransaction transaction,
    long id,
    long parentId,
    string name,
    int type,
    bool deleted,
    long seq,
    byte[] version,
    string folderId)
{
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        INSERT INTO entry(id, parent_id, name, type, size, mtime_utc, fs_file_id, version, deleted, seq, block_size, folder_id)
        VALUES($id, $parent, $name, $type, 10, 0, NULL, $ver, $deleted, $seq, 3, $folder)
        """;
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$parent", parentId);
    command.Parameters.AddWithValue("$name", name);
    command.Parameters.AddWithValue("$type", type);
    command.Parameters.AddWithValue("$ver", version);
    command.Parameters.AddWithValue("$deleted", deleted ? 1 : 0);
    command.Parameters.AddWithValue("$seq", seq);
    command.Parameters.AddWithValue("$folder", folderId);
    command.ExecuteNonQuery();
}

// M03 的输入行。version 用真实编码，避免"测试能过、真数据解不开"。
static EntryRow MakeEntry(long id, long parentId, string name, long seq = 0, bool deleted = false)
{
    var version = FileVersion.Encode(new FileVersion(VersionVector.Empty, 0));
    return new EntryRow(id, parentId, name, 0, 10, 0, null, version, deleted, seq == 0 ? id : seq, 3);
}

// 全部测试在一个临时目录里跑，退出时整体删除（失败也删，避免污染 %TEMP%）。
var root = Path.Join(Path.GetTempPath(), "fsync-storage-selftest-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);

try
{
    var tempDir = Path.Join(root, AtomicWriter.TempDirectoryName);
    Directory.CreateDirectory(tempDir);

    Console.WriteLine("== 分段写（乱序） ==");
    var partPath = Path.Join(tempDir, "1.0badc0de.part");
    using (var part = await PartWriter.OpenAsync(partPath, 10, default))
    {
        await part.WriteAtAsync(5, new byte[] { 5, 6, 7, 8, 9 }, 1, default);
        Check("只收到后半段时未完成", !part.IsComplete);

        await part.WriteAtAsync(0, new byte[] { 0, 1, 2, 3, 4 }, 0, default);
        Check("乱序收齐后完成", part.IsComplete);

        Throws<InvalidOperationException>(
            "越界写抛异常",
            () => part.WriteAtAsync(8, new byte[5], 2, default).GetAwaiter().GetResult());

        await part.WriteAtAsync(0, new byte[] { 9, 9, 9, 9, 9 }, 0, default);
        Check("重复写同一区间仍完成", part.IsComplete);
    }

    Check("乱序写内容落到正确偏移", File.ReadAllBytes(partPath).SequenceEqual(new byte[] { 9, 9, 9, 9, 9, 5, 6, 7, 8, 9 }));

    Console.WriteLine("== 提交分支 ==");
    var firstTemp = Path.Join(tempDir, "7.deadbeef.part");
    File.WriteAllBytes(firstTemp, [1, 2, 3]);
    var target = Path.Join(root, "target.bin");

    Check("首次提交（目标不存在）→ Committed",
        await AtomicWriter.CommitAsync(firstTemp, target, default) == CommitOutcome.Committed);
    Check("目标内容正确", File.ReadAllBytes(target).SequenceEqual(new byte[] { 1, 2, 3 }));
    Check("提交后临时文件消失", !File.Exists(firstTemp));

    var secondTemp = Path.Join(tempDir, "8.deadbeef.part");
    File.WriteAllBytes(secondTemp, [4, 5, 6, 7]);
    Check("已存在目标 → Replace → Committed",
        await AtomicWriter.CommitAsync(secondTemp, target, default) == CommitOutcome.Committed);
    Check("内容被替换", File.ReadAllBytes(target).SequenceEqual(new byte[] { 4, 5, 6, 7 }));
    Check("替换后临时文件消失", !File.Exists(secondTemp));

    var directoryTarget = Path.Join(root, "adir");
    Directory.CreateDirectory(directoryTarget);
    var thirdTemp = Path.Join(tempDir, "9.deadbeef.part");
    File.WriteAllBytes(thirdTemp, [1]);
    Check("目标是目录 → TargetIsDirectory",
        await AtomicWriter.CommitAsync(thirdTemp, directoryTarget, default) == CommitOutcome.TargetIsDirectory);
    Check("临时文件不存在 → Failed",
        await AtomicWriter.CommitAsync(Path.Join(tempDir, "missing.part"), Path.Join(root, "x.bin"), default)
        == CommitOutcome.Failed);

    Throws<OperationCanceledException>(
        "已取消 → 抛 OCE",
        () => AtomicWriter.CommitAsync(thirdTemp, target, new CancellationToken(canceled: true)).GetAwaiter().GetResult());

    Console.WriteLine("== 落盘不变量 ==");
    var okState = new CommitState(
        Path.Join(tempDir, "1.aaaaaaaa.part"), Path.Join(root, "ok.bin"), 10, 10, TempDurable: true, VersionAdvanced: true);
    AtomicWriter.AssertInvariants(okState);
    Check("合法状态不抛", true);
    Throws<InvalidOperationException>("长度不完整 → 抛", () => AtomicWriter.AssertInvariants(okState with { ActualSize = 9 }));
    Throws<InvalidOperationException>(
        "版本前进但数据未落盘 → 抛",
        () => AtomicWriter.AssertInvariants(okState with { TempDurable = false }));
    Throws<InvalidOperationException>(
        "跨卷 → 抛",
        () => AtomicWriter.AssertInvariants(okState with { DestinationPath = @"\\server\share\ok.bin" }));
    Throws<InvalidOperationException>(
        "空路径 → 抛",
        () => AtomicWriter.AssertInvariants(okState with { TempPath = "" }));

    Console.WriteLine("== 孤儿清理 ==");
    var sweepRoot = Path.Join(root, "sweep");
    var sweepTmp = Path.Join(sweepRoot, AtomicWriter.TempDirectoryName);
    Directory.CreateDirectory(sweepTmp);
    File.WriteAllBytes(Path.Join(sweepTmp, "11.aaaaaaaa.part"), [1]);
    File.WriteAllBytes(Path.Join(sweepTmp, "12.bbbbbbbb.part"), [1]);
    File.WriteAllBytes(Path.Join(sweepTmp, "junk.part"), [1]);
    File.WriteAllText(Path.Join(sweepTmp, "keep.txt"), "x");

    Check("清理返回删除数", AtomicWriter.SweepOrphans(sweepRoot, new HashSet<long> { 11 }) == 2);
    Check("活跃 entryId 的 .part 保留", File.Exists(Path.Join(sweepTmp, "11.aaaaaaaa.part")));
    Check("无记录的 .part 被删", !File.Exists(Path.Join(sweepTmp, "12.bbbbbbbb.part")));
    Check("非 .part 文件不动", File.Exists(Path.Join(sweepTmp, "keep.txt")));

    // 续传半成品（r- 前缀）：没有 journal 记录可对账，按年龄保留 —— 刚写的必须活着，
    // 否则"杀掉进程重启"等于每次都被清干净，P0-3 白做。
    var resumeKept = Path.Join(sweepTmp, AtomicWriter.ResumePrefix + "0123456789abcdef.part");
    var resumeStale = Path.Join(sweepTmp, AtomicWriter.ResumePrefix + "fedcba9876543210.part");
    File.WriteAllBytes(resumeKept, [1]);
    File.WriteAllBytes(resumeStale, [1]);
    File.SetLastWriteTimeUtc(resumeStale, DateTime.UtcNow - AtomicWriter.ResumeRetention - TimeSpan.FromHours(1));
    _ = AtomicWriter.SweepOrphans(sweepRoot, new HashSet<long> { 11 });
    Check("续传 .part 在保留期内不被清掉", File.Exists(resumeKept));
    Check("续传 .part 超过保留期才算垃圾", !File.Exists(resumeStale));
    Check("没有临时目录 → 0", AtomicWriter.SweepOrphans(Path.Join(root, "nothing"), new HashSet<long>()) == 0);

    Console.WriteLine("== 块映射 ==");
    var mapRoot = Path.Join(root, "maps");
    Directory.CreateDirectory(mapRoot);

    Check("文件不存在 → Missing",
        (await BlockMapBuilder.BuildAsync(Path.Join(mapRoot, "nope.bin"), default)).IsMissing);

    var emptyPath = Path.Join(mapRoot, "empty.bin");
    await File.WriteAllBytesAsync(emptyPath, []);
    var emptyMap = await BlockMapBuilder.BuildAsync(emptyPath, default);
    Check("空文件 → 空块表且版本 1", emptyMap.IsEmpty && emptyMap.Size == 0 && emptyMap.CdcVersion == 1);

    var smallData = MakeData(300 * 1024, 7);
    var smallPath = Path.Join(mapRoot, "small.bin");
    await File.WriteAllBytesAsync(smallPath, smallData);
    var smallMap = await BlockMapBuilder.BuildAsync(smallPath, default);
    Check("小文件整文件单块",
        smallMap.Blocks.Count == 1 && smallMap.Blocks[0].Offset == 0 && smallMap.Blocks[0].Size == smallData.Length);
    Check("小文件哈希等于 SHA-256", smallMap.Blocks[0].Hash == BlockHasher.Compute(smallData));
    Check("小文件 CDC 版本 1", smallMap.CdcVersion == 1 && smallMap.Size == smallData.Length);

    var bigData = MakeData(3 * 1024 * 1024, 11);
    var bigPath = Path.Join(mapRoot, "big.bin");
    await File.WriteAllBytesAsync(bigPath, bigData);
    var bigMap = await BlockMapBuilder.BuildAsync(bigPath, default);
    var bigParams = CdcParams.ForFileSize(bigData.Length);

    Check("3 MiB 切成多块", bigMap.Blocks.Count > 1);
    Check("3 MiB CDC 版本 2", bigMap.CdcVersion == 2);

    var contiguous = true;
    long covered = 0;
    foreach (var block in bigMap.Blocks)
    {
        if (block.Offset != covered || block.Size <= 0 || block.Size > bigParams.Max)
        {
            contiguous = false;
        }

        covered += block.Size;
    }

    Check("块首尾相接、长度不超 Max、总和等于文件大小", contiguous && covered == bigMap.Size);
    Check("非末尾块不小于 Min",
        bigMap.Blocks.Take(bigMap.Blocks.Count - 1).All(b => b.Size >= bigParams.Min));
    Check("每块哈希可复算",
        bigMap.Blocks.All(b => BlockHasher.Compute(bigData.AsSpan((int)b.Offset, b.Size)) == b.Hash));

    using (var exclusive = new FileStream(smallPath, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        Check("被独占打开 → Locked", (await BlockMapBuilder.BuildAsync(smallPath, default)).IsLocked);
    }

    using (var handle = File.OpenHandle(smallPath, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var fromHandle = await BlockMapBuilder.BuildFromHandleAsync(handle, smallData.Length, default);
        Check("句柄入口与路径入口一致",
            fromHandle.Blocks.Count == 1 && fromHandle.Blocks[0].Hash == smallMap.Blocks[0].Hash);
    }

    Throws<OperationCanceledException>(
        "已取消 → 抛 OCE",
        () => BlockMapBuilder.BuildAsync(smallPath, new CancellationToken(canceled: true)).GetAwaiter().GetResult());

    Console.WriteLine("== 路径实现化 ==");
    var probePath = Path.Join(root, "probe.txt");
    File.WriteAllText(probePath, "p");
    string canonicalRoot;
    using (var handle = File.OpenHandle(probePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
    {
        var finalPath = PathRealizer.GetFinalPath(handle);
        Check("GetFinalPath 去掉 \\\\?\\ 前缀且文件存在",
            !finalPath.StartsWith(@"\\?\") && File.Exists(finalPath));
        canonicalRoot = Path.GetDirectoryName(finalPath)!;
        Check("根内路径 → EnsureUnderRoot true", PathRealizer.EnsureUnderRoot(canonicalRoot, finalPath));
    }

    Check("普通路径无重解析点",
        !PathRealizer.HasReparsePointInChain(root, "probe.txt", out var offender) && offender.Length == 0);
    Check("不存在的段 → 无重解析点", !PathRealizer.HasReparsePointInChain(root, "nothere/deep.txt", out _));
    Check("非法相对路径 → 按风险拒绝", PathRealizer.HasReparsePointInChain(root, "a/../b", out _));

    // P0-2 的关键用例：字符串层会放行，只有句柄层能发现"根内的链接指向根外"。
    var linkRoot = Path.Join(Path.GetTempPath(), "fsync-link-root-" + Guid.NewGuid().ToString("N"));
    var linkTarget = Path.Join(Path.GetTempPath(), "fsync-link-target-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(linkRoot);
    Directory.CreateDirectory(linkTarget);
    File.WriteAllText(Path.Join(linkTarget, "secret.txt"), "outside");
    var junction = Path.Join(linkRoot, "jlink");
    try
    {
        var made = TryMakeJunction(junction, linkTarget);
        Check("junction 创建成功（P0-2 前置）", made);
        if (made)
        {
            const string rel = "jlink/secret.txt";
            Check("字符串层放行 junction 路径", PathGuard.Check(rel) == PathCheck.Ok);

            using var handle = File.OpenHandle(
                PathGuard.Join(linkRoot, rel), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var finalPath = PathRealizer.GetFinalPath(handle);
            Check("句柄层解析出根外目标", !PathRealizer.EnsureUnderRoot(linkRoot, finalPath));
            Check("重解析点链检查命中",
                PathRealizer.HasReparsePointInChain(linkRoot, rel, out var chainOffender)
                && chainOffender.EndsWith("jlink", StringComparison.OrdinalIgnoreCase));
        }
    }
    finally
    {
        // 先删 junction（只删链接，不动目标），再删两个目录，避免误删链接指向的内容。
        try
        {
            Directory.Delete(junction);
        }
        catch (DirectoryNotFoundException)
        {
        }

        Directory.Delete(linkRoot, recursive: true);
        Directory.Delete(linkTarget, recursive: true);
    }

    Console.WriteLine("== 版本库快照 ==");
    var versionFolder = Path.Join(root, "vfolder");
    Directory.CreateDirectory(Path.Join(versionFolder, "docs"));
    var source = Path.Join(versionFolder, "docs", "report.xlsx");
    File.WriteAllText(source, "v1");

    var clockNow = new DateTimeOffset(2026, 11, 22, 3, 15, 2, TimeSpan.Zero);
    var versioner = new Versioner(versionFolder, new FixedClock(clockNow));

    Check("策略关闭 → null",
        await versioner.SnapshotAsync(
            new VersionRequest("f1", "docs/report.xlsx", 0x7f3a1c02, VersionStrategy.Off), default) is null);
    Check("非法相对路径 → 空串",
        await versioner.SnapshotAsync(
            new VersionRequest("f1", "docs/../report.xlsx", 0x7f3a1c02, VersionStrategy.Staggered), default) == "");
    Check("源文件不存在 → null",
        await versioner.SnapshotAsync(
            new VersionRequest("f1", "docs/none.txt", 1, VersionStrategy.Staggered), default) is null);

    var snapshot = await versioner.SnapshotAsync(
        new VersionRequest("f1", "docs/report.xlsx", 0x7f3a1c02, VersionStrategy.Staggered), default);
    Check("快照返回存在的路径", !string.IsNullOrEmpty(snapshot) && File.Exists(snapshot));
    Check("快照在 .fsync-versions/<folder>/<路径> 下",
        snapshot!.StartsWith(versioner.VersionRoot) && snapshot.Contains(Path.Join("f1", "docs", "report.xlsx")));
    Check("文件名 = 时间戳 + 设备短 ID + 扩展名",
        Path.GetFileName(snapshot) == "20261122-031502Z-000000007f3a1c02.xlsx");
    Check("快照内容与原文件一致", File.ReadAllText(snapshot) == "v1");

    var duplicate = await versioner.SnapshotAsync(
        new VersionRequest("f1", "docs/report.xlsx", 0x7f3a1c02, VersionStrategy.Staggered), default);
    Check("同秒重名自动加序号", duplicate is not null && duplicate != snapshot && duplicate.Contains("-2."));

    Console.WriteLine("== 版本库列表 ==");
    File.WriteAllText(source, "v2");
    await versioner.SnapshotAsync(
        new VersionRequest("f1", "docs/report.xlsx", 0x7f3a1c02, VersionStrategy.Staggered, clockNow.AddHours(1)),
        default);

    var listed = await versioner.ListAsync("f1", "docs/report.xlsx", default);
    Check("列表包含全部版本", listed.Count == 3);
    Check("列表按时间倒序", listed[0].CreatedUtc == clockNow.AddHours(1));
    Check("列表解析出设备短 ID", listed[0].DeviceShort == 0x7f3a1c02);
    Check("不存在的文件 → 空列表",
        (await versioner.ListAsync("f1", "docs/none.txt", default)).Count == 0);

    Console.WriteLine("== 版本库修剪 ==");
    var now = new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
    TimeSpan[] offsets =
    [
        TimeSpan.Zero,
        TimeSpan.FromMinutes(-10),
        TimeSpan.FromMinutes(-20),
        TimeSpan.FromHours(-3),
        TimeSpan.FromDays(-2),
        TimeSpan.FromDays(-40),
        TimeSpan.FromDays(-100),
    ];

    var simpleRoot = Path.Join(root, "prune-simple");
    Directory.CreateDirectory(simpleRoot);
    var simpleSource = Path.Join(simpleRoot, "a.txt");
    File.WriteAllText(simpleSource, "x");
    var simple = new Versioner(simpleRoot, new FixedClock(now));
    foreach (var offset in offsets)
    {
        await simple.SnapshotAsync(
            new VersionRequest("f9", "a.txt", 1, new VersionStrategy(VersionStrategyKind.Simple), now + offset),
            default);
    }

    Check("simple 只删超出 N 的版本",
        await simple.PruneAsync("f9", new VersionStrategy(VersionStrategyKind.Simple, KeepRecent: 2), default)
        == offsets.Length - 2);
    Check("simple 修剪后剩 2 个", (await simple.ListAsync("f9", "a.txt", default)).Count == 2);

    var staggerRoot = Path.Join(root, "prune-stagger");
    Directory.CreateDirectory(staggerRoot);
    var staggerSource = Path.Join(staggerRoot, "a.txt");
    File.WriteAllText(staggerSource, "x");
    var stagger = new Versioner(staggerRoot, new FixedClock(now));
    foreach (var offset in offsets)
    {
        await stagger.SnapshotAsync(
            new VersionRequest("f9", "a.txt", 1, VersionStrategy.Staggered, now + offset), default);
    }

    // 同一小时槽只留最新：-10m/-20m 与 now 同槽 → 删 2；-3h、-2d、-40d 各自独立槽 → 留；-100d 超出 12 周 → 删。
    Check("staggered 按槽修剪", await stagger.PruneAsync("f9", VersionStrategy.Staggered, default) == 3);
    Check("staggered 修剪后剩 4 个", (await stagger.ListAsync("f9", "a.txt", default)).Count == 4);
    Check("Off 不修剪", await stagger.PruneAsync("f9", VersionStrategy.Off, default) == 0);
    Check("KeepAll 不修剪", await stagger.PruneAsync("f9", new VersionStrategy(VersionStrategyKind.KeepAll), default) == 0);

    Console.WriteLine("== 索引连接与迁移 ==");
    var dbPath = Path.Join(root, "index.db");
    using (var store = IndexStore.Open(dbPath))
    {
        store.Migrate();
        store.Migrate(); // 幂等：第二次是 no-op
        Check("Migrate 可重复执行", true);

        using var tx = store.BeginImmediate();
        var writeConnection = tx.Connection!;

        Check("journal_mode = wal", Scalar(writeConnection, "PRAGMA journal_mode") is "wal");
        Check("foreign_keys 已开启", Convert.ToInt64(Scalar(writeConnection, "PRAGMA foreign_keys")) == 1);

        using (var insert = writeConnection.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText =
                "INSERT INTO folder(id, label, local_path, type, block_policy, index_id) " +
                "VALUES ('f1', '测试', 'C:\\x', 0, 3, x'0000000000000001')";
            insert.ExecuteNonQuery();
        }

        tx.Rollback();
        Check("BEGIN IMMEDIATE 的事务可回滚", Convert.ToInt64(
            Scalar(writeConnection, "SELECT COUNT(*) FROM folder")) == 0);
    }

    // 写闸按库路径在进程内共享：Host 里每个组件各开一条连接，实例级闸等于没有。
    var gateFirst = IndexStore.Open(dbPath);
    var gateSecond = IndexStore.Open(dbPath);
    try
    {
        Check("同库两实例共享写闸", ReferenceEquals(gateFirst.WriteGate, gateSecond.WriteGate));
        Check("busy_timeout = 30s", Convert.ToInt64(Scalar(gateFirst.Connection, "PRAGMA busy_timeout")) == 30000);

        gateFirst.Dispose();
        var acquired = gateSecond.WriteGate.Wait(0);
        if (acquired)
        {
            gateSecond.WriteGate.Release();
        }

        Check("先关一个实例，共享闸仍可用", acquired);
    }
    finally
    {
        gateSecond.Dispose();
    }

    using (var raw = OpenRaw(dbPath))
    {
        Check("user_version = 当前版本",
            Convert.ToInt64(Scalar(raw, "PRAGMA user_version")) == Migrator.CurrentVersion);

        var tables = new HashSet<string>(StringComparer.Ordinal);
        var indexes = new HashSet<string>(StringComparer.Ordinal);
        using (var command = raw.CreateCommand())
        {
            command.CommandText = "SELECT type, name FROM sqlite_master WHERE name NOT LIKE 'sqlite_%'";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                (reader.GetString(0) == "table" ? tables : indexes).Add(reader.GetString(1));
            }
        }

        Check("V1 表齐全", new[]
        {
            "entry", "block", "folder", "peer_folder_state", "journal", "conflict",
        }.All(tables.Contains));

        // V7 删掉了 path_cache：新库是"先按 V1 建、再按 V7 删"，最终不该留下它。
        // 这条断言比"代码里没有 path_cache 字符串"强得多 —— 它检查的是**库**的状态，
        // 而 P1-5 的原始症状正是"表在、没人写"。
        Check("V7 之后 path_cache 不存在", !tables.Contains("path_cache"));
        Check("关键索引齐全", new[] { "ix_entry_seq", "ix_entry_fsid", "ix_entry_parent", "ix_block_hash8" }
            .All(indexes.Contains));
        Check("V2 增加 last_error 列", Convert.ToInt64(
            Scalar(raw, "SELECT COUNT(*) FROM pragma_table_info('journal') WHERE name = 'last_error'")) == 1);
    }

    var futureDb = Path.Join(root, "future.db");
    using (var raw = OpenRaw(futureDb))
    using (var command = raw.CreateCommand())
    {
        command.CommandText = "PRAGMA user_version = 999";
        command.ExecuteNonQuery();
    }

    using (var future = IndexStore.Open(futureDb))
    {
        Throws<StorageException>("库版本高于程序 → 拒绝启动", future.Migrate);
    }

    Throws<StorageException>(
        "目录不存在 → StorageException",
        () => IndexStore.Open(Path.Join(root, "no-such-dir", "x.db")));

    Console.WriteLine("== 索引查询 ==");
    var queryDb = Path.Join(root, "query.db");
    using (var store = IndexStore.Open(queryDb))
    {
        store.Migrate();
        var version = FileVersion.Encode(new FileVersion(VersionVector.Empty, 0));
        var fileId = new byte[16];
        fileId[0] = 7;

        using (var tx = store.BeginImmediate())
        {
            var connection = tx.Connection!;
            InsertEntry(connection, tx, 1, 0, "root", false, 1, null, version);
            InsertEntry(connection, tx, 2, 1, "a.txt", false, 2, fileId, version);
            InsertEntry(connection, tx, 3, 1, "b.txt", true, 3, null, version);
            InsertEntry(connection, tx, 4, 2, "a.txt", false, 4, null, version);
            tx.Commit();
        }

        var byName = await store.GetByParentName(1, "a.txt", default);
        Check("按父 + 名命中", byName is { Id: 2, ParentId: 1, Deleted: false });
        Check("同名不同父互不串", (await store.GetByParentName(2, "a.txt", default))?.Id == 4);
        Check("按父 + 名未命中 → null", await store.GetByParentName(1, "none.txt", default) is null);

        var byId = await store.GetById(3, default);
        Check("按 id 命中且 deleted 正确", byId is { Id: 3, Deleted: true });
        Check("按 id 未命中 → null", await store.GetById(999, default) is null);

        Check("按 FileId 命中", (await store.GetByFileId(fileId, default))?.Id == 2);
        Check("按 FileId 未命中 → null", await store.GetByFileId(new byte[16], default) is null);

        var delta = await store.GetDelta(1, 2, default);
        Check("delta 按 seq 升序且受 limit 限制",
            delta.Count == 2 && delta[0].Id == 2 && delta[1].Id == 3);
        Check("delta 从中间取到尾部",
            (await store.GetDelta(3, 10, default)).Select(r => r.Id).SequenceEqual(new long[] { 4 }));
        Check("delta limit 0 → 空", (await store.GetDelta(0, 0, default)).Count == 0);

        Check("子项默认排除删除",
            (await store.GetChildren(1, false, default)).Select(r => r.Id).SequenceEqual(new long[] { 2 }));
        Check("includeDeleted 返回全部", (await store.GetChildren(1, true, default)).Count == 2);

        var hashA = new byte[32];
        Array.Fill(hashA, (byte)0xAA);
        hashA[8] = 1;
        var hashB = (byte[])hashA.Clone();
        hashB[8] = 2;
        var hashC = new byte[32];
        Array.Fill(hashC, (byte)0xBB);

        using (var tx = store.BeginImmediate())
        {
            var connection = tx.Connection!;
            InsertBlock(connection, tx, 2, 0, 0, 5, hashA);
            InsertBlock(connection, tx, 2, 1, 5, 5, hashB);
            InsertBlock(connection, tx, 4, 0, 0, 7, hashC);
            tx.Commit();
        }

        var hits = await store.FindByHashPrefix(BlockHash.From(hashA).Prefix64, default);
        Check("前缀预筛命中同前缀两块", hits.Count == 2);
        Check("前缀结果带定位信息", hits.All(h => h.EntryId == 2) && hits.Any(h => h.Offset == 5 && h.Length == 5));
        Check("前缀结果保留完整 hash 供复核", hits.Any(h => h.Hash == BlockHash.From(hashB)));
        Check("前缀无命中 → 空列表",
            (await store.FindByHashPrefix(0x0102030405060708, default)).Count == 0);
    }

    Console.WriteLine("== 批量写入 ==");
    var batchDb = Path.Join(root, "batch.db");
    using (var store = IndexStore.Open(batchDb))
    {
        store.Migrate();
        var writer = new EntryBatchWriter(store);

        await writer.Add(MakeEntry(1, 0, "one"), default);
        Check("未满一批不落盘", await store.GetById(1, default) is null);
        Check("缓冲计数正确", writer.PendingCount == 1);

        await writer.FlushAsync(default);
        Check("Flush 后可见", (await store.GetById(1, default))?.Name == "one");
        Check("写入层分配 seq", (await store.GetById(1, default))?.Seq == 1);
        Check("Flush 后缓冲清空", writer.PendingCount == 0);

        await writer.Add(MakeEntry(1, 0, "one-updated"), default);
        await writer.FlushAsync(default);
        Check("同 id 再写是更新且 seq 前进",
            (await store.GetById(1, default))?.Name == "one-updated"
            && (await store.GetById(1, default))?.Seq == 2
            && (await store.GetDelta(0, 10, default)).Count == 1);

        await writer.Add(MakeEntry(1, 0, "one-meta"), advanceSeq: false, ct: default);
        await writer.FlushAsync(default);
        var meta = await store.GetById(1, default);
        Check("MetadataOnly 写行但不推进 seq", meta?.Name == "one-meta" && meta.Seq == 2);

        for (var i = 2; i <= 5001; i++)
        {
            await writer.Add(MakeEntry(i, 0, $"n{i}"), default);
        }

        Check("满 5000 条自动提交且缓冲清空",
            writer.PendingCount == 0 && (await store.GetDelta(0, 6000, default)).Count == 5001);

        using (var tx = store.BeginImmediate())
        {
            var connection = tx.Connection!;
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText =
                "INSERT INTO entry(id, parent_id, name, type, size, mtime_utc, version, deleted, seq, block_size) " +
                "VALUES(9001, 0, 'dup', 0, 1, 0, x'01', 0, 9001, 3)";
            command.ExecuteNonQuery();
            tx.Commit();
        }

        await writer.Add(MakeEntry(9002, 0, "dup"), default);
        Throws<StorageException>(
            "唯一约束冲突 → StorageException",
            () => writer.FlushAsync(default).AsTask().GetAwaiter().GetResult());
        Check("失败后缓冲保留", writer.PendingCount == 1);
        Check("失败事务已回滚", await store.GetById(9002, default) is null);

        // 清掉冲突行后原样重试：证明"缓冲保留可重试"不是一句注释。
        using (var tx = store.BeginImmediate())
        {
            var connection = tx.Connection!;
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "DELETE FROM entry WHERE id = 9001";
            command.ExecuteNonQuery();
            tx.Commit();
        }

        await writer.FlushAsync(default);
        Check("清理冲突后重试成功",
            (await store.GetById(9002, default))?.Name == "dup" && writer.PendingCount == 0);
    }

    Console.WriteLine("== Journal ==");
    var journalDb = Path.Join(root, "journal.db");
    using (var store = IndexStore.Open(journalDb))
    {
        store.Migrate();
        var journal = new JournalStore(store);

        var id1 = await journal.EnqueueAsync(
            new JournalItem(0, "f1", 10, JournalAction.Push, JournalState.Pending, 0, 0, new byte[] { 1, 2 }),
            default);
        var id2 = await journal.EnqueueAsync(
            new JournalItem(0, "f1", 11, JournalAction.Pull, JournalState.Pending, 0, 0, null),
            default);
        var futureId = await journal.EnqueueAsync(
            new JournalItem(0, "f1", 12, JournalAction.Delete, JournalState.Pending, 0,
                DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), null),
            default);

        Check("Enqueue 返回递增 id", id1 > 0 && id2 == id1 + 1 && futureId == id2 + 1);

        var claimed = await journal.ClaimAsync(10, default);
        Check("Claim 只取到期项", claimed.Count == 2 && claimed.All(i => i.State == JournalState.Inflight));
        Check("Claim 保留 payload",
            claimed[0].Id == id1 && claimed[0].Payload!.SequenceEqual(new byte[] { 1, 2 }));
        Check("Claim 是原子的（第二次为空）", (await journal.ClaimAsync(10, default)).Count == 0);
        Check("活跃条目 id 含 Pending 与 Inflight", (await journal.ActiveEntryIdsAsync(default)).SetEquals([10L, 11L, 12L]));

        await journal.SettleAsync(id1, JournalState.Done, null, null, default);
        Check("已结算 Done 的条目退出活跃集", !(await journal.ActiveEntryIdsAsync(default)).Contains(10));
        await journal.SettleAsync(id2, JournalState.Failed, "boom", TimeSpan.FromHours(1), default);
        Check("Done 与退避中的项都不领取", (await journal.ClaimAsync(10, default)).Count == 0);

        using (var raw = OpenRaw(journalDb))
        {
            Check("Failed 退回 Pending 且 attempts=1",
                Convert.ToInt64(Scalar(raw, $"SELECT attempts FROM journal WHERE id = {id2}")) == 1
                && Convert.ToInt64(Scalar(raw, $"SELECT state FROM journal WHERE id = {id2}")) == 0);
            Check("错误信息已持久化",
                Scalar(raw, $"SELECT last_error FROM journal WHERE id = {id2}") as string == "boom");
        }

        // 把退避时间拨到过去，继续制造失败；真实运行时是等 1 小时。
        using (var raw = OpenRaw(journalDb))
        using (var command = raw.CreateCommand())
        {
            command.CommandText = $"UPDATE journal SET not_before = 0 WHERE id = {id2}";
            command.ExecuteNonQuery();
        }

        // attempts 从 1 继续失败到 5：第 5 次结算应转死信。
        for (var attempt = 2; attempt <= 5; attempt++)
        {
            var again = await journal.ClaimAsync(10, default);
            Check($"第 {attempt} 次仍可领取", again.Count == 1 && again[0].Id == id2);
            await journal.SettleAsync(id2, JournalState.Failed, "boom", null, default);
        }

        Check("5 次后转死信且不可领取", (await journal.ClaimAsync(10, default)).Count == 0);

        using (var raw = OpenRaw(journalDb))
        {
            Check("死信状态 Failed 且 attempts=5",
                Convert.ToInt64(Scalar(raw, $"SELECT state FROM journal WHERE id = {id2}")) == 3
                && Convert.ToInt64(Scalar(raw, $"SELECT attempts FROM journal WHERE id = {id2}")) == 5);
        }

        using (var raw = OpenRaw(journalDb))
        using (var command = raw.CreateCommand())
        {
            command.CommandText = $"UPDATE journal SET not_before = 0 WHERE id = {futureId}";
            command.ExecuteNonQuery();
        }

        var due = await journal.ClaimAsync(10, default);
        Check("not_before 到期后可领取", due.Count == 1 && due[0].Id == futureId);
        await journal.SettleAsync(futureId, JournalState.Done, null, null, default);
        await journal.SettleAsync(999999, JournalState.Done, null, null, default);
        Check("Settle 不存在的 id 是 no-op", true);

        // 库级去重：崩溃恢复后重新安排 Scan 不应多出一行、多一次全盘扫描。
        var scanDup = new JournalItem(0, "scan-dup", null, JournalAction.Scan, JournalState.Pending, 0, 0, null);
        var dupA = await journal.EnqueueAsync(scanDup, default);
        var dupB = await journal.EnqueueAsync(scanDup, default);
        Check("重复入队复用同一 id", dupA > 0 && dupA == dupB);

        using (var raw = OpenRaw(journalDb))
        {
            Check("重复入队只留一行",
                Convert.ToInt64(Scalar(raw, "SELECT COUNT(*) FROM journal WHERE folder_id = 'scan-dup'")) == 1);
        }

        var dupClaimed = await journal.ClaimAsync(10, default);
        var dupC = await journal.EnqueueAsync(scanDup, default);
        Check("Inflight 期间重复入队仍复用", dupClaimed.Count == 1 && dupC == dupA);

        // 退避中又有新事件：复用同一行并把它**提前叫醒**（attempts 保留）。
        // 旧行为是另插一条 attempts=0 的行 —— 那会让退避与死信上限一起失效（审计 §67）。
        await journal.SettleAsync(dupA, JournalState.Pending, null, TimeSpan.FromHours(1), default);
        var dupDue = await journal.EnqueueAsync(scanDup, default);
        Check("退避未到期的旧项被复用（提前叫醒，attempts 不归零）", dupDue == dupA);

        using (var raw = OpenRaw(journalDb))
        {
            Check("退避项与新事件合并为一行（不再并存两行）",
                Convert.ToInt64(Scalar(raw, "SELECT COUNT(*) FROM journal WHERE folder_id = 'scan-dup'")) == 1);

            var notBefore = Convert.ToInt64(
                Scalar(raw, "SELECT not_before FROM journal WHERE folder_id = 'scan-dup'"));
            Check("复用后 not_before 已提前到现在（不是一小时后的退避点）",
                notBefore <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5_000);
        }
    }

    Console.WriteLine("== 文件异常与隔离 ==");
    var failureDb = Path.Join(root, "failure.db");
    using (var store = IndexStore.Open(failureDb))
    {
        store.Migrate();

        using (var raw = OpenRaw(failureDb))
        {
            Check("V3 增加 entry.stale/blocked", Convert.ToInt64(Scalar(raw,
                "SELECT COUNT(*) FROM pragma_table_info('entry') WHERE name IN ('stale','blocked')")) == 2);
            Check("file_failure 表存在", Convert.ToInt64(Scalar(raw,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='file_failure'")) == 1);
        }

        Check("拒绝访问 → AccessDenied",
            FileFailureClassifier.Classify(new UnauthorizedAccessException(), FailurePhase.Scan).Code
            == ErrorCode.AccessDenied);
        Check("共享冲突 → SharingViolation",
            FileFailureClassifier.Classify(
                new IOException("lock", unchecked((int)0x80070020)), FailurePhase.Hash).Code
            == ErrorCode.SharingViolation);
        Check("文件消失 → FileVanished",
            FileFailureClassifier.Classify(new FileNotFoundException(), FailurePhase.Fetch).Code
            == ErrorCode.FileVanished);
        Check("路径过长 → PathTooLong",
            FileFailureClassifier.Classify(new PathTooLongException(), FailurePhase.Commit).Code
            == ErrorCode.PathTooLong);
        Check("未知异常 → Unknown",
            FileFailureClassifier.Classify(new InvalidOperationException(), FailurePhase.Rename).Code
            == ErrorCode.Unknown);

        var failureStore = new FailureStore(store);
        var denied = new FileFailure("f1", "docs/a.txt", ErrorCode.AccessDenied, FailurePhase.Scan, 0, 42, "access denied");
        Check("首次记录返回 id", await failureStore.RecordAsync(denied, default) > 0);

        var list = await failureStore.ListAsync("f1", null, 10, default);
        Check("永久错误进 Quarantined 且 attempts=1",
            list.Count == 1 && list[0].State == FailureState.Quarantined && list[0].Attempts == 1);
        Check("永久错误不排下次重试", list[0].NextRetryUtc is null);
        Check("file_id/detail 已持久化", list[0].FileId == 42 && list[0].Detail == "access denied");

        await failureStore.RecordAsync(denied, default);
        list = await failureStore.ListAsync("f1", null, 10, default);
        Check("重复失败只增 attempts", list.Count == 1 && list[0].Attempts == 2);

        await failureStore.RecordAsync(
            new FileFailure("f1", "docs/b.txt", ErrorCode.SharingViolation, FailurePhase.Hash, 0), default);
        var pending = await failureStore.ListAsync("f1", FailureState.Pending, 10, default);
        Check("瞬时错误进 Pending 且有下次重试时间",
            pending.Count == 1 && pending[0].NextRetryUtc > 0);
        Check("按状态筛选生效",
            (await failureStore.ListAsync("f1", FailureState.Quarantined, 10, default)).Count == 1);

        await failureStore.RecordAsync(
            new FileFailure("f1", "docs/a.txt", ErrorCode.SharingViolation, FailurePhase.Hash, 0), default);
        Check("同路径不同码各占一行", (await failureStore.ListAsync("f1", null, 10, default)).Count == 3);

        Throws<ArgumentException>(
            "非法相对路径 → ArgumentException",
            () => failureStore.RecordAsync(
                new FileFailure("f1", "../x", ErrorCode.IoFailure, FailurePhase.Scan, 0), default));

        // 建一棵**真的**树：folder → docs/ → a.txt。
        // 以前这段是手工往 path_cache 插一行 "docs/a.txt" —— 测试替生产代码补上了那张表没有写入点的洞，
        // 于是 P1-5（"按路径操作恒更新 0 行"）在自检里一直是绿的。测试不该伪造生产不会产生的状态。
        var failFolder = await new FolderStore(store).UpsertAsync(
            "f1", "f1", Path.Join(root, "tree-f1"), type: 0, blockPolicy: 0, default);
        var entryVersion = FileVersion.Encode(new FileVersion(VersionVector.Empty, 0));

        using (var tx = store.BeginImmediate())
        {
            var connection = tx.Connection!;
            InsertEntry(connection, tx, 500, failFolder.RootEntryId, "docs", false, 1, null, entryVersion,
                failFolder.Id, EntryType.Directory);
            InsertEntry(connection, tx, 501, 500, "a.txt", false, 2, null, entryVersion, failFolder.Id);
            tx.Commit();
        }

        Check("ResolvePath 单层：docs 命中目录条目",
            (await store.ResolvePathAsync("f1", "docs", default))?.Id == 500);
        Check("ResolvePath 多层：docs/a.txt 命中文件条目",
            (await store.ResolvePathAsync("f1", "docs/a.txt", default))?.Id == 501);
        Check("ResolvePath 空路径 = 同步根本身",
            (await store.ResolvePathAsync("f1", string.Empty, default))?.Id == failFolder.RootEntryId);
        Check("ResolvePath 缺一段 → null",
            await store.ResolvePathAsync("f1", "docs/missing.txt", default) is null);
        Check("ResolvePath 中间段是文件 → null",
            await store.ResolvePathAsync("f1", "docs/a.txt/inner", default) is null);
        Check("ResolvePath 大小写严格：docs/A.TXT 不匹配",
            await store.ResolvePathAsync("f1", "docs/A.TXT", default) is null);
        Check("ResolvePath 拒绝 .. 段",
            await store.ResolvePathAsync("f1", "../etc/passwd", default) is null);
        Check("ResolvePath 未知文件夹 → null",
            await store.ResolvePathAsync("nope", "docs/a.txt", default) is null);

        // RecordUnreadable 是"记失败 + 置 stale"的合体：两次调用只涨 attempts，
        // 不能因为 upsert 又把 stale 写回 0，也不能造出第二行。
        Check("RecordUnreadable 返回行 id",
            await failureStore.RecordUnreadableAsync(
                new FileFailure("f1", "docs/a.txt", ErrorCode.SharingViolation, FailurePhase.Hash, 0),
                entryId: 501,
                default) > 0);
        using (var raw = OpenRaw(failureDb))
        {
            Check("RecordUnreadable 置 stale=1",
                Convert.ToInt64(Scalar(raw, "SELECT stale FROM entry WHERE id = 501")) == 1);
        }

        // 用"增量为 1"而不是"等于 2"：前面几段已经为同一路径记过别的失败，
        // 写死绝对值会让这条断言变成与上文强耦合的脆断言（改上文就红，且红得没有信息量）。
        var beforeRepeat = (await failureStore.ListAsync("f1", null, 10, default))
            .Single(r => r.RelPath == "docs/a.txt" && r.Code == ErrorCode.SharingViolation).Attempts;

        _ = await failureStore.RecordUnreadableAsync(
            new FileFailure("f1", "docs/a.txt", ErrorCode.SharingViolation, FailurePhase.Hash, 0),
            entryId: 501,
            default);

        var repeatRows = (await failureStore.ListAsync("f1", null, 10, default))
            .Where(r => r.RelPath == "docs/a.txt" && r.Code == ErrorCode.SharingViolation)
            .ToArray();
        Check("重复 RecordUnreadable 只涨 attempts 不增行",
            repeatRows.Length == 1 && repeatRows[0].Attempts == beforeRepeat + 1);
        Check("CountStale 数到这一条", await store.CountStaleAsync("f1", default) == 1);

        // Resolve 的前半段（删失败行）本来就能过，后半段（清 stale）以前恒更新 0 行。
        // 所以这里必须同时断言两件事，只测"删了 2 行"会漏掉真正的缺陷。
        Check("Resolve 删除该路径全部失败记录",
            await failureStore.ResolveAsync("f1", "docs/a.txt", default) == 2);
        Check("Resolve 幂等", await failureStore.ResolveAsync("f1", "docs/a.txt", default) == 0);
        using (var raw = OpenRaw(failureDb))
        {
            Check("Resolve 清 stale 与 blocked", Convert.ToInt64(
                Scalar(raw, "SELECT stale + blocked FROM entry WHERE id = 501")) == 0);
        }

        Check("Resolve 后 CountStale 归零", await store.CountStaleAsync("f1", default) == 0);
        Check("Resolve 不认识的路径不抛（只返回 0）",
            await failureStore.ResolveAsync("f1", "docs/never-existed.txt", default) == 0);

        await failureStore.RecordAsync(
            new FileFailure("f2", "old.txt", ErrorCode.AccessDenied, FailurePhase.Scan, 0), default);
        using (var raw = OpenRaw(failureDb))
        using (var command = raw.CreateCommand())
        {
            command.CommandText = "UPDATE file_failure SET state = 'Resolved', last_seen_utc = 1 WHERE folder_id = 'f2'";
            command.ExecuteNonQuery();
        }

        // 保留期按 last_seen 判，不再只看 Resolved：旧实现只清 Resolved，而这个状态在生产里
        // 没有任何写入点，于是清扫恒删 0 行、表单调增长（审计"失败表没有上限"）。
        Check("Sweep 清理过期行（不限状态）",
            await failureStore.SweepAsync(TimeSpan.FromHours(1), 1000, default) == 1);
        Check("保留期内的行不被清扫",
            (await failureStore.ListAsync("f1", null, 10, default)).Count == 1);

        // 条数上限：失败的文件永不重复时（下载目录、临时文件）时间规则删不掉任何行，
        // 只有这一条能挡住"只增不减"。5 条都落在保留期内，留最新 2 条、删掉更旧的 3 条。
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var i = 0; i < 5; i++)
        {
            // i 越大越新：确保"留最新"的判据有确定的顺序。
            await failureStore.RecordAsync(
                new FileFailure("f3", $"tmp/{i}.bin", ErrorCode.SharingViolation, FailurePhase.Scan, 0), default);
            using var raw = OpenRaw(failureDb);
            using var bump = raw.CreateCommand();
            bump.CommandText = "UPDATE file_failure SET last_seen_utc = $t WHERE rel_path = $p";
            bump.Parameters.AddWithValue("$t", nowMs - (10 - i));
            bump.Parameters.AddWithValue("$p", $"tmp/{i}.bin");
            bump.ExecuteNonQuery();
        }

        var capped = await failureStore.SweepAsync(TimeSpan.FromDays(30), 2, default);
        var kept = await failureStore.ListAsync("f3", null, 10, default);
        Check("Sweep 按文件夹留最新 N 条（实测值见 detail）",
            kept.Count == 2 && kept.All(r => r.RelPath is "tmp/4.bin" or "tmp/3.bin"),
            $"删除 {capped} 条，留下 {string.Join(",", kept.Select(r => r.RelPath))}");
    }
}
finally
{
    try
    {
        Directory.Delete(root, recursive: true);
    }
    catch (IOException)
    {
        // 临时目录清理失败不影响结论。
    }
}

Console.WriteLine("== 文件夹作用域（STOR-M11 / ADR-016）==");

// 这一段覆盖的四件事，算错任何一件都会直接显示成错数字（不是"不精确"）：
//   1. 批写器把作用域写进每一行，包括子目录里的行；
//   2. 两个文件夹里的同名文件各自成行，互不抢占；
//   3. 按文件夹统计只数自己的子树，全局 = 各文件夹之和；
//   4. 升级路径：V4 库没有这一列，迁移必须把行回填进各自的树，而不是永久留空。
{
    var scopeDir = Path.Join(Path.GetTempPath(), "fsync-scope-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(scopeDir);
    var scopeDb = Path.Join(scopeDir, "index.db");
    var packedVersion = FileVersion.Encode(new FileVersion(VersionVector.Empty.Increment(1), 1));

    long workFileId;
    long homeFileId;
    long workRootId;
    using (var store = IndexStore.Open(scopeDb))
    {
        store.Migrate();
        var folders = new FolderStore(store);
        var work = await folders.UpsertAsync("work", "工作", @"C:\work", 0, 0, default);
        var home = await folders.UpsertAsync("home", "家里", @"C:\home", 0, 0, default);
        workRootId = work.RootEntryId;

        Check("根条目的作用域 = 它所属的文件夹",
            Convert.ToInt64(Scalar(store.Connection, "SELECT COUNT(*) FROM entry WHERE folder_id = 'work' AND id = " + work.RootEntryId)) == 1);

        var workWriter = new EntryBatchWriter(store, work.Id);
        var homeWriter = new EntryBatchWriter(store, home.Id);

        // 显式给 id：根条目自己就占了两号（1、2），用 RootEntryId + n 推子行会撞到另一个文件夹的根，
        // 撞了之后 upsert 会把对方的行覆盖掉 —— 这不是作用域的错，是测试自己造错了数据。
        const long workFile = 1001;
        const long workSub = 1002;
        const long workNested = 1003;
        const long homeFile = 2001;

        // 两边都叫 a.txt —— 这正是"没有作用域就一定撞 UNIQUE(parent_id,name)"的场景。
        await workWriter.Add(new EntryRow(workFile, work.RootEntryId, "a.txt", 0, 100, 10, null, packedVersion, false, 0, 3), default);
        await workWriter.Add(new EntryRow(workSub, work.RootEntryId, "sub", 1, 0, 10, null, packedVersion, false, 0, 3), default);
        await workWriter.Add(new EntryRow(workNested, workSub, "b.txt", 0, 20, 10, null, packedVersion, false, 0, 3), default);
        await homeWriter.Add(new EntryRow(homeFile, home.RootEntryId, "a.txt", 0, 7, 10, null, packedVersion, false, 0, 3), default);
        await workWriter.FlushAsync(default);
        await homeWriter.FlushAsync(default);

        workFileId = workFile;
        homeFileId = homeFile;

        Check("两个文件夹的同名文件是两行", workFileId != homeFileId
            && Convert.ToInt64(Scalar(store.Connection, "SELECT COUNT(*) FROM entry WHERE name = 'a.txt'")) == 2);
        Check("子目录里的行也带作用域",
            Convert.ToInt64(Scalar(store.Connection, "SELECT COUNT(*) FROM entry WHERE folder_id = 'work'")) == 4);

        var workStats = await store.GetStatsAsync("work", default);
        var homeStats = await store.GetStatsAsync("home", default);
        var allStats = await store.GetStatsAsync(default);

        Check("按文件夹统计：work = 2 文件 / 120 字节", workStats is { Files: 2, TotalBytes: 120 });
        Check("按文件夹统计：home = 1 文件 / 7 字节", homeStats is { Files: 1, TotalBytes: 7 });
        Check("全局 = 各文件夹之和（未绑定行不计入）",
            allStats.Files == workStats.Files + homeStats.Files
            && allStats.TotalBytes == workStats.TotalBytes + homeStats.TotalBytes);

        // 未绑定作用域的写入不许抹掉已有归属（ON CONFLICT 的 CASE 分支）。
        var legacyWriter = new EntryBatchWriter(store);
        await legacyWriter.Add(new EntryRow(workFileId, work.RootEntryId, "a.txt", 0, 100, 10, null, packedVersion, false, 0, 3), default);
        await legacyWriter.FlushAsync(default);
        Check("未绑定写入不清空已有 folder_id",
            (string)Scalar(store.Connection, $"SELECT folder_id FROM entry WHERE id = {workFileId}")! == "work");

        var journal = new JournalStore(store);
        _ = await journal.EnqueueAsync(new JournalItem(0, "work", 1, JournalAction.Push, JournalState.Pending, 0, 0, null), default);
        _ = await journal.EnqueueAsync(new JournalItem(0, "home", 2, JournalAction.Pull, JournalState.Pending, 0, 0, null), default);
        _ = await journal.EnqueueAsync(new JournalItem(0, "home", 3, JournalAction.Push, JournalState.Pending, 0, 0, null), default);

        var conflicts = new ConflictStore(store);
        _ = await conflicts.RecordAsync(
            "home", "a.txt", "a.sync-conflict-1.txt", 1_700_000_000_000,
            new ConflictSideRow("device-a", 10, 1_700_000_000_000, null),
            new ConflictSideRow("device-b", 12, 1_700_000_000_500, null),
            default);

        Check("待办按文件夹计数", await store.CountPendingJournalAsync("work", default) == 1
            && await store.CountPendingJournalAsync("home", default) == 2
            && await store.CountPendingJournalAsync(default) == 3);
        Check("冲突按文件夹计数", await store.CountUnresolvedConflictsAsync("work", default) == 0
            && await store.CountUnresolvedConflictsAsync("home", default) == 1);

        // 证据字段随行存取：旧库没有这些列时是 0/空，新写入必须原样读回。
        var localHash = Enumerable.Repeat((byte)0x11, 32).ToArray();
        var remoteHash = Enumerable.Repeat((byte)0x22, 32).ToArray();
        var evidenceId = await conflicts.RecordAsync(
            "home", "b.txt", "b.sync-conflict-1.txt", 1_700_000_002_000,
            new ConflictSideRow("device-local", 20, 1_700_000_001_000, localHash),
            new ConflictSideRow("device-remote", 22, 1_700_000_002_000, remoteHash),
            default);
        var evidenceRow = await conflicts.GetAsync(evidenceId, default);
        Check("冲突证据字段原样读回",
            evidenceRow is not null
            && evidenceRow.Local.Device == "device-local"
            && evidenceRow.Local.Size == 20
            && evidenceRow.Local.MtimeUtc == 1_700_000_001_000
            && evidenceRow.Local.Hash is not null
            && evidenceRow.Local.Hash.AsSpan().SequenceEqual(localHash)
            && evidenceRow.Remote.Device == "device-remote"
            && evidenceRow.Remote.Size == 22
            && evidenceRow.Remote.Hash is not null
            && evidenceRow.Remote.Hash.AsSpan().SequenceEqual(remoteHash));
    }

    // ---- 升级路径：把库退回"没有 folder_id 列"的 V4 形态，再让 Migrator 走一遍 ----
    using (var raw = OpenRaw(scopeDb))
    {
        foreach (var sql in new[]
        {
            "DROP INDEX ix_entry_folder",
            "ALTER TABLE entry DROP COLUMN folder_id",
            "ALTER TABLE conflict DROP COLUMN local_device",
            "ALTER TABLE conflict DROP COLUMN local_size",
            "ALTER TABLE conflict DROP COLUMN local_mtime_utc",
            "ALTER TABLE conflict DROP COLUMN local_hash",
            "ALTER TABLE conflict DROP COLUMN remote_device",
            "ALTER TABLE conflict DROP COLUMN remote_size",
            "ALTER TABLE conflict DROP COLUMN remote_mtime_utc",
            "ALTER TABLE conflict DROP COLUMN remote_hash",
            "PRAGMA user_version = 4",
        })
        {
            using var command = raw.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        // 一条没有父链归属的孤儿行：回填不该把它塞进任何文件夹（宁可留空，也不要猜）。
        using (var orphan = raw.CreateCommand())
        {
            orphan.CommandText =
                "INSERT INTO entry(id, parent_id, name, type, size, mtime_utc, fs_file_id, version, deleted, seq, block_size) " +
                "VALUES(90001, 999, 'orphan.txt', 0, 1, 0, NULL, x'00', 0, 0, 0)";
            orphan.ExecuteNonQuery();
        }

        Check("退回 V4 形态：列已不存在", Convert.ToInt64(
            Scalar(raw, "SELECT COUNT(*) FROM pragma_table_info('entry') WHERE name = 'folder_id'")) == 0);
    }

    using (var store = IndexStore.Open(scopeDb))
    {
        store.Migrate();

        Check("V4 → V5：先建列再回填，根与子树都归位",
            Convert.ToInt64(Scalar(store.Connection, "SELECT COUNT(*) FROM entry WHERE folder_id = ''")) == 1
            && Convert.ToInt64(Scalar(store.Connection, "SELECT COUNT(*) FROM entry WHERE id = " + workFileId + " AND folder_id = 'work'")) == 1
            && Convert.ToInt64(Scalar(store.Connection, "SELECT COUNT(*) FROM entry WHERE folder_id = 'home'")) == 2);
        Check("V4 → V6：冲突证据列已补齐",
            Convert.ToInt64(Scalar(store.Connection,
                "SELECT COUNT(*) FROM pragma_table_info('conflict') " +
                "WHERE name IN ('local_device','local_size','local_mtime_utc','local_hash'," +
                "'remote_device','remote_size','remote_mtime_utc','remote_hash')")) == 8);
        Check("回填不猜孤儿行", Convert.ToInt64(
            Scalar(store.Connection, "SELECT COUNT(*) FROM entry WHERE id = 90001 AND folder_id = ''")) == 1);
        Check("回填后按文件夹统计恢复", (await store.GetStatsAsync("work", default)) is { Files: 2, TotalBytes: 120 });
        Check("回填认的是 root_entry_id 指针，不是根条目的名字",
            (string)Scalar(store.Connection, $"SELECT folder_id FROM entry WHERE id = {workRootId}")! == "work");
    }

    try
    {
        Directory.Delete(scopeDir, recursive: true);
    }
    catch (IOException)
    {
        // 句柄释放延迟，不影响结论。
    }
}

// ---------- 块表与接收落库（STOR-M12）----------

try
{
    var dir = Path.Join(Path.GetTempPath(), "fsync-blocks-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var db = Path.Join(dir, "index.db");

    using (var store = IndexStore.Open(db))
    {
        store.Migrate();
        var folders = new FolderStore(store);
        var folder = await folders.UpsertAsync("tree", "tree", dir, 0, 0, default);

        var hash = BlockHasher.Compute("hello"u8);
        var version = FileVersion.Encode(new FileVersion(VersionVector.Empty.Increment(7), 12345));
        var fileWrite = new RemoteEntryWrite(
            "sub/a.txt", 0, 5, 12345, version, false, [new BlockRef(0, 5, hash)]);
        var writes = new[]
        {
            new RemoteEntryWrite("sub", 1, 0, 0, FileVersion.Encode(new FileVersion(VersionVector.Empty, 0)), false, []),
            fileWrite,
        };

        var first = await store.ApplyRemoteAsync("tree", folder.RootEntryId, writes, default);
        Check("接收落库：目录 + 文件都新增", first.Added == 2 && first.Updated == 0 && first.Unchanged == 0);

        var sub = await store.GetByParentName(folder.RootEntryId, "sub", default);
        var file = sub is null ? null : await store.GetByParentName(sub.Id, "a.txt", default);
        Check("接收落库：父链自动补齐", sub is not null && file is not null);

        var blocks = file is null ? [] : await store.GetBlocksAsync(file.Id, default);
        Check("接收落库：块表一并写入", blocks.Count == 1 && blocks[0].Hash == hash && blocks[0].Size == 5);

        var again = await store.ApplyRemoteAsync("tree", folder.RootEntryId, writes, default);
        Check("重复落库：版本相同 → 全部 Unchanged（0 传输的证词）",
            again.Added == 0 && again.Updated == 0 && again.Unchanged == 2);

        var bumped = FileVersion.Encode(new FileVersion(VersionVector.Empty.Increment(8), 999));
        var changed = await store.ApplyRemoteAsync("tree", folder.RootEntryId,
            [new RemoteEntryWrite("sub/a.txt", 0, 7, 999, bumped, false, [new BlockRef(0, 7, hash)])], default);
        Check("版本变化 → 更新而不是新增", changed.Updated == 1 && changed.Added == 0);

        var badPath = await store.ApplyRemoteAsync("tree", folder.RootEntryId,
            [new RemoteEntryWrite("../escape.txt", 0, 1, 1, bumped, false, [])], default);
        Check("非法路径（../）不落库", badPath.Added == 0);

        var stats = await store.GetBlockTableStatsAsync(default);
        Check("块表统计可读", stats.Count >= 1 && stats.Bytes >= 5);
    }

    // 块读失败是返回值不是异常（Host 回 Status=2 的上游契约）：
    // 对端请求一个已消失/被独占的块时，不能让 IOException 冒到读循环把整条连接断掉。
    var blockBytes = new byte[8];
    var blockHash = BlockHasher.Compute(blockBytes);

    var presentPath = Path.Join(dir, "block-ok.bin");
    await File.WriteAllBytesAsync(presentPath, blockBytes);
    var okRead = await BlockReader.ReadAsync(presentPath, 0, 8, blockHash, default);
    Check("块读：命中 → Ok", okRead.Status == BlockReadStatus.Ok);

    var goneRead = await BlockReader.ReadAsync(Path.Join(dir, "not-there.bin"), 0, 8, blockHash, default);
    Check("块读：文件消失 → Missing（不抛）", goneRead.Status == BlockReadStatus.Missing);

    var lockedPath = Path.Join(dir, "block-locked.bin");
    await File.WriteAllBytesAsync(lockedPath, blockBytes);
    using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        var lockedRead = await BlockReader.ReadAsync(lockedPath, 0, 8, blockHash, default);
        Check("块读：被独占 → Locked（不抛）", lockedRead.Status == BlockReadStatus.Locked);
    }

    try
    {
        Directory.Delete(dir, recursive: true);
    }
    catch (IOException)
    {
        // 句柄释放延迟。
    }
}
catch (Exception ex)
{
    failures++;
    checks++;
    Console.WriteLine($"  FAIL  块表用例异常：{ex.GetType().Name} {ex.Message}");
}

// ---------- 墓碑（STOR-M02 删除面）----------
// 这一段的判据不是"行被改了"，而是三件会直接影响同步行为的事：
//   1. 版本必须前进（否则对端算 Equal，删除永远传不出去）；
//   2. 块表必须清空（留着块的墓碑会被 NeedCalculator 当成自相矛盾）；
//   3. 重复标记不得推进 seq（否则对端每轮都以为有新变化）。
Console.WriteLine("== 墓碑 ==");
var tombDir = Path.Join(Path.GetTempPath(), "fsync-storage-tomb-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tombDir);
try
{
    var dbPath = Path.Join(tombDir, "tombstone.db");
    var version = FileVersion.Encode(new FileVersion(VersionVector.Empty, 0));

    using (var bootstrap = IndexStore.Open(dbPath))
    {
        bootstrap.Migrate();
    }

    using (var raw = OpenRaw(dbPath))
    using (var tx = raw.BeginTransaction())
    {
        InsertScoped(raw, tx, 1, 0, "root", 1, false, 1, version, "f1");
        InsertScoped(raw, tx, 2, 1, "a.txt", 0, false, 2, version, "f1");
        InsertScoped(raw, tx, 3, 1, "sub", 1, false, 3, version, "f1");
        InsertScoped(raw, tx, 4, 3, "b.txt", 0, false, 4, version, "f1");
        InsertScoped(raw, tx, 5, 3, "c.txt", 0, false, 5, version, "f1");
        InsertScoped(raw, tx, 6, 1, "other.txt", 0, false, 6, version, "f2");
        var hash = new byte[32];
        InsertBlock(raw, tx, 2, 0, 0, 10, hash);
        InsertBlock(raw, tx, 4, 0, 0, 10, hash);
        InsertBlock(raw, tx, 5, 0, 0, 10, hash);
        tx.Commit();
    }

    using var store = IndexStore.Open(dbPath);

    var bumped = FileVersion.Encode(new FileVersion(VersionVector.Empty.Increment(7), 0));
    Check("单行写墓碑成功", await store.MarkDeletedAsync(2, bumped, default));
    Check("重复写墓碑返回 false（幂等）", !await store.MarkDeletedAsync(2, bumped, default));

    var row = await store.GetById(2, default);
    Check("墓碑行 deleted=1", row is { Deleted: true });
    Check("墓碑版本已更新", row!.Version.SequenceEqual(bumped));
    Check("墓碑清了块表", (await store.GetBlocksAsync(2, default)).Count == 0);
    Check("墓碑推进了 seq", row.Seq > 6);

    var beforeSubtree = await store.CountTombstonesAsync("f1", default);
    var written = await store.MarkDeletedSubtreeAsync(3, 11, default);
    Check("子树写墓碑（目录 + 2 个文件）", written == 3);

    var dirRow = await store.GetById(3, default);
    Check("目录行也是墓碑", dirRow is { Deleted: true });
    Check("子文件 b.txt 是墓碑", (await store.GetById(4, default)) is { Deleted: true });
    Check("子文件 c.txt 是墓碑", (await store.GetById(5, default)) is { Deleted: true });
    Check("子树墓碑清空了块表", (await store.GetBlocksAsync(4, default)).Count == 0);
    Check("另一个文件夹的行不受影响", (await store.GetById(6, default)) is { Deleted: false });

    var afterSubtree = await store.CountTombstonesAsync("f1", default);
    Check("墓碑计数按文件夹", afterSubtree == beforeSubtree + 3 && afterSubtree == 4);

    var bumpAgain = await store.MarkDeletedSubtreeAsync(3, 11, default);
    Check("子树重复写墓碑是 0 条", bumpAgain == 0);
}
catch (Exception ex)
{
    failures++;
    checks++;
    Console.WriteLine($"  FAIL  墓碑用例异常：{ex.GetType().Name} {ex.Message} / inner={ex.InnerException?.Message}");
}
finally
{
    try
    {
        Directory.Delete(tombDir, recursive: true);
    }
    catch (IOException)
    {
        // 句柄释放延迟。
    }
}

// ---------- 块表批写（冷启动的时间几乎全花在事务边界上）----------
// 这一段的判据不是"行写进去了"，而是三件决定冷启动量级的事：
//   1. N 个条目只提交**一次**（逐文件提交是 5 万次 BEGIN IMMEDIATE）；
//   2. 批里的**每条**都是整表替换（旧行不能留下，否则块表在旧区间上越堆越多）；
//   3. 批量读按 entry_id 分组，不存在的条目**不出现**（"查不到"≠"空块表"）。
Console.WriteLine("== 块表批写 ==");
var batchDir = Path.Join(Path.GetTempPath(), "fsync-storage-batch-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(batchDir);
try
{
    var dbPath = Path.Join(batchDir, "batch.db");
    var version = FileVersion.Encode(new FileVersion(VersionVector.Empty, 0));

    using (var bootstrap = IndexStore.Open(dbPath))
    {
        bootstrap.Migrate();
    }

    using (var raw = OpenRaw(dbPath))
    using (var tx = raw.BeginTransaction())
    {
        InsertEntry(raw, tx, 1, 0, "f1", false, 1, null, version);
        InsertEntry(raw, tx, 2, 0, "f2", false, 2, null, version);
        InsertEntry(raw, tx, 3, 0, "f3", false, 3, null, version);
        tx.Commit();
    }

    using (var store = IndexStore.Open(dbPath))
    {
        var h1 = BlockHasher.Compute("abcdefghij"u8);
        var h2 = BlockHasher.Compute("klmnopqrst"u8);

        var map1 = new BlockMap { Blocks = [new BlockRef(0, 10, h1)], CdcVersion = 1, Size = 10 };
        var map2 = new BlockMap
        {
            Blocks = [new BlockRef(0, 5, h1), new BlockRef(5, 5, h2)],
            CdcVersion = 2,
            Size = 10,
        };

        var before = store.BlockTableCommits;
        var written = await store.ReplaceBlocksBatchAsync([(1L, map1), (2L, map2), (3L, map1)], default);

        Check("批写返回条目数", written == 3);
        Check("3 个条目只提交一次", store.BlockTableCommits - before == 1);

        var row1 = await store.GetBlocksAsync(1, default);
        var row2 = await store.GetBlocksAsync(2, default);
        Check("块行按 idx 顺序读回", row2.Count == 2 && row2[0].Size == 5 && row2[1].Offset == 5);
        Check("哈希原样往返", row1.Count == 1 && row1[0].Hash == h1 && row2[1].Hash == h2);
        Check("版本位随批一起写", (await store.GetById(2, default))!.BlockSize == 2);

        // 整表替换：改小之后不能残留旧行（否则块表在旧区间上多出几行，读的人会以为文件变长了）。
        var fewer = new BlockMap { Blocks = [new BlockRef(0, 10, h2)], CdcVersion = 3, Size = 10 };
        before = store.BlockTableCommits;
        await store.ReplaceBlocksBatchAsync([(2L, fewer)], default);
        var replaced = await store.GetBlocksAsync(2, default);
        Check("整表替换不留旧行", replaced.Count == 1 && replaced[0].Hash == h2);
        Check("单条批也是一次提交", store.BlockTableCommits - before == 1);
        Check("版本位跟随替换", (await store.GetById(2, default))!.BlockSize == 3);

        var many = await store.GetBlocksManyAsync([1L, 2L, 3L], default);
        Check("批量读三条都返回", many.Count == 3 && many[3].Count == 1);
        Check("批量读按 entry_id 分组（不串行）", many[1][0].Hash == h1 && many[2][0].Hash == h2);

        var partial = await store.GetBlocksManyAsync([1L, 999L], default);
        Check("批量读：不存在的条目不出现在结果里", partial.Count == 1 && !partial.ContainsKey(999));
        Check("批量读空列表 → 空结果", (await store.GetBlocksManyAsync([], default)).Count == 0);

        before = store.BlockTableCommits;
        Check("空批返回 0", await store.ReplaceBlocksBatchAsync([], default) == 0);
        Check("空批不产生提交", store.BlockTableCommits == before);
    }
}
catch (Exception ex)
{
    failures++;
    checks++;
    Console.WriteLine($"  FAIL  块表批写用例异常：{ex.GetType().Name} {ex.Message}");
}
finally
{
    try
    {
        Directory.Delete(batchDir, recursive: true);
    }
    catch (IOException)
    {
        // 句柄释放延迟。
    }
}

// ---------- IO 规范（B5）----------
// 这一段测三件"不写下来就会退化"的事：
//   1. 临时文件**打开即预分配**（磁盘写不下要在开始传之前暴露，而不是传到 99%）；
//   2. 完成判定看**覆盖区间**，不看文件长度（预分配让长度一开始就等于最终长度，
//      拿长度当判据的话，一个全是零的半成品会被当成"传完了"）；
//   3. 别人**以写方式打开**的文件照样能建块表（P2-17：只给 Read 共享会把"日志/下载中"
//      永久判成 Locked，那个文件永不入索引）。
Console.WriteLine("== IO 规范 ==");
var ioDir = Path.Join(Path.GetTempPath(), "fsync-storage-io-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(ioDir);
try
{
    // A. 预分配：只写 1 KiB，关掉之后长度仍是 4 KiB。
    //    句柄用 FileShare.None 打开期间别人 stat 不了，所以只能在 Dispose 之后看。
    var partA = Path.Join(ioDir, "a.part");
    var writerA = await PartWriter.OpenAsync(partA, 4096, default);
    await writerA.WriteAtAsync(0, new byte[1024], 0, default);
    Check("只写 1 KiB 时尚未完成", !writerA.IsComplete);
    writerA.Dispose();
    Check("PartWriter 打开即预分配到最终长度", new FileInfo(partA).Length == 4096);

    // B. 覆盖率：乱序 + 重复写，收齐才算完成。
    var partB = Path.Join(ioDir, "b.part");
    using (var writerB = await PartWriter.OpenAsync(partB, 4096, default))
    {
        var tail = new byte[2048];
        Array.Fill(tail, (byte)0xBB);
        await writerB.WriteAtAsync(2048, tail, 1, default);
        Check("只写后半时未完成", !writerB.IsComplete);

        var head = new byte[2048];
        Array.Fill(head, (byte)0xAA);
        await writerB.WriteAtAsync(0, head, 0, default);
        await writerB.WriteAtAsync(0, head, 0, default);
        Check("重复写同一区间后覆盖完整 → IsComplete", writerB.IsComplete);

        try
        {
            await writerB.WriteAtAsync(4090, new byte[16], 2, default);
            Check("越界写必须抛", false);
        }
        catch (InvalidOperationException)
        {
            Check("越界写必须抛", true);
        }
    }

    var written = File.ReadAllBytes(partB);
    Check("乱序写入落在正确偏移",
        written.Length == 4096 && written[0] == 0xAA && written[2047] == 0xAA
        && written[2048] == 0xBB && written[4095] == 0xBB);

    // C. 共享模式（P2-17）：别人拿着写句柄时，块表照样要能建出来。
    var held = Path.Join(ioDir, "held.log");
    await File.WriteAllTextAsync(held, "line-1\nline-2\n");
    using (var holder = File.OpenHandle(held, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
    {
        var map = await BlockMapBuilder.BuildAsync(held, default);
        Check("别人以写方式打开文件时仍能建块表（不是 Locked）",
            !map.IsMissing && !map.IsLocked && !map.IsChanging);
        Check("块长合计 = 文件长度", map.Blocks.Sum(b => (long)b.Size) == map.Size && map.Size == new FileInfo(held).Length);
        Check("至少切出 1 块", map.Blocks.Count >= 1);
    }

    // D. 稳定性判据（纯函数）：大小变、mtime 变、两者都没变。
    var stamp = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
    Check("大小与 mtime 都没变 → 稳定", BlockMapBuilder.IsStable(100, stamp, 100, stamp));
    Check("大小变了 → 不稳定（追加/截断）", !BlockMapBuilder.IsStable(100, stamp, 107, stamp));
    Check("mtime 变了 → 不稳定（等长原地改写）",
        !BlockMapBuilder.IsStable(100, stamp, 100, stamp.AddTicks(1)));
    Check("两者都变 → 不稳定", !BlockMapBuilder.IsStable(100, stamp, 90, stamp.AddSeconds(1)));

    // E. 文件稳定之后重建：块表必须跟着新长度走（不落库的 Changing 不会留下脏缓存）。
    await File.AppendAllTextAsync(held, "line-3\n");
    var grown = await BlockMapBuilder.BuildAsync(held, default);
    Check("追加后重建的块表大小 = 新长度",
        grown.Size == new FileInfo(held).Length && grown.Blocks.Sum(b => (long)b.Size) == grown.Size);

    // F. 续传（P0-3）：长度对得上就沿用；已写对的块由调用方校验后 MarkCovered 认领。
    var partF = Path.Join(ioDir, AtomicWriter.ResumePrefix + "0123456789abcdef.part");
    using (var first = await PartWriter.OpenAsync(partF, 4096, default))
    {
        var head = new byte[2048];
        Array.Fill(head, (byte)0xCC);
        await first.WriteAtAsync(0, head, 0, default);
        Check("续传前置：只写前半时未完成", !first.IsComplete);
    }

    using (var resumed = await PartWriter.OpenAsync(partF, 4096, default, resume: true))
    {
        var tail = new byte[2048];
        Array.Fill(tail, (byte)0xD0);
        resumed.MarkCovered(0, 2048);
        await resumed.WriteAtAsync(2048, tail, 1, default);
        Check("续传：认领前半 + 补写后半 → 完成", resumed.IsComplete);
    }

    var resumedBytes = File.ReadAllBytes(partF);
    Check("续传：已有的前半没有被截断",
        resumedBytes.Length == 4096 && resumedBytes[0] == 0xCC && resumedBytes[2047] == 0xCC
        && resumedBytes[2048] == 0xD0);

    // 全命中：一块都不写，IsComplete 只能由 CompleteCoverage 补 flush 出来。
    bool allHit;
    using (var complete = await PartWriter.OpenAsync(partF, 4096, default, resume: true))
    {
        complete.MarkCovered(0, 4096);
        allHit = complete.CompleteCoverage();
    }

    Check("续传全命中：CompleteCoverage 补 flush 后完成", allHit);

    // 长度不符 → 退回新建：否则会把上一份内容的尾巴当成这一份的（这里用"旧文件更长"验证截断）。
    File.WriteAllBytes(partF, new byte[8192]);
    using (var rebuilt = await PartWriter.OpenAsync(partF, 4096, default, resume: true))
    {
        Check("续传：长度不符时不算完成（没有可认领的覆盖）", !rebuilt.IsComplete);
    }

    Check("续传：长度不符的旧文件被截断重建", new FileInfo(partF).Length == 4096);
}
catch (Exception ex)
{
    failures++;
    checks++;
    Console.WriteLine($"  FAIL  IO 规范用例异常：{ex.GetType().Name} {ex.Message}");
}
finally
{
    try
    {
        Directory.Delete(ioDir, recursive: true);
    }
    catch (IOException)
    {
        // 句柄释放延迟。
    }
}

// ── 自愈：真实 StorageException 被吞下并重试，锁一撤就接上（P2-5）─────────
// 注入方式不是 new 一个假异常，而是让 IndexStore.Open 去开一个被别人以
// FileShare.None 独占的库文件 —— 抛出来的是真 StorageException。
// 然后同一个 RestartingLoop 重试：前两轮（锁还在）失败，放锁后第三轮真开起来。
//
// 边界（如实记）：这是**机制层**证明。Host 侧是否真的把后台 body 交给了它，
// 由 tools/check-observability.sh 的静态断言 + 负向对照（门禁说明第 24 条）守。
// 端到端让守护进程的后台轮次真抛一次没做成：DaemonData.OpenAsync 在构造期就开库
// （DaemonData.cs:97），把库锁死只会让进程起不来，而不是让某一轮失败。
Console.WriteLine("== 自愈（真实存储异常）==");
var healDir = Path.Join(Path.GetTempPath(), "fsync-storage-heal-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(healDir);
var healDb = Path.Join(healDir, "index.db");
try
{
    File.WriteAllBytes(healDb, []);
    var hog = new FileStream(healDb, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    using var healCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var healMetrics = new CountingMetrics();
    var healLoop = new RestartingLoop(metrics: healMetrics, backoff: _ => TimeSpan.Zero);
    var rounds = 0;
    var rejected = 0;
    var opened = 0;

    await healLoop.RunAsync(
        "storage",
        _ =>
        {
            rounds++;
            try
            {
                using var store = IndexStore.Open(healDb);
                store.Migrate();
                opened++;
            }
            catch (StorageException)
            {
                rejected++;

                // 第二次失败之后才放锁：要证明的是"锁撤了它自己能接上"，
                // 不是"第一次就成功"（后者根本不需要自愈）。
                if (rejected == 2)
                {
                    hog.Dispose();
                }

                throw;
            }

            return Task.CompletedTask;
        },
        healCts.Token);

    Check("独占期间开库抛的是真 StorageException（不是被静默）", rejected == 2);
    Check("撤锁后循环重试并成功开库", opened == 1);
    Check("累计重启次数 = 失败次数（2）", healLoop.TotalRestarts == 2);
    Check("连续失败次数对外可读", healLoop.ConsecutiveFailures == 2);
    Check("失败计数进了 IMetrics", healMetrics.Get("daemon.loop.failures") == 2);
    Check("一共跑了 3 轮（失败 2 + 成功 1）", rounds == 3);

    hog.Dispose();   // 幂等：正常路径已在失败分支里释放
}
finally
{
    try
    {
        Directory.Delete(healDir, recursive: true);
    }
    catch (IOException)
    {
        // 句柄释放延迟。
    }
}

Console.WriteLine();
Console.WriteLine(failures == 0 ? $"全部通过：{checks} 项检查" : $"失败 {failures} / {checks} 项检查");
return failures == 0 ? 0 : 1;

// 只记 Increment 的度量：自愈用例要确认"失败真的被观察到了"，
// 用 NullMetrics 等于把这条断言写成恒真。
internal sealed class CountingMetrics : IMetrics
{
    private readonly Dictionary<string, long> _counters = [];

    public void Increment(string name, long delta = 1)
    {
        _counters.TryGetValue(name, out var current);
        _counters[name] = current + delta;
    }

    public void Observe(string name, long value) => _counters[name] = value;

    public IReadOnlyDictionary<string, long> Snapshot() => _counters;

    public long Get(string name) => _counters.TryGetValue(name, out var value) ? value : 0;
}

// 固定时钟：修剪窗口与默认时间戳都从 TimeProvider 取，测试才能复现。
internal sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => utcNow;
}
