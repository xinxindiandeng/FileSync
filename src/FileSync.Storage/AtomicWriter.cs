using FileSync.Core;
using Microsoft.Win32.SafeHandles;

namespace FileSync.Storage;

/// <summary>
/// 原子提交结果。可预期失败一律返回枚举，不抛异常（E1-01）；
/// 只有"违反落盘不变量"才抛（那是 bug，不是环境问题）。
/// </summary>
public enum CommitOutcome
{
    /// <summary>临时文件已原子地变成目标文件。</summary>
    Committed,

    /// <summary>目标被其他程序独占（共享冲突 / 锁冲突），稍后重试有意义。</summary>
    DestinationLocked,

    /// <summary>磁盘或配额已满。</summary>
    DiskFull,

    /// <summary>权限不足（ACL / 只读目录）。</summary>
    AccessDenied,

    /// <summary>临时文件与目标不在同一卷，rename 无法原子完成。</summary>
    CrossVolume,

    /// <summary>目标路径其实是个目录。</summary>
    TargetIsDirectory,

    /// <summary>其余 I/O 失败与"临时文件根本不存在"。</summary>
    Failed,
}

/// <summary>
/// 提交前的状态快照。<c>ExpectedSize = -1</c> 表示调用方没有给出期望长度
/// （<see cref="AtomicWriter.CommitAsync"/> 的签名没有这个参数，只能由上层校验）。
/// </summary>
public readonly record struct CommitState(
    string TempPath,
    string DestinationPath,
    long ExpectedSize,
    long ActualSize,
    bool TempDurable,
    bool VersionAdvanced);

