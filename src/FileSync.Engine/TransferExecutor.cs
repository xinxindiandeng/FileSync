using System.Buffers;
using System.Buffers.Binary;
using FileSync.Core;
using FileSync.Storage;
using FileSync.Transport;

namespace FileSync.Engine;

/// <summary>
/// 一个可代的块来源（ENGN 与 TRAN 的接缝）。Engine 不认识 <c>BlockRequest</c>/<c>BlockData</c>
/// （那是协议形状），只知道"给我一个对端的第 N 块，期望 hash 是这个"。
/// 这样执行器的用例可以用内存替身跑完，不需要 socket。
/// </summary>
public interface IBlockSource
{
    /// <summary>这个来源对应哪个设备。计划里按 <see cref="DeviceId"/> 选源。</summary>
    DeviceId Device { get; }

    /// <summary>取一块。失败必须是 <see cref="BlockFetchResult"/>，不要抛（除非取消）。</summary>
    ValueTask<BlockFetchResult> FetchAsync(
        string folderId,
        string path,
        int blockIndex,
        BlockHash expected,
        CancellationToken ct);
}

/// <summary>执行参数。<see cref="Root"/> 是接收侧的同步根绝对路径。</summary>
public sealed record TransferOptions(string Root, int ParallelPerFile = 8, int SourcesPerBlock = 2)
{
    public const string TempDirectoryName = AtomicWriter.TempDirectoryName;
}

/// <summary>一条失败。<see cref="Status"/> 让调用方区分"该重取索引"（Unavailable）与"该等一会"（Timeout）。</summary>
public sealed record TransferFailure(string Path, BlockFetchStatus Status, string Detail);

/// <summary>一个文件的结果。<c>Committed</c> 为 false 时 <see cref="Failure"/> 必有值。</summary>
public sealed record TransferOutcome(TransferItem Item, bool Committed, long Bytes, int Blocks, TransferFailure? Failure);

