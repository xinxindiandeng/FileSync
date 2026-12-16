using FileSync.Core;
using FileSync.Engine;
using FileSync.Scanner;
using FileSync.Storage;

namespace FileSync.Host;

/// <summary>
/// serve 侧的索引自刷新（P0-1）：FSW 事件 → 400 ms 去抖 → 整树重扫落库 → 重建快照。
/// 快照用引用交换，连接 handler 读 <see cref="Current"/> 永远拿到完整的一份，不会被扫描卡住。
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

    private readonly IndexStore _store;
    private readonly FolderRow _folder;
    private readonly ulong _deviceId;
    private readonly string _dbPath;
    private readonly string? _configPath;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly FswWatcher _watcher = new();
    private readonly HashSet<string> _pendingDeletes = new(StringComparer.Ordinal);
    private readonly Task _loop;
    private IDisposable? _subscription;
    private IndexSnapshot _current;
    private bool _disposed;

    public ServeIndexRefresher(
        IndexStore store,
        FolderRow folder,
        ulong deviceId,
        string dbPath,
        string? configPath,
        IndexSnapshot initial)
    {
        _store = store;
        _folder = folder;
        _deviceId = deviceId;
        _dbPath = dbPath;
        _configPath = configPath;
        _current = initial;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>当前快照。刷新过程中仍返回旧的完整快照 —— 陈旧不致命，"半份"才致命。</summary>
    public IndexSnapshot Current => Volatile.Read(ref _current);

    /// <summary>开始监视同步根。监视失败只降级为"不自动刷新"，不阻止 serve 继续服务。</summary>
    public void Start()
    {
        try
        {
            _subscription = _watcher.Start(_folder.LocalPath, OnEvent, _ => Signal());
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or ArgumentException)
        {
            ConsoleOut.Error($"索引自动刷新未启用（监视 {_folder.LocalPath} 失败）：{ex.Message}");
        }
    }

    /// <summary>
    /// FSW 事件只做两件事：删除类事件记下相对路径（扫描**不会**推墓碑，见 ScanIngestor「只做 upsert」），
    /// 其余触发一轮扫描。
    /// <c>ponytail:</c> 删除的可靠性来自 FSW 事件；缓冲区溢出时丢的删除会一直留在索引里，
    /// 直到手动 <c>--delete</c>。USN 增量上线后由它兜底。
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

                // 带墓碑：删除也要靠它传给对端。
                var next = await IndexSnapshot.BuildAsync(
                        _store,
                        _folder,
                        new BlockMapProvider(_store),
                        ct,
                        includeTombstones: true,
                        failures: new FailureStore(_store))
                    .ConfigureAwait(false);

                Volatile.Write(ref _current, next);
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