/// <summary>
/// 分段写：按字节偏移乱序写同一个临时文件，收齐后 <see cref="IsComplete"/> 为 true。
///
/// 为什么按 offset 写：信用窗口 64 + 多源时，按块序号顺序写会让第 3 块慢拖住后面全部（评审 G4）。
/// 这里用"已覆盖区间"而不是固定块位图，因为 CDC 块长可变，位图需要块边界而
/// <see cref="OpenAsync"/> 没有 blockSize 参数；区间合并对"按 offset 写"是同一件事的精确形式。
/// 上限：区间列表是线性的，10 GB / 4 MB = 2560 个块时几百万次比较，远小于一次随机写；
/// 若块数升到十万级再换有序树。
///
/// 非线程安全：一个 <see cref="PartWriter"/> 只属于一个下载任务。
/// </summary>
public sealed class PartWriter : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly List<(long Start, long End)> _ranges = [];
    private long _coveredBytes;
    private bool _flushed;
    private bool _disposed;

    /// <summary>
    /// 本临时文件在 <c>FlushFileBuffers</c> 上花掉的总毫秒。**这是"吞吐"里最容易被误读的一段**：
    /// 写进页缓存是 4 GB/s 量级（256 MiB 实测 54 ms），而把它真正压到盘上是磁盘速度
    /// （同一台机 256 MiB 实测 2351 ms，≈ 114 MB/s）。两者差 40 倍，
    /// 混在一起报出来的"传输 100 MiB/s"会被当成协议慢，实际是耐久性代价。
    /// </summary>
    public long FlushMs { get; private set; }

    private PartWriter(string tempPath, SafeFileHandle handle, long expectedSize)
    {
        TempPath = tempPath;
        _handle = handle;
        ExpectedSize = expectedSize;
    }

    /// <summary>临时文件完整路径（调用方负责在放弃时删除它）。</summary>
    public string TempPath { get; }

    /// <summary>文件的最终长度；所有写都必须落在这个范围内。</summary>
    public long ExpectedSize { get; }

    /// <summary>
    /// 覆盖完整且数据已 <c>FlushFileBuffers</c>。只"收到全部字节"不算完成 ——
    /// 提交时若未耐久，rename 之后断电会得到半截文件（不变量 1）。
    ///
    /// **预分配不影响这个判断**：文件长度在打开时就已经等于 <see cref="ExpectedSize"/>，
    /// 但"覆盖"只认真正写过的字节区间。否则一个空文件（预分配的零）就能骗过提交。
    /// </summary>
    public bool IsComplete => _flushed && _coveredBytes == ExpectedSize;

    /// <summary>已覆盖的字节数（重叠写只算一次）。</summary>
    private long Covered => _coveredBytes;

    /// <summary>
    /// 在目标目录下新建临时文件（I2-09：同目录才保证同卷 rename）。
    /// 目录不存在或不可写时抛 <see cref="IOException"/>/<see cref="UnauthorizedAccessException"/> ——
    /// 文档要求返回 <see cref="CommitOutcome.DestinationLocked"/>，但签名返回的是 <see cref="PartWriter"/>，
    /// 无法携带枚举；调用方按 <see cref="Errors.FromIo"/> 归类即可。
    ///
    /// <paramref name="resume"/>（P0-3）：文件已存在且长度正好等于 <paramref name="expectedSize"/> 时
    /// **沿用而不是截断**，已写对的块由调用方校验后逐块 <see cref="MarkCovered"/> 认领。
    /// 长度不符（上次死在预分配中途、或这份 .part 属于另一份内容）一律退回新建。
    /// 没有独立的位图文件：**字节自己就是位图** —— 块哈希校验失败就重取，
    /// 代价是续传时要把已有内容读一遍（本地顺序读，比重新走网络便宜得多）。
    ///
    /// **预分配**（<c>SetLength</c>）：NTFS 上不预分配就是逐次扩展，每写一块都可能触发
    /// 一次元数据更新与簇分配；预分配把这段成本挪到打开时一次做完，也让"磁盘写不下"
    /// 在**开始传输之前**就暴露，而不是传了 99% 才失败。
    ///
    /// 共享模式保持 <c>None</c>：这个文件是**我们自己刚创建的**，不是用户的文件。
    /// I2-01 要求 <c>ReadWrite|Delete</c> 的理由是"不制造虚假占用"，对私有临时文件不成立；
    /// 而放开共享会让另一个进程能在提交一瞬间改它。见 <c>TransferExecutor</c> 里
    /// "必须在提交之前关句柄"那条实测结论。
    /// </summary>
    public static ValueTask<PartWriter> OpenAsync(
        string tempPath,
        long expectedSize,
        CancellationToken ct,
        bool resume = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempPath);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedSize);
        ct.ThrowIfCancellationRequested();

        var directory = Path.GetDirectoryName(Path.GetFullPath(tempPath));
        if (directory is null || !Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"临时目录不存在：{PathGuard.SanitizeForLog(directory ?? tempPath)}");
        }

        var reuse = resume && HasLength(tempPath, expectedSize);

        // Asynchronous：让 RandomAccess.WriteAsync 真的是重叠 I/O，而不是"线程池上跑同步写"。
        var handle = File.OpenHandle(
            tempPath,
            reuse ? FileMode.Open : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            FileOptions.Asynchronous);

        var writer = new PartWriter(tempPath, handle, expectedSize);

        try
        {
            // 打开后按**真实长度**复核一次：stat 与 Open 之间有窗口（别的进程截断/追加），
            // FileInfo 也可能是缓存值。不复核就会把长度不符的半成品提交出去。
            if (!reuse || RandomAccess.GetLength(handle) != expectedSize)
            {
                RandomAccess.SetLength(handle, expectedSize);
            }
        }
        catch
        {
            // 预分配失败（磁盘满/配额）：句柄必须自己关掉 —— 这里没有别的持有者。
            handle.Dispose();
            throw;
        }

        // 空文件不需要写，但同样要耐久后 IsComplete 才能为 true。
        if (expectedSize == 0)
        {
            writer.FlushOnce();
        }

        return ValueTask.FromResult(writer);
    }

    /// <summary>现有临时文件是否正好是"这份内容的半成品"（长度一致才可能续传）。</summary>
    private static bool HasLength(string path, long expectedSize)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length == expectedSize;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 把一段数据写到 <paramref name="offset"/>。允许乱序、允许重复写同一区间（重复写幂等）。
    /// <paramref name="blockIndex"/> 仅用于诊断；覆盖判定看字节区间，不看块序号连续性。
    /// 越界 → <see cref="InvalidOperationException"/>（会静默撑大文件，破坏提交前置条件）。
    /// </summary>
    public async ValueTask WriteAtAsync(long offset, ReadOnlyMemory<byte> data, int blockIndex, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(blockIndex);

        if (offset < 0 || data.Length > ExpectedSize - offset)
        {
            throw new InvalidOperationException(
                $"写入越界：offset={offset}, length={data.Length}, expected={ExpectedSize}, block={blockIndex}");
        }

        await RandomAccess.WriteAsync(_handle, data, offset, ct).ConfigureAwait(false);
        AddCoverage(offset, offset + data.Length);

        // 收齐最后一块立刻 flush：完成 = 覆盖完整 + 数据已落盘，不只是"字节到齐"。
        if (Covered == ExpectedSize)
        {
            FlushOnce();
        }
    }

    /// <summary>
    /// 认领一段**已存在且校验通过**的字节（续传）。范围规则与 <see cref="WriteAtAsync"/> 一致，
    /// 但一个字节都不写：数据是上次会话留在磁盘上的。
    /// </summary>
    public void MarkCovered(long offset, int length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        if (length > ExpectedSize - offset)
        {
            throw new InvalidOperationException(
                $"认领越界：offset={offset}, length={length}, expected={ExpectedSize}");
        }

        AddCoverage(offset, offset + length);
    }

    /// <summary>
    /// 覆盖已满但还没 flush 时补一次落盘，返回"是否可以提交了"。
    ///
    /// 存在的理由：续传全命中（一块都不用取）时 <see cref="WriteAtAsync"/> 一次都不会被调用，
    /// 而那一步才是"最后一块到货就 flush"的触发点。完成判定必须能被调用方显式问一次。
    /// </summary>
    public bool CompleteCoverage()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Covered == ExpectedSize)
        {
            FlushOnce();
        }

        return IsComplete;
    }

    /// <summary>
    /// <c>FlushFileBuffers</c> 只做一次：覆盖满的那一刻（写入路径）或显式询问时（续传全命中路径）。
    /// FlushFileBuffers 没有异步形式，这一步会占住调用线程 —— 每文件一次，可以接受。
    /// </summary>
    private void FlushOnce()
    {
        if (_flushed)
        {
            return;
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        RandomAccess.FlushToDisk(_handle);
        FlushMs += clock.ElapsedMilliseconds;
        _flushed = true;
    }

    /// <summary>只关闭句柄，不删除临时文件 —— 删不删是调用方的决定（journal 可能声明可续传）。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _handle.Dispose();
    }

    /// <summary>
    /// 把 [start, end) 并入有序区间表，重叠与相邻都合并；同时增量维护已覆盖字节数。
    ///
    /// 增量维护不是"顺手优化"：<see cref="IsComplete"/> 每写一块都要问一次覆盖率，
    /// 原来每次重算整个区间表（O(n)），1 万块的文件就是 5000 万次加法 —— 与一次随机写同量级，
    /// 白送 CPU。现在每次只看"新并入的长度减去被吞掉的重叠"。
    /// </summary>
    private void AddCoverage(long start, long end)
    {
        if (end <= start)
        {
            return;
        }

        var i = 0;
        while (i < _ranges.Count && _ranges[i].End < start)
        {
            i++;
        }

        var mergedStart = start;
        var mergedEnd = end;
        var swallowed = 0L;

        while (i < _ranges.Count && _ranges[i].Start <= mergedEnd)
        {
            mergedStart = Math.Min(mergedStart, _ranges[i].Start);
            mergedEnd = Math.Max(mergedEnd, _ranges[i].End);
            swallowed += _ranges[i].End - _ranges[i].Start;
            _ranges.RemoveAt(i);
        }

        _ranges.Insert(i, (mergedStart, mergedEnd));
        _coveredBytes += (mergedEnd - mergedStart) - swallowed;
    }
}

