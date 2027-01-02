using FileSync.Core;
using FileSync.Engine;
using FileSync.Scanner;
using FileSync.Storage;

namespace FileSync.Host;

/// <summary>
/// serve 侧的索引自刷新（P0-1）：FSW 事件 → 400 ms 去抖 → 整树重扫落库 → 重建快照。
/// 快照用引用交换，连接 handler 读 <see cref="Current"/> 永远拿到完整的一份，不会被扫描卡住。
///
/// 每发布一份快照就 <see cref="Seq"/> +1 并唤醒所有等待方：客户端的长轮询（<c>IndexWatch</c>）
/// 靠这一个序号把"远端什么时候变了"变成事件级通知，而不是等下一个轮询间隔。
///
/// 一轮 = 扫描落库 + 删除核对（<see cref="SweepMissingAsync"/>）+ 重建快照。启动时主动跑一轮
/// （见 <see cref="Start"/>），所以"serve 停机期间的增删"也会被这一轮补上，不必等下一次文件事件。
///
/// <c>ponytail:</c> 这里每轮跑 <see cref="FullScanner"/> 而不是 USN 增量：先把"改完文件对端能看见"
/// 闭环。已知上限：大目录（10 万级）一轮全扫要数百 ms～数秒，事件密集时会持续占一个线程；
/// 实测不够快再换增量扫描（USN 会话在 <c>FileSync.Scanner</c> 已有）。
/// </summary>
internal sealed class ServeIndexRefresher : IDisposable
{
    /// <summary>安静这么久才扫：避免扫到"写了一半"的文件，也把批量保存合并成一轮。</summary>
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromMilliseconds(400);

    /// <summary>连续失败时的退避，防止根目录不可用时循环空转。</summary>
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 没有删除/溢出信号时，最迟多久做一次"按磁盘事实核对删除"。
    ///
    /// 核对是一条 <c>File/Directory.Exists</c>／条目，10 万条目就是 10 万次 stat —— 而它**每一轮
    /// 刷新都要再走一遍整树快照**（<see cref="SweepMissingAsync"/> 自己建一份不带块表的快照）。
    /// 每保存一个文件都付这份钱是不必要的：幽灵条目只可能由"删除没被看见"产生，而正常删除有
    /// FSW 事件、事件丢失有 <see cref="OnWatcherFault"/> 的溢出回调。这条 5 分钟只是给
    /// "文件系统安静地不报删除事件"（个别网络盘/挂载）留的兜底，不是主判据。
    ///
    /// <c>ponytail:</c> 5 分钟是"延迟可忍受"与"10 万次 stat 的频率"之间的取舍，没有实测最优值；
    /// 真要更快，正确做法是换 USN 增量（`FileSync.Scanner` 的 `UsnSession` 已有），而不是把这个数字调小。
    /// </summary>
    private static readonly TimeSpan SweepBackstop = TimeSpan.FromMinutes(5);

    private readonly IndexStore _store;
    private readonly FolderRow _folder;
    private readonly ulong _deviceId;
    private readonly string _dbPath;
    private readonly string? _configPath;
    private readonly bool _allowDelete;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly FswWatcher _watcher = new();
    private readonly HashSet<string> _pendingDeletes = new(StringComparer.Ordinal);
    private readonly Task _loop;
    private IDisposable? _subscription;

    /// <summary>下一轮必须做一次"按磁盘事实核对删除"（启动第一轮 / 监视器报错之后）。</summary>
    private bool _sweepWanted = true;

    /// <summary>上次核对完成的时刻（<see cref="Environment.TickCount64"/>，毫秒）。</summary>
    private long _lastSweepAt;

    /// <summary>快照 + 它的序号，**同一次原子读**。分两次读会错配：发送端先读快照再读序号，
    /// 中间发布一次，发出去的索引就会带着下一个序号 —— 客户端于是把"没拉到的改动"当成基线，永远收不到通知。</summary>
    private VersionedIndex _current;
    private long _seq = 1;

    /// <summary>
    /// "快照变了"的信号源。每发布一次快照就换一个新的 TCS 并唤醒旧的 —— 用"换而不是 Reset"
    /// 是为了没有丢失唤醒的窗口：等的一方先抓任务再复查序号，两种交错都不会睡过一整轮。
    /// </summary>
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;