/// <summary>一轮执行的总账。<see cref="Failures"/> 只列失败的，省得调用方每次过滤。</summary>
public sealed record TransferReport(
    IReadOnlyList<TransferOutcome> Files,
    long Bytes,
    int Blocks,
    IReadOnlyList<TransferFailure> Failures)
{
    public int CommittedCount
    {
        get
        {
            var count = 0;
            foreach (var file in Files)
            {
                if (file.Committed)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public static TransferReport Empty { get; } = new([], 0, 0, []);
}

/// <summary>
/// 传输编排的另一半（ENGN-M04）：**把字节搬到磁盘上**。
///
/// 每个文件走同一条流水线，顺序不可交换：
/// <code>
/// 1. 路径归一 + 校验（PathGuard）        ← 对端给的字符串一律不可信
/// 2. 同目录临时文件（PartWriter）        ← 同卷才能原子改名（I2-09）
/// 3. 并发取块（≤ ParallelPerFile）       ← 每块到货先验 hash 再写
/// 4. IsComplete（覆盖完整 + 已 flush）   ← 少一块都不提交
/// 5. 设 mtime → AtomicWriter.Commit      ← 时间戳在提交前设，避免提交后失败留下"新内容旧时间"
/// </code>
///
/// **换源**：一块失败换下一个未降权的来源（最多 <see cref="TransferOptions.SourcesPerBlock"/> 个）。
/// 同一来源连续 3 次 <c>Unavailable</c>/<c>Timeout</c> → 降权 60 s。
/// 这不是容错装饰：一个正在被大文件写入的 peer 会让整个文件夹卡在同一个块上。
/// </summary>
public sealed class TransferExecutor
{
    /// <summary>连续失败多少次开始降权。</summary>
    public const int StrikesBeforePenalty = 3;

    /// <summary>降权时长。</summary>
    public static readonly TimeSpan PenaltyDuration = TimeSpan.FromSeconds(60);

    private readonly IReadOnlyDictionary<DeviceId, IBlockSource> _sources;
    private readonly TransferOptions _options;
    private readonly TimeProvider _clock;
    private readonly Dictionary<DeviceId, int> _strikes = [];
    private readonly Dictionary<DeviceId, long> _penalizedUntil = [];

    /// <summary>失败计数与降权表的互斥。取块是并发的，而这两个字典是共享的。</summary>
    private readonly Lock _stateGate = new();

    /// <summary>
    /// 本轮在 <c>FlushFileBuffers</c> 上花掉的总毫秒（各文件累加）。
    ///
    /// 存在的理由：这个数**必须能单独报出来**，否则"1 GiB 用了 10.5 s"会被当成协议慢。
    /// 实测这台机上 256 MiB 写进页缓存 54 ms、落盘 2351 ms —— 用户付的是后者，
    /// 而这部分与复制次数、CRC、并发度**全都无关**。没有这个数，B6 的优化就没法和
    /// "磁盘耐久性"这只手区分开，只能靠猜。
    /// </summary>
    public long FlushMs { get; private set; }

    public TransferExecutor(
        IReadOnlyDictionary<DeviceId, IBlockSource> sources,
        TransferOptions options,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Root);

        _sources = sources;
        _options = options;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// 按计划执行。**单条失败不中断整轮**（与 <c>ENGN-M01</c> 的"单步失败记 journal 后继续"一致）：
    /// 一个被占用的文件不该让 999 个正常文件都传不过去。
    /// </summary>
    public async ValueTask<TransferReport> ExecuteAsync(TransferPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (plan.IsEmpty)
        {
            return TransferReport.Empty;
        }

        var outcomes = new List<TransferOutcome>(plan.Files.Count);
        var totalBytes = 0L;
        var totalBlocks = 0;

        foreach (var planned in plan.Files)
        {
            ct.ThrowIfCancellationRequested();

            TransferOutcome outcome;
            try
            {
                outcome = await TransferFileAsync(plan.FolderId, planned, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 用户取消必须中止整轮。
                throw;
            }
            catch (Exception ex)
            {
                // 单条失败不中断整轮（本方法承诺）：未归类的 I/O 异常也只落到这一条文件上。
                outcome = Fail(planned.Item, 0, BlockFetchStatus.PeerError, ex.Message, path: planned.Item.Path);
            }

            outcomes.Add(outcome);

            if (outcome.Committed)
            {
                totalBytes += outcome.Bytes;
                totalBlocks += outcome.Blocks;
            }
        }

        var failures = new List<TransferFailure>();
        foreach (var outcome in outcomes)
        {
            if (outcome.Failure is { } failure)
            {
                failures.Add(failure);
            }
        }

        return new TransferReport(outcomes, totalBytes, totalBlocks, failures);
    }

    /// <summary>
    /// 把一批相对目录在磁盘上建出来（含空目录）。
    ///
    /// 为什么单独一步：文件的父目录是**写文件的副作用**，空目录没有任何文件会触发它 ——
    /// 不补这一步，接收侧的索引里有 <c>empty/</c>、磁盘上却没有，
    /// 下一次本地扫描会把这条目录判成"已删除"，然后（等删除传播上线后）把对端的也删掉。
    /// 这个 bug 不会在文件内容上留下任何痕迹，只会在"目录莫名消失"时被用户发现。
    ///
    /// 路径一律过 <see cref="PathGuard"/>：对端给的目录名同样是不可信输入。
    /// </summary>
    public int EnsureDirectories(IEnumerable<string> relativePaths)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);

        var created = 0;
        Span<char> scratch = stackalloc char[PathGuard.MaxTotalChars];
        foreach (var path in relativePaths)
        {
            if (!PathGuard.TryNormalize(path, scratch, out var written))
            {
                continue;
            }

            var full = PathGuard.Join(_options.Root, scratch[..written]);
            if (!PathGuard.IsWithinRoot(_options.Root, full)
                || PathRealizer.HasReparsePointInChain(_options.Root, scratch[..written], out _)
                || Directory.Exists(full))
            {
                continue;
            }

            try
            {
                Directory.CreateDirectory(full);
                created++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 一个目录建不出来不该让整轮 pull 中断（ExecuteAsync 承诺"单条失败不中断"）：
                // 该目录下的文件会各自失败并记进 failures，比整轮 abort 更容易定位。
            }
        }

        return created;
    }

    private async ValueTask<TransferOutcome> TransferFileAsync(string folderId, PlannedFile planned, CancellationToken ct)
    {
        var item = planned.Item;

        Span<char> scratch = stackalloc char[PathGuard.MaxTotalChars];
        if (!PathGuard.TryNormalize(item.Path, scratch, out var written))
        {
            return Fail(item, 0, BlockFetchStatus.PeerError, "对端路径不合法", path: item.Path);
        }

        var relative = scratch[..written].ToString();
        var full = PathGuard.Join(_options.Root, relative);

        // 防穿越的第二道闸：归一化只能挡住 ".."，挡不住 "根目录被替换成 junction"。
        if (!PathGuard.IsWithinRoot(_options.Root, full))
        {
            return Fail(item, 0, BlockFetchStatus.PeerError, "路径逃出同步根", path: item.Path);
        }

        // 第三道闸：逐段看真实属性。字符串层放行"根内的链接指向根外"，只有这里能发现。
        if (PathRealizer.HasReparsePointInChain(_options.Root, relative.AsSpan(), out var reparse))
        {
            return Fail(
                item,
                0,
                BlockFetchStatus.PeerError,
                $"路径含重解析点，拒绝写入：{PathGuard.SanitizeForLog(reparse)}",
                path: item.Path);
        }

        // 临时文件也落在根内：__fsync_tmp__ 被换成链接时，整条传输都不能开始。
        if (PathRealizer.HasReparsePointInChain(_options.Root, TransferOptions.TempDirectoryName, out var tempOffender))
        {
            return Fail(
                item,
                0,
                BlockFetchStatus.PeerError,
                $"临时目录含重解析点，拒绝写入：{PathGuard.SanitizeForLog(tempOffender)}",
                path: item.Path);
        }

        var parent = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(parent))
        {
            return Fail(item, 0, BlockFetchStatus.PeerError, "无法确定父目录", path: item.Path);
        }

        if (!Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
        }

        // 临时文件名由**内容指纹**推导（P0-3）：同一份内容的下一次尝试必然落到同一个 .part 上，
        // 这才有"按块索引续传"可言。内容一变名字就变，两份内容绝不会混进一个文件。
        var tempPath = Path.Join(
            _options.Root,
            TransferOptions.TempDirectoryName,
            AtomicWriter.ResumePrefix + Fingerprint(item) + ".part");
        var tempDir = Path.GetDirectoryName(tempPath)!;
        if (!Directory.Exists(tempDir))
        {
            Directory.CreateDirectory(tempDir);
        }

        var fetched = 0;

        // 上次中断留下的半成品：逐块算哈希，只有对得上的块才有资格跳过。
        // 必须在打开 writer 之前做 —— PartWriter 用 FileShare.None，它开着的时候读不了这个文件。
        var resumed = VerifyResumed(tempPath, item);

        PartWriter writer;
        try
        {
            writer = await PartWriter.OpenAsync(tempPath, item.Size, ct, resume: resumed is not null).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSharingViolation(ex))
        {
            // 名字是确定的 → 另一路拉取（常驻 watch + 手动 pull、调度器 + CLI）可能正在写同一个 .part。
            // 退回一次性名字：这一轮放弃续传，但"同时两路拉取"不能因此变成一条失败（旧 GUID 名字的行为）。
            tempPath = Path.Join(tempDir, AtomicWriter.ResumePrefix + Guid.NewGuid().ToString("N") + ".part");
            resumed = null;
            writer = await PartWriter.OpenAsync(tempPath, item.Size, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 预分配（B5）把"磁盘写不下"提前到打开临时文件时暴露 —— 这是好事，
            // 但**必须是单条失败**：ExecuteAsync 的注释承诺"一个被占用的文件不该让 999 个正常文件都传不过去"，
            // 而那个循环里没有兜底 try。这里把 I/O 异常按 Win32 码归类（磁盘满 / 拒绝访问 / 其它）。
            TryDelete(tempPath);
            var code = Errors.FromIo(ex.HResult & 0xFFFF);
            return Fail(item, 0, BlockFetchStatus.PeerError, $"创建临时文件失败：{Errors.Describe(code)}", path: item.Path);
        }

        var wanted = item.Wanted;
        if (resumed is { Length: > 0 })
        {
            var have = new HashSet<int>(resumed);
            foreach (var index in resumed)
            {
                writer.MarkCovered(item.Blocks[index].Offset, item.Blocks[index].Size);
            }

            var missing = new List<int>(item.Wanted.Length);
            foreach (var index in item.Wanted)
            {
                if (!have.Contains(index))
                {
                    missing.Add(index);
                }
            }

            wanted = missing.ToArray();
        }

        var fetchedBytes = 0L;
        foreach (var index in wanted)
        {
            fetchedBytes += item.Blocks[index].Size;
        }

        try
        {
            if (wanted.Length > 0)
            {
                var failure = await FetchAllAsync(folderId, planned, wanted, writer, ct).ConfigureAwait(false);
                if (failure is not null)
                {
                    // **不删 .part**：留着的每一块都校验过，下次会话按块索引续传，不重传。
                    return new TransferOutcome(item, false, 0, fetched, failure);
                }

                fetched = wanted.Length;
            }

            if (!writer.CompleteCoverage())
            {
                return Fail(item, 0, BlockFetchStatus.PeerError, "覆盖不完整，拒绝提交", path: item.Path);
            }
        }
        finally
        {
            // **必须在提交之前关句柄**：PartWriter 用 FileShare.None 打开临时文件，
            // 不关就 File.Replace → ERROR_SHARING_VIOLATION，表现成"提交失败：DestinationLocked"。
            // 这一条是实测出来的，不是推断出来的。
            // 落盘耗时在关句柄之前收账：flush 发生在最后一块写完的那一刻，不是提交时。
            FlushMs += writer.FlushMs;
            writer.Dispose();
        }

        // mtime 必须在提交之前设：提交之后再设失败，就留下"新内容 + 旧时间"，
        // 而这个组合会被下一次扫描判成"内容变了"。
        FileTimes.TrySetLastWriteUtc(tempPath, item.MtimeUtcTicks);

        var commit = await AtomicWriter.CommitAsync(tempPath, full, ct).ConfigureAwait(false);
        if (commit != CommitOutcome.Committed)
        {
            // 同样不删：DestinationLocked 是"稍后重试"，重试时整份内容已在 .part 里，只需再提交一次。
            return Fail(item, 0, BlockFetchStatus.PeerError, $"提交失败：{commit}", path: item.Path);
        }

        if (item.MtimeUtcTicks > 0)
        {
            FileTimes.TrySetLastWriteUtc(full, item.MtimeUtcTicks);
        }

        // 检查与写入之间仍有竞态：落盘后对句柄再核一次，确认没被中途换到根外。
        if (!CommittedUnderRoot(full, out var reason))
        {
            return Fail(item, 0, BlockFetchStatus.PeerError, reason, path: item.Path);
        }

        return new TransferOutcome(item, true, fetchedBytes, fetched, null);
    }

    /// <summary>
    /// 共享冲突（ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION）：文件被另一个进程占着。
    /// 与 <see cref="AtomicWriter"/> 的 <c>FromException</c> 同一套判据（HRESULT 低 16 位即 Win32 码）。
    /// </summary>
    private static bool IsSharingViolation(Exception ex) => (ex.HResult & 0xFFFF) is 0x20 or 0x21;

    /// <summary>
    /// 续传指纹（P0-3）：相对路径 + 长度 + 全部块哈希。
    ///
    /// 为什么用内容而不是 entryId：<see cref="TransferItem"/> 里没有 entryId（计划只关心"要哪些块"），
    /// 而内容指纹恰好是**更强的条件**——同一份内容才值得续传，换了内容就该重来。
    /// 取摘要前 8 字节：16 个十六进制字符够避免同目录内撞名，再长只会让文件名难读。
    /// </summary>
    private static string Fingerprint(TransferItem item)
    {
        using var hasher = new BlockHasher();
        Span<byte> scratch = stackalloc byte[BlockHash.SizeBytes];

        hasher.Append(System.Text.Encoding.UTF8.GetBytes(item.Path));
        BinaryPrimitives.WriteInt64LittleEndian(scratch, item.Size);
        hasher.Append(scratch[..sizeof(long)]);

        foreach (var block in item.Blocks)
        {
            block.Hash.WriteTo(scratch);
            hasher.Append(scratch);
        }

        var hash = hasher.Finish();
        hash.WriteTo(scratch);
        return Convert.ToHexString(scratch[..8]);
    }

    /// <summary>
    /// 校验上次中断留下的 .part：逐块算哈希，对得上的块返回下标。
    ///
    /// 崩溃前写了一半的块哈希对不上，会被重新取 —— 这就是**不需要单独持久化位图**的原因：
    /// 字节自己就是位图，代价是续传时把已有内容读一遍（本地顺序读，比重新走网络便宜一个数量级）。
    /// 返回 null 表示不可复用（不存在 / 长度不符 / 打不开）。
    /// ponytail: 每次续传都重算整份哈希；文件大到 10 GB 级（≈10 s CPU）时再改成
    /// "块完成即写一行位图到 .part 尾部"。
    /// </summary>
    private static int[]? VerifyResumed(string tempPath, TransferItem item)
    {
        try
        {
            var info = new FileInfo(tempPath);
            if (!info.Exists || info.Length != item.Size)
            {
                return null;
            }

            var maxBlock = 1;
            foreach (var block in item.Blocks)
            {
                maxBlock = Math.Max(maxBlock, block.Size);
            }

            var verified = new List<int>(item.Blocks.Count);
            var buffer = ArrayPool<byte>.Shared.Rent(maxBlock);

            try
            {
                using var handle = File.OpenHandle(
                    tempPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                for (var index = 0; index < item.Blocks.Count; index++)
                {
                    var block = item.Blocks[index];
                    if (block.Size <= 0)
                    {
                        continue;
                    }

                    var read = RandomAccess.Read(handle, buffer.AsSpan(0, block.Size), block.Offset);
                    if (read == block.Size && BlockHasher.Compute(buffer.AsSpan(0, block.Size)) == block.Hash)
                    {
                        verified.Add(index);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return verified.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 并发取块。<paramref name="wanted"/> 是本轮**真正要取**的块下标（续传后会小于
    /// <see cref="TransferItem.Wanted"/>：校验通过的块已经在磁盘上了）。
    /// 返回第一个失败（有失败就不再等其余的 —— 但仍在途的块必须等完，否则句柄会泄漏）。
    /// </summary>
    private async ValueTask<TransferFailure?> FetchAllAsync(
        string folderId,
        PlannedFile planned,
        int[] wanted,
        PartWriter writer,
        CancellationToken ct)
    {
        var item = planned.Item;
        var gate = new SemaphoreSlim(_options.ParallelPerFile, _options.ParallelPerFile);
        var writeLock = new SemaphoreSlim(1, 1);
        var failures = new List<TransferFailure>();
        var tasks = new List<Task>(wanted.Length);

        try
        {
            foreach (var index in wanted)
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                tasks.Add(FetchOneAsync(index));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消可能发生在派发阶段：已启动的取块任务用同一个 ct 会很快结束，
            // 必须等它们收尾（释放 PartWriter 句柄）再抛，否则会留下未观察的 Task。
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 首个异常就是取消本身，不改变结论。
            }

            throw;
        }
        finally
        {
            gate.Dispose();
            writeLock.Dispose();
        }

        return failures.Count == 0 ? null : failures[0];

        async Task FetchOneAsync(int index)
        {
            try
            {
                var result = await FetchBlockAsync(folderId, planned, index, ct).ConfigureAwait(false);
                if (!result.IsOk)
                {
                    // 多个取块任务并发：List 不是线程安全的，失败路径共用一把短锁。
                    lock (failures)
                    {
                        failures.Add(new TransferFailure(
                            item.Path,
                            result.Status,
                            $"块 {index} 取失败（{result.Status}）"));
                    }

                    return;
                }

                var payload = result.Payload!;
                try
                {
                    // PartWriter 不是线程安全的：按 offset 的乱序写必须串行化，
                    // 否则两条 WriteAtAsync 会同时改 _ranges 区间表。
                    await writeLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await writer.WriteAtAsync(item.Blocks[index].Offset, payload.Data, index, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        writeLock.Release();
                    }
                }
                finally
                {
                    payload.Dispose();
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>
    /// 取一块，失败换源。返回最后一个失败结果（全源都试过之后）。
    /// 换源顺序：计划里的源 → 其余未降权的源（按 <see cref="DeviceId"/> 稳定排序，保证可复现）。
    /// </summary>
    private async ValueTask<BlockFetchResult> FetchBlockAsync(
        string folderId,
        PlannedFile planned,
        int blockIndex,
        CancellationToken ct)
    {
        var block = planned.Item.Blocks[blockIndex];
        var tried = new List<DeviceId>(_options.SourcesPerBlock);
        tried.Add(planned.Source);

        var last = BlockFetchResult.Fail(BlockFetchStatus.PeerError);

        for (var attempt = 0; attempt < _options.SourcesPerBlock; attempt++)
        {
            var device = attempt == 0 ? planned.Source : PickFallback(tried);
            if (device is null)
            {
                break;
            }

            tried.Add(device.Value);
            if (!_sources.TryGetValue(device.Value, out var source))
            {
                continue;
            }

            var result = await source
                .FetchAsync(folderId, planned.Item.Path, blockIndex, block.Hash, ct)
                .ConfigureAwait(false);

            Record(device.Value, result.Status);

            if (result.IsOk)
            {
                return result;
            }

            last = result;
            if (result.Status == BlockFetchStatus.Unavailable)
            {
                // 索引过期：换源也不会改变"这块在对方那里没有了这个事实"，直接交回上层重取索引。
                return result;
            }

            if (result.Status == BlockFetchStatus.Cancelled)
            {
                ct.ThrowIfCancellationRequested();
                return result;
            }
        }

        return last;
    }

    /// <summary>挑一个没试过、且不在降权期的源。没有就返回 null（不猜）。</summary>
    private DeviceId? PickFallback(List<DeviceId> tried)
    {
        var now = _clock.GetTimestamp();
        DeviceId? best = null;

        lock (_stateGate)
        {
            foreach (var device in _sources.Keys)
            {
                if (tried.Contains(device))
                {
                    continue;
                }

                if (_penalizedUntil.TryGetValue(device, out var until) && _clock.GetElapsedTime(until, now) < TimeSpan.Zero)
                {
                    continue;
                }

                if (best is null || Compare(device, best.Value) < 0)
                {
                    best = device;
                }
            }
        }

        return best;
    }

    /// <summary>
    /// 稳定的设备序。<see cref="DeviceId"/> 是 record struct，没有 IComparable；
    /// 这里按四个 64 位字依次比较 —— 只为"同一进程内换源顺序可复现"，不是安全排序。
    /// </summary>
    private static int Compare(DeviceId left, DeviceId right)
    {
        var c = left.W0.CompareTo(right.W0);
        if (c != 0)
        {
            return c;
        }

        c = left.W1.CompareTo(right.W1);
        if (c != 0)
        {
            return c;
        }

        c = left.W2.CompareTo(right.W2);
        return c != 0 ? c : left.W3.CompareTo(right.W3);
    }

    /// <summary>失败计数与降权。成功会清掉计数（连续失败才降权，偶发一次不算）。</summary>
    private void Record(DeviceId device, BlockFetchStatus status)
    {
        if (status is not (BlockFetchStatus.Ok or BlockFetchStatus.Unavailable or BlockFetchStatus.Timeout or BlockFetchStatus.PeerError))
        {
            return;
        }

        lock (_stateGate)
        {
            if (status == BlockFetchStatus.Ok)
            {
                _strikes[device] = 0;
                return;
            }

            var strikes = _strikes.TryGetValue(device, out var current) ? current + 1 : 1;
            _strikes[device] = strikes;

            if (strikes >= StrikesBeforePenalty)
            {
                _penalizedUntil[device] = _clock.GetTimestamp() + (long)(PenaltyDuration.TotalSeconds * _clock.TimestampFrequency);
                _strikes[device] = 0;
            }
        }
    }

    private static TransferOutcome Fail(TransferItem item, int blocks, BlockFetchStatus status, string detail, string path) =>
        new(item, false, 0, blocks, new TransferFailure(path, status, detail));

    /// <summary>句柄层复核：提交后的真实路径必须仍在根内。失败不删文件（可能已覆盖根外的既有内容）。</summary>
    private bool CommittedUnderRoot(string full, out string detail)
    {
        try
        {
            // GetFinalPathNameByHandleW 是 Windows 专属；Linux/macOS 上调用会 DllNotFoundException，
            // 让每一次写入都以 PeerError 收场（审计 §59）。Unix 没有等价的“句柄→最终路径”API，
            // 这里退回词法检查；链接逃逸由写入前的 HasReparsePointInChain 负责（Unix 上符号链接
            // 同样带 ReparsePoint 属性）。
            if (!OperatingSystem.IsWindows())
            {
                if (!PathRealizer.EnsureUnderRoot(_options.Root, Path.GetFullPath(full)))
                {
                    detail = $"提交后落点在根外：{PathGuard.SanitizeForLog(full)}";
                    return false;
                }

                detail = string.Empty;
                return true;
            }

            using var handle = File.OpenHandle(
                full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var finalPath = PathRealizer.GetFinalPath(handle);
            if (!PathRealizer.EnsureUnderRoot(_options.Root, finalPath))
            {
                detail = $"提交后落点在根外：{PathGuard.SanitizeForLog(finalPath)}";
                return false;
            }

            detail = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathSecurityException)
        {
            detail = $"提交后无法复核落点：{ex.GetType().Name}";
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉就留着：SweepOrphans 会在下次启动清掉，不该因为一个临时文件让整次同步失败。
        }
    }
}