/// <summary>
/// 全系统唯一允许把临时文件变成目标文件的地方（STOR-M04，评审 P0-1 的落点）。
/// 不存在第二个写目标文件的入口：所有落盘都必须先在临时文件里写满，再走 <see cref="CommitAsync"/>。
/// </summary>
public static class AtomicWriter
{
    /// <summary>临时目录名；相对 folder 根，保证与目标同卷（I2-09）。</summary>
    public const string TempDirectoryName = ".fsync-tmp";

    /// <summary>
    /// 可续传临时文件的名字前缀（P0-3）。名字由**内容指纹**推导（路径 + 长度 + 块哈希），
    /// 所以"同一份内容的下一次尝试"必然落到同一个文件上；内容一变名字就变，不会把两份内容混进一个 .part。
    /// </summary>
    public const string ResumePrefix = "r-";

    /// <summary>
    /// 续传文件的保留期。这类文件没有 journal 记录可对账，只能按年龄兜底。
    /// ponytail: 上限是"最多留 7 天、最多一份内容大小的半截文件"；要精确回收就把在途传输记进
    /// journal（一行一个 .part），再按记录清 —— 现在不做是因为 .part 已经是"内容指纹 + 块哈希自校验"，
    /// 留着最多浪费一次被中断的字节，删错了却要整份重传。
    /// </summary>
    public static readonly TimeSpan ResumeRetention = TimeSpan.FromDays(7);