    /// <param name="allowDelete">
    /// 本根是否允许把"磁盘上没了"写成墓碑。与 <c>--delete</c> 同一道闸（receiveOnly / authority 从端），
    /// 否则镜像副本的本地删除会被当成事实传给所有设备 —— 那正是 <c>Authority</c> 存在的理由。
    /// 启动时算一次：这两条都是"改配置要重启"的配置项，服务期间不会变。
    /// </param>
    public ServeIndexRefresher(
        IndexStore store,
        FolderRow folder,
        ulong deviceId,
        string dbPath,
        string? configPath,
        IndexSnapshot initial,
        bool allowDelete = true)
    {
        _store = store;
        _folder = folder;
        _deviceId = deviceId;
        _dbPath = dbPath;
        _configPath = configPath;
        _allowDelete = allowDelete;
        _current = new VersionedIndex(initial, 1);
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>当前快照。刷新过程中仍返回旧的完整快照 —— 陈旧不致命，"半份"才致命。</summary>
    public IndexSnapshot Current => Volatile.Read(ref _current).Snapshot;

    /// <summary>当前快照与它的序号（同一版）。发索引帧时必须用这个，别分别读两次。</summary>
    public VersionedIndex CurrentVersioned => Volatile.Read(ref _current);

    /// <summary>快照序号：每发布一份新快照 +1。客户端拿它做"我看到的索引是哪一版"的比对基准。</summary>
    public long Seq => Volatile.Read(ref _seq);

    /// <summary>
    /// 等到快照序号偏离 <paramref name="knownSeq"/>（返回 true），或等满 <paramref name="max"/>（返回 false）。
    ///
    /// 这就是"拉模型上的推送"：客户端在 <c>IndexWatch</c> 里报出已知序号，服务端在这里挂住，
    /// 索引一变立刻回 —— 发现延迟从"一个轮询间隔"降到"一次信号"。
    /// </summary>
    public async ValueTask<bool> WaitForChangeAsync(long knownSeq, TimeSpan max, CancellationToken ct)
    {
        if (Seq != knownSeq)
        {
            return true;
        }

        if (max <= TimeSpan.Zero)
        {
            return false;
        }

        // 先抓任务再复查序号：抓取与发布交错时，要么复查命中，要么抓到的是"即将被唤醒的那个"。
        var signal = Volatile.Read(ref _changed).Task;
        if (Seq != knownSeq)
        {
            return true;
        }

        try
        {
            var winner = await Task.WhenAny(signal, Task.Delay(max, ct)).ConfigureAwait(false);
            return winner == signal;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>发布新快照并唤醒等待方。序号先加再唤醒：被唤醒的一方必须能看见新序号。</summary>
    private void Publish(IndexSnapshot next)
    {
        var seq = Interlocked.Increment(ref _seq);
        Volatile.Write(ref _current, new VersionedIndex(next, seq));
        Interlocked.Exchange(
                ref _changed,
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();
    }

    /// <summary>索引快照与它对应的序号（发布时一起写入，读取时一起读出）。
    /// 用引用类型是为了 <see cref="Volatile"/> 的原子换引用；每次发布一个对象，代价可忽略。</summary>
    public sealed record VersionedIndex(IndexSnapshot Snapshot, long Seq);

    /// <summary>开始监视同步根。监视失败只降级为"不自动刷新"，不阻止 serve 继续服务。</summary>
    public void Start()
    {
        try
        {
            _subscription = _watcher.Start(_folder.LocalPath, OnEvent, OnWatcherFault);
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or ArgumentException)
        {
            ConsoleOut.Error($"索引自动刷新未启用（监视 {_folder.LocalPath} 失败）：{ex.Message}");
        }

        // 启动即对账：索引可能停在"上次 serve 退出那一刻"，而停机期间的增删不会留下任何 FSW 事件。
        // 主动唤醒一轮，让新增靠扫描、删除靠扫描后的磁盘核对补齐 —— 否则停机期间删掉的文件
        // 会作为幽灵条目永远留在索引里（对端每次都要不到它的块）。
        Signal();
    }

    /// <summary>
    /// FSW 事件只做两件事：删除类事件记下相对路径（扫描**不会**推墓碑，见 ScanIngestor「只做 upsert」），
    /// 其余触发一轮扫描。
    /// 删除意图走这里只是"快"：事件丢了（缓冲区溢出、停机期间的删除）由每轮扫描后的
    /// <see cref="SweepMissingAsync"/> 按磁盘事实兜底，所以这里丢一条不再等于索引永远错下去。
    /// </summary>
    private void OnEvent(ChangeEvent change)
    {
        if (change.Kind is ChangeKind.Deleted or ChangeKind.Renamed)
        {
            var dead = change.Kind == ChangeKind.Renamed ? change.OldName : change.Name;
            if (!string.IsNullOrEmpty(dead))
            {
                lock (_pendingDeletes)
                {
                    _pendingDeletes.Add(dead);
                }
            }
        }

        Signal();
    }

    /// <summary>
    /// 监视器自己报错（典型：内部缓冲区溢出丢了事件）。**这里丢掉的是"哪些条目被删了"这个信息**
    /// （<see cref="OnEvent"/> 没被调用），所以下一轮必须按磁盘事实补一遍删除核对 —— 否则
    /// 溢出的那个窗口里的删除会变成永久幽灵条目。只丢一条事件不会有这条回调，那种情况由
    /// <see cref="SweepBackstop"/> 兜底。
    /// </summary>
    private void OnWatcherFault(Exception ex)
    {
        _sweepWanted = true;
        ConsoleOut.Error($"文件监视报错，下一轮将按磁盘事实核对删除：{ex.GetType().Name}: {ex.Message}");
        Signal();
    }

    /// <summary>
    /// 这一轮要不要做删除核对。**不是每轮都做**：核对本身要再建一份整树快照并逐条 stat，
    /// 而"保存一个文件"这种最常见的刷新根本不会产生幽灵条目（幽灵来自删除）。
    /// </summary>
    /// <param name="wanted">启动第一轮 / 监视器报错之后置位，核对成功后由调用方清掉。</param>
    /// <param name="sinceLastSweepMs">距上次核对完成的毫秒数。</param>
    internal static bool SweepDue(bool wanted, long sinceLastSweepMs) =>
        wanted || sinceLastSweepMs >= (long)SweepBackstop.TotalMilliseconds;

    private void Signal()
    {
        try
        {
            // 满了就说明已经有一轮排队，合并不丢信息。
            // 不能用 CurrentCount 先查后 Release：FSW 是多线程回调，两个线程同时通过检查时
            // 第二次 Release 会抛 SemaphoreFullException（上限 1），异常直接落在线程池回调上。
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(ct).ConfigureAwait(false);
                await Task.Delay(DebounceWindow, ct).ConfigureAwait(false);

                // 去抖窗口里又来了事件：只扫一次。
                while (_wake.Wait(0))
                {
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                var writer = new EntryBatchWriter(_store, _folder.Id);
                var ingestor = new ScanIngestor(_store, writer, _folder.RootEntryId, _deviceId);
                var summary = await new FullScanner()
                    .ScanAsync(_folder.LocalPath, ingestor, ct)
                    .ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);

                // 扫描只 upsert；删除意图来自 FSW 事件，逐条写墓碑（目录走整棵子树）。
                // 复用 --delete 的同一套判定（receiveOnly / authority / 幂等），不另写一份规则。
                string[] dead;
                lock (_pendingDeletes)
                {
                    dead = [.. _pendingDeletes];
                    _pendingDeletes.Clear();
                }

                foreach (var relative in dead)
                {
                    try
                    {
                        var code = await PeerCommand.DeleteAsync(
                                new PeerDeleteRequest(relative, _folder.Id, _folder.LocalPath, _dbPath, _configPath, false), ct)
                            .ConfigureAwait(false);
                        // 3 = 索引里没有这条（创建后又被删掉、还没扫到）；
                        // 8 = 磁盘上又出现了（编辑器"删了重建"的保存方式）：此时不能写墓碑，否则会把新文件判死。
                        if (code is not 0 and not 3 and not 8)
                        {
                            ConsoleOut.Error($"删除未落库：{PathGuard.SanitizeForLog(relative)}（exit {code}）");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // 删不掉的放回清单等下一轮：FSW 是删除意图的**唯一**来源，
                        // 在这里丢掉就再没有第二次机会（清单已在上面 Clear 过）。
                        lock (_pendingDeletes)
                        {
                            _pendingDeletes.Add(relative);
                        }

                        ConsoleOut.Error($"删除失败，稍后重试：{PathGuard.SanitizeForLog(relative)}（{ex.Message}）");
                    }
                }

                // 扫完之后按**磁盘事实**补删除：FSW 是删除意图的正常来源，但它会丢事件
                // （缓冲区溢出、serve 停机、网络盘不报事件）。丢了就再没有第二次机会，
                // 索引里会留下"磁盘上已经不存在的"幽灵条目。
                //
                // **但不必每轮都做**：核对要再建一份整树快照并逐条 stat，而每次保存文件都会触发一轮刷新。
                // 只在"真的可能产生幽灵"时做：启动第一轮、监视器报错之后、或兜底间隔到了。
                if (_allowDelete
                    && summary.SkippedDirectories == 0
                    && SweepDue(_sweepWanted, Environment.TickCount64 - _lastSweepAt))
                {
                    await SweepMissingAsync(ct).ConfigureAwait(false);

                    // 只有**成功**才清标记：抛异常时留给下一轮重试，吞掉就等于把一次溢出永久合并进索引。
                    _sweepWanted = false;
                    _lastSweepAt = Environment.TickCount64;
                }

                // 带墓碑：删除也要靠它传给对端。
                var next = await IndexSnapshot.BuildAsync(
                        _store,
                        _folder,
                        new BlockMapProvider(_store),
                        ct,
                        includeTombstones: true,
                        failures: new FailureStore(_store))
                    .ConfigureAwait(false);

                Publish(next);
                var stats = ingestor.Stats;
                ConsoleOut.Line(
                    $"索引已刷新：文件 {summary.Files}，新增 {stats.Added} / 更新 {stats.Updated} / 移动 {stats.Moved}");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // 一轮失败不影响下一轮：下次保存会再触发；这里只报，不退出。
                ConsoleOut.Error($"索引自动刷新失败：{ex.GetType().Name}: {ex.Message}");
                try
                {
                    await Task.Delay(FailureBackoff, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// 把"索引里有、磁盘上没有"的条目写成墓碑（补 FSW 丢掉的删除）。
    ///
    /// 判据是**磁盘事实**（逐条 <c>File/Directory.Exists</c>），不是"这轮扫描没产出它"：
    /// 后者与"这个目录没读权限"无法区分，一次 ACL 故障就会变成"全盘删除同步到所有设备"。
    /// 这条界限由调用方守 —— 只有 <c>SkippedDirectories == 0</c>（扫描完整）时才走到这里。
    /// 目录连同整棵子树写墓碑，理由同 <c>--delete</c>：只写目录行会让子行"活着"，下一轮又被当成新增推回来。
    /// </summary>
    /// <returns>本次写入的墓碑数（0 表示索引与磁盘一致）。</returns>
    private async ValueTask<int> SweepMissingAsync(CancellationToken ct)
    {
        var live = await IndexSnapshot
            .BuildAsync(_store, _folder, provider: null, ct)
            .ConfigureAwait(false);
        var root = _folder.LocalPath;
        var written = 0;

        // 目录先做：子树一次处理完，下面的文件循环对已墓碑的行是幂等空转（返回 false 不计数）。
        foreach (var dir in live.Directories)
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(PathGuard.Join(root, dir.Path)))
            {
                continue;
            }

            written += await _store.MarkDeletedSubtreeAsync(dir.Row.Id, _deviceId, ct).ConfigureAwait(false);
        }

        foreach (var file in live.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(PathGuard.Join(root, file.Path)))
            {
                continue;
            }

            // 版本必须前进，否则墓碑与被它覆盖的版本相等，对端判 Equal，删除永远传不出去。
            // 与 --delete 同一套编码，不另写一份。
            var bumped = FileVersion.TryDecode(file.Row.Version, out var version)
                ? FileVersion.Encode(new FileVersion(version.Vector.Increment(_deviceId), version.MtimeUtcTicks))
                : FileVersion.Encode(new FileVersion(VersionVector.Empty, 0));

            if (await _store.MarkDeletedAsync(file.Row.Id, bumped, ct).ConfigureAwait(false))
            {
                written++;
            }
        }

        if (written > 0)
        {
            ConsoleOut.Line($"索引核对：磁盘上已不存在的 {written} 条 → 已写墓碑（删除会传播给对端）");
        }

        return written;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _subscription?.Dispose();
        _watcher.Dispose();

        // 扫描可能正在跑：最多等 2 s。等到就干净退出，等不到就让进程收尾（服务本身已结束）。
        // 故意不 Dispose _cts/_wake：超时后循环仍在用它们，释放会抛 ObjectDisposedException。
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 取消导致的异常，忽略。
        }
    }
}