    /// <summary>
    /// 把写满的临时文件原子替换到目标路径。
    /// 顺序不可颠倒：先 flush（不变量 2 的前置），再 rename（不变量 1），最后才允许上层推进版本。
    /// </summary>
    public static ValueTask<CommitOutcome> CommitAsync(string tempPath, string dstPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dstPath);
        ct.ThrowIfCancellationRequested();

        return ValueTask.FromResult(Commit(tempPath, dstPath));
    }

    /// <summary>
    /// 同步提交。存在的理由只有一个：**崩溃处理器里不能 await**（进程随时终止，
    /// 续体可能永远不会被调度），而 <c>.GetAwaiter().GetResult()</c> 被禁用 API 清单挡住
    /// （在真异步上是死锁源）。
    ///
    /// <para>
    /// 这不是"另写一份"：<see cref="CommitAsync"/> 的实现体本来就没有一处 <c>await</c>
    /// （flush + rename 全是同步调用），所以拆开只是把那个假异步的壳去掉，
    /// 两个入口共用同一段代码。改这里的顺序仍然只改一处。
    /// </para>
    /// </summary>
    public static CommitOutcome Commit(string tempPath, string dstPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dstPath);

        if (Directory.Exists(dstPath))
        {
            return CommitOutcome.TargetIsDirectory;
        }

        if (!File.Exists(tempPath))
        {
            return CommitOutcome.Failed;
        }

        // 不变量 1 的前置检查：半截临时文件绝不允许改名成目标文件。
        // 这里拿不到 expectedSize，传 -1 表示"由上层负责校验长度"。
        AssertInvariants(new CommitState(tempPath, dstPath, -1, new FileInfo(tempPath).Length, false, false));

        try
        {
            using var handle = File.OpenHandle(
                tempPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete);
            FlushBoth(handle, dstDir: null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FromException(ex);
        }

        return MoveIntoPlace(tempPath, dstPath);
    }

    /// <summary>
    /// 三段不变量（E3-01：<c>Debug.Assert</c> + 运行时检查双写）。
    /// 违反 → <see cref="InvalidOperationException"/> 并带状态快照；调用方据此知道"哪一步错了"，
    /// 不需要从异常堆栈猜。
    /// </summary>
    public static void AssertInvariants(in CommitState s)
    {
        Require(!string.IsNullOrWhiteSpace(s.TempPath) && !string.IsNullOrWhiteSpace(s.DestinationPath),
            s, "临时路径与目标路径非空");

        Require(s.ActualSize >= 0, s, "临时文件长度非负");

        // 不变量 2：索引版本只能在数据完整落盘后前进。
        Require(!s.VersionAdvanced || s.TempDurable, s, "版本前进前数据必须已落盘（不变量 2）");

        // 不变量 1：目标要么旧内容要么新内容，永不部分内容。
        Require(s.ExpectedSize < 0 || s.ActualSize == s.ExpectedSize, s, "提交内容长度必须完整（不变量 1）");

        // 跨卷 rename 会退化为复制或直接失败；临时文件必须在目标同卷（I2-09）。
        var sameVolume = string.Equals(
            Path.GetPathRoot(Path.GetFullPath(s.TempPath)),
            Path.GetPathRoot(Path.GetFullPath(s.DestinationPath)),
            StringComparison.OrdinalIgnoreCase);
        Require(sameVolume, s, "临时文件与目标必须在同一卷（I2-09）");
    }

    /// <summary>
    /// 启动时清掉没有 journal 记录的 <c>.fsync-tmp/*.part</c>（不变量 3）。
    /// 文件名形如 <c>&lt;entryId&gt;.&lt;8hex&gt;.part</c>；解析不出 entryId 的一律可删。
    /// <c>r-</c> 前缀的是续传半成品（P0-3）：没有 journal 记录可对账，按 <see cref="ResumeRetention"/> 保留。
    /// 删除失败（被占用）不抛：下次启动再清，不能因为一个残留文件卡住启动。
    /// 返回实际删除数。
    /// </summary>
    public static int SweepOrphans(string root, IReadOnlySet<long> liveEntryIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(liveEntryIds);

        var tempDir = Path.Join(Path.GetFullPath(root), TempDirectoryName);
        if (!Directory.Exists(tempDir))
        {
            return 0;
        }

        var deleted = 0;
        foreach (var file in Directory.EnumerateFiles(tempDir, "*.part"))
        {
            var name = Path.GetFileName(file);

            if (name.StartsWith(ResumePrefix, StringComparison.Ordinal))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < ResumeRetention)
                {
                    continue;
                }
            }
            else if (TryParseEntryId(name, out var entryId) && liveEntryIds.Contains(entryId))
            {
                // 有 journal 记录 = 可续传，保留；其余都是断电/放弃留下的垃圾。
                continue;
            }

            try
            {
                File.Delete(file);
                deleted++;
            }
            catch (IOException)
            {
                // 下次启动再清。
            }
            catch (UnauthorizedAccessException)
            {
                // 同上：没有权限不代表本次启动失败。
            }
        }

        return deleted;
    }

    /// <summary>
    /// 评审 P0-1：<c>ReplaceFileW</c> 要求被替换文件已存在，而首次同步几乎全是"不存在"。
    /// BCL 的两个入口已经封装好参数校验与 MOVEFILE_REPLACE_EXISTING，不需要 P/Invoke。
    /// </summary>
    private static CommitOutcome MoveIntoPlace(string tmp, string dst)
    {
        try
        {
            if (File.Exists(dst))
            {
                // File.Replace 即 ReplaceFileW：保留目标 ACL、写穿透、原子。
                File.Replace(tmp, dst, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmp, dst, overwrite: true);
            }

            return CommitOutcome.Committed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FromException(ex);
        }
    }

    /// <summary>
    /// I2-04：flush 之后到 rename 之间不得插入日志或其它 I/O。
    /// 目录句柄 flush 在 BCL 没有可移植入口（Windows 需 FILE_FLAG_BACKUP_SEMANTICS），
    /// 因此常态传 null；参数保留与文档签名一致，STOR-M07 拿到目录句柄时再接。
    /// </summary>
    private static void FlushBoth(SafeFileHandle tmp, SafeFileHandle? dstDir)
    {
        RandomAccess.FlushToDisk(tmp);

        if (dstDir is { IsInvalid: false })
        {
            try
            {
                RandomAccess.FlushToDisk(dstDir);
            }
            catch (IOException)
            {
                // 目录项 flush 失败不回滚已落盘的数据：文件内容的原子性仍由文件系统保证。
            }
        }
    }

    /// <summary>HRESULT 低 16 位就是 Win32 错误码（HRESULT_FROM_WIN32 的构造方式）。</summary>
    private static CommitOutcome FromException(Exception ex) => (ex.HResult & 0xFFFF) switch
    {
        0x20 or 0x21 => CommitOutcome.DestinationLocked, // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
        0x05 => CommitOutcome.AccessDenied,
        0x27 or 0x70 => CommitOutcome.DiskFull,          // ERROR_HANDLE_DISK_FULL / ERROR_DISK_FULL
        0x11 => CommitOutcome.CrossVolume,               // ERROR_NOT_SAME_DEVICE
        _ => CommitOutcome.Failed,
    };

    /// <summary>文件名 → entryId。格式不符返回 false（这类文件同样按孤儿处理）。</summary>
    private static bool TryParseEntryId(ReadOnlySpan<char> fileName, out long entryId)
    {
        entryId = 0;
        var dot = fileName.IndexOf('.');
        return dot > 0
            && long.TryParse(fileName[..dot], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out entryId);
    }

    /// <summary>
    /// E3-01 要求断言与运行时检查双写。这里只用运行时检查：<c>Debug.Assert</c> 在 .NET 上失败即
    /// <c>FailFast</c>，会让"违反不变量"这条分支无法被自检覆盖，而且 Release 下它根本不存在。
    /// 运行时检查在两种配置下都生效，覆盖了断言的全部职责。
    /// </summary>
    private static void Require(bool condition, in CommitState state, string rule)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"违反落盘不变量「{rule}」；状态快照：{Describe(state)}");
        }
    }

    /// <summary>快照里可能含任意文件名，先做日志安全化再拼。</summary>
    private static string Describe(in CommitState s) =>
        $"temp={PathGuard.SanitizeForLog(s.TempPath)}, dst={PathGuard.SanitizeForLog(s.DestinationPath)}, "
        + $"expected={s.ExpectedSize}, actual={s.ActualSize}, durable={s.TempDurable}, "
        + $"versionAdvanced={s.VersionAdvanced}";
}
