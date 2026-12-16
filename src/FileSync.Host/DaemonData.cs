using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using FileSync.Core;
using FileSync.Core.Diagnostics;
using FileSync.Engine;
using FileSync.Ipc;
using FileSync.Scanner;
using FileSync.Storage;

namespace FileSync.Host;

/// <summary>
/// daemon 的真实数据源（HOST-M02）：配置 + 索引库，而不是硬编码的演示对象。
///
/// 它回答的问题只有两类：
///   1. 现在磁盘上有什么（文件夹、文件数、失败项、冲突及两侧证据）；
///   2. 用户刚点的那一下做了什么（暂停/恢复/重扫/裁决/设置）。
///
/// **不伪造的东西**：传输速率、今日流量、对端握手延迟、事件历史。
/// 这些在当前实现里没有真实来源，硬填 0 或假数字比留空更糟 —— UI 会以为"同步在跑"。
/// 事件只保留本进程生命周期内的环形缓冲，重启即空；这是诚实边界，不是遗漏。
///
/// 单连接约束：所有索引读写都经 <c>_dbGate</c> 串行化。重扫另开一条连接
/// （与 CLI 的行为一致），否则一次全量扫描会把状态查询堵在门外几十秒。
/// </summary>
public sealed class DaemonData : IAsyncDisposable
{
    private const string DaemonVersion = "0.1.0-demo";

    private readonly IndexStore _store;
    private readonly FolderStore _folders;
    private readonly ConflictStore _conflicts;
    private readonly FailureStore _failures;
    private readonly SemaphoreSlim _dbGate = new(1, 1);
    private readonly SemaphoreSlim _configGate = new(1, 1);
    private readonly object _eventGate = new();
    private readonly object _stateGate = new();

    /// <summary>
    /// 远端预览会话缓存：<c>deviceId → 一条已握手的连接 + 对端索引</c>。
    ///
    /// 为什么缓存连接而不是文件内容：实测（§45.3）一轮远端预览的耗时几乎全在拨号和
    /// 下载整份索引，取块本身可以忽略。缓存内容会引入"看到的是旧文件"的新问题；
    /// 缓存连接只省掉固定成本，读到的字节仍然来自对端当前的磁盘。
    /// </summary>
    private readonly object _remoteGate = new();
    private readonly Dictionary<string, RemoteSessionSlot> _remoteSessions = new(StringComparer.Ordinal);

    private readonly List<EventDto> _events = [];
    private readonly List<EventDto> _pendingEvents = [];
    private readonly HashSet<string> _scanning = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FolderWatch> _watches = new(StringComparer.Ordinal);

    /// <summary>
    /// 每个文件夹一份"在途工作"的取消源：暂停/移除时取消，恢复时换新的。
    /// 暂停原来只停调度，已经在跑的 <c>PullAsync</c> 会继续把对端内容写进本地 ——
    /// 用户点了"暂停"，文件却还在变（审计 §66.2）。
    /// </summary>
    private readonly Dictionary<string, CancellationTokenSource> _folderWork = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _workSignal = new(0, int.MaxValue);
    private readonly string _configPath;
    private readonly string _dbPath;
    private readonly ulong _deviceShort;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;

    /// <summary>连续失败、恢复条数这类"用户看不到但排障要看"的量。</summary>
    private readonly IMetrics _metrics = HostDiagnostics.Metrics;
    private AppConfig _config;
    private long _seq;
    private string? _conflictSignature;
    private JournalScheduler? _scheduler;
    private CancellationTokenSource? _backgroundCts;
    private Task? _backgroundTask;
    private bool _disposed;

    private DaemonData(
        AppConfig config,
        string configPath,
        string dbPath,
        IndexStore store,
        ulong deviceShort)
    {
        _config = config;
        _configPath = configPath;
        _dbPath = dbPath;
        _store = store;
        _deviceShort = deviceShort;
        _folders = new FolderStore(store);
        _conflicts = new ConflictStore(store);
        _failures = new FailureStore(store);

        AddEvent("info", "daemon", $"服务已启动，索引库 {dbPath}");
    }

    public string DbPath => _dbPath;

    public string ConfigPath => _configPath;

    /// <summary>打开配置与索引。配置缺失时按 HOST-M03 生成默认并落盘。</summary>
    public static async ValueTask<DaemonData> OpenAsync(
        string? configPath,
        string? dbPath,
        CancellationToken ct)
    {
        var path = string.IsNullOrWhiteSpace(configPath) ? ConfigLoader.DefaultPath : configPath;
        var config = await ConfigLoader.LoadAsync(path, ct).ConfigureAwait(false);
        var db = string.IsNullOrWhiteSpace(dbPath)
            ? ConfigLoader.ResolveDbPath(config, path)
            : Path.GetFullPath(dbPath);

        var directory = Path.GetDirectoryName(db);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var store = IndexStore.Open(db);
        try
        {
            store.Migrate();
        }
        catch
        {
            store.Dispose();
            throw;
        }

        var shortId = DeviceId.TryParse(config.Device.Id, out var identity) ? identity.Short : 1;
        return new DaemonData(config, path, db, store, shortId);
    }

    /// <summary>全局单调序号。事件与推送共用，客户端才能统一去重。</summary>
    public long NextSeq() => Interlocked.Increment(ref _seq);

    /// <summary>状态与文件夹列表一起取：两者共享同一轮查询，避免每秒重复读库。</summary>
    public async ValueTask<DaemonSnapshot> SnapshotAsync(CancellationToken ct)
    {
        var config = _config;
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = new List<FolderDto>(config.Folders.Length);
            var pending = 0;
            var conflicts = 0;
            var failed = 0;

            foreach (var folder in config.Folders)
            {
                var item = await LoadFolderAsync(folder, ct).ConfigureAwait(false);
                list.Add(item.Dto);
                pending += item.Pending;
                conflicts += item.Conflicts;
                failed += item.Dto.Failures;
            }

            var status = new StatusDto(
                DaemonVersion,
                (int)(DateTimeOffset.Now - _startedAt).TotalSeconds,
                "running",
                config.Folders.Length,
                pending,
                0,
                conflicts,
                failed,
                0);

            return new DaemonSnapshot(status, [.. list]);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async ValueTask<StatusDto> StatusAsync(CancellationToken ct) =>
        (await SnapshotAsync(ct).ConfigureAwait(false)).Status;

    public async ValueTask<FolderDto[]> FoldersAsync(CancellationToken ct) =>
        (await SnapshotAsync(ct).ConfigureAwait(false)).Folders;

    public async ValueTask<FolderDetailDto> FolderAsync(string id, CancellationToken ct)
    {
        var folder = FindFolder(id);
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var item = await LoadFolderAsync(folder, ct).ConfigureAwait(false);
            return new FolderDetailDto(item.Dto, Unreadable: item.Failures.Pending,
                Quarantined: item.Failures.Quarantined, Skipped: item.Failures.Skipped);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async ValueTask<PageDto<FailureDto>> FailuresAsync(string id, CancellationToken ct)
    {
        var folder = FindFolder(id);
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rows = await _failures
                .ListAsync(folder.Id, state: null, limit: 200, ct)
                .ConfigureAwait(false);
            var items = rows.Select(ToFailure).ToArray();
            return new PageDto<FailureDto>(items, null);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    /// <summary>文件页一次最多 500 行：够看，又不至于把整棵树塞进一帧 IPC。</summary>
    private const int FileListLimit = 500;

    /// <summary>
    /// 预览的**总量**预算（<c>preview.maxBytes</c>，默认 256 KiB，可配）。
    /// 单页装多少由帧约束决定（<see cref="PreviewPager.MaxPageBytes"/>），界面按页续取。
    /// </summary>
    private int PreviewMaxBytes => _config.Preview.MaxBytes;

    /// <summary>
    /// 单页的上限：老接口（整份返回）不能超过一帧，所以按单页预算收口。
    /// 新接口（<c>files.preview.page</c>）逐页取，不受这条限制。
    /// </summary>
    private int PreviewFirstPageBytes => Math.Min(PreviewMaxBytes, PreviewPager.MaxPageBytes);

    /// <summary>
    /// 比较的两侧共用一个响应帧，所以每侧只能拿"整帧预算的一半再打点折"：
    /// 最坏转义 2× 时 240 KiB × 2 侧 × 2 = 960 KiB，仍在一帧之内。
    /// 拿 <see cref="PreviewMaxBytes"/> 直接当每侧上限，两个 256 KiB 的换行密集文件就会被
    /// 判成"超过帧上限"——那是配置说得太大，不是文件有问题。
    /// </summary>
    private int CompareSideBytes => Math.Min(PreviewMaxBytes, 240 * 1024);

    /// <summary>
    /// 分段对比单侧能读多大。32 MiB ≈ 40 万行日志；<see cref="DiffLimit.MaxLines"/>（20 万行）
    /// 会先拦住，所以这个值只是"读盘之前"的第一道闸，不承担行数语义。
    /// </summary>
    private const int DiffMaxSideBytes = 32 * 1024 * 1024;

    public async ValueTask<FileListResultDto> FilesAsync(string id, CancellationToken ct)
    {
        var folder = FindFolder(id);
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 多取一条只为判断"是否还有更多"，不额外查一次 count。
            var rows = await _store.ListFilesAsync(folder.Id, FileListLimit + 1, ct).ConfigureAwait(false);
            var truncated = rows.Count > FileListLimit;
            var items = rows
                .Take(FileListLimit)
                .Select(r => new FileItemDto(r.RelativePath, r.Size, FromTicks(r.MtimeUtc)))
                .ToArray();
            return new FileListResultDto(items, truncated);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public ValueTask<FilePreviewDto> PreviewFileAsync(FileReadDto request, CancellationToken ct) =>
        ReadPreviewAsync(FindFolder(request.FolderId), request.RelativePath, PreviewFirstPageBytes, ct);

    /// <summary>
    /// 分页预览：界面按 <c>Next</c> 续取，直到 <c>Next == Size</c> 或 <c>Truncated</c>。
    /// 只读，不进索引、不生成版本快照（与整份预览语义一致）。
    /// </summary>
    public ValueTask<PreviewPageDto> PreviewPageAsync(PreviewPageRequestDto request, CancellationToken ct)
    {
        var (full, rel) = ResolvePreviewTarget(request.FolderId, request.RelativePath);

        return PreviewReader.ReadPageAsync(
            new PreviewReadRequest(
                full,
                rel,
                request.Offset,
                request.Length,
                PreviewMaxBytes,
                request.Token ?? string.Empty,
                request.AlignToLine,
                request.WindowStart),
            ct);
    }

    /// <summary>
    /// 按行定位：只算偏移，不读内容。界面拿到 <c>Offset</c> 后再走 <see cref="PreviewPageAsync"/>，
    /// 两条路共用同一份路径校验（<see cref="ResolvePreviewTarget"/>），不会一处放了行、另一处漏。
    /// </summary>
    public ValueTask<PreviewSeekDto> PreviewSeekAsync(PreviewSeekRequestDto request, CancellationToken ct)
    {
        var (full, rel) = ResolvePreviewTarget(request.FolderId, request.RelativePath);
        return PreviewLocator.SeekAsync(full, rel, request.Line, ct);
    }

    /// <summary>把"文件夹 + 相对路径"解析成一个可以打开的绝对路径。越界/非法一律 FS-4004。</summary>
    private (string Full, string Rel) ResolvePreviewTarget(string folderId, string relativePath)
    {
        var folder = FindFolder(folderId);
        var rel = (relativePath ?? string.Empty).Replace('\\', '/');
        if (PathGuard.Check(rel) != PathCheck.Ok)
        {
            throw new IpcFaultException("FS-4004", "相对路径不合法");
        }

        return (PathGuard.Join(folder.Path, rel), rel);
    }

    /// <summary>
    /// 远端目录树：复用/建立一条会话，读一份索引。
    /// **每次建树都重新拨号**（<c>fresh: true</c>）：用户点了设备名就该看到对端当前的样子，
    /// 而不是几分钟前的快照；紧接着的预览会复用这条新连接，固定成本只付一次。
    /// </summary>
    public ValueTask<RemoteTreeDto> RemoteTreeAsync(RemoteDeviceRefDto request, CancellationToken ct)
    {
        var peer = FindPeer(request.DeviceId);
        if (peer is null)
        {
            return ValueTask.FromResult(
                new RemoteTreeDto(false, "设备不存在（先到「设备」页添加）", string.Empty, [], false));
        }

        return WithRemoteSessionAsync(
            peer,
            session => ValueTask.FromResult(session.ToTree()),
            message => new RemoteTreeDto(false, message, string.Empty, [], false),
            ct,
            fresh: true);
    }

    /// <summary>远端文本预览：远端只读，不落库、不做历史版本比较；连接在会话寿命内复用。</summary>
    public ValueTask<FilePreviewDto> RemotePreviewAsync(RemoteReadDto request, CancellationToken ct)
    {
        var rel = request.RelativePath ?? string.Empty;
        var peer = FindPeer(request.DeviceId);
        if (peer is null)
        {
            return ValueTask.FromResult(new FilePreviewDto(rel, 0, DateTimeOffset.MinValue, null, false, false,
                "设备不存在（先到「设备」页添加）"));
        }

        return WithRemoteSessionAsync(
            peer,
            session => session.PreviewAsync(rel, ct),
            message => new FilePreviewDto(rel, 0, DateTimeOffset.MinValue, null, false, false, message),
            ct);
    }

    /// <summary>
    /// 用一条会话完成一次远端操作；没有可用会话就拨号并下载索引。
    ///
    /// 同一设备的操作串行（<see cref="RemoteSessionSlot.Gate"/>）：一条连接上的块请求
    /// 虽然能并发，但"取整棵树/取一个文件"本身就是用户的一次点击；串行换来回收时
    /// 绝不会把正在用的连接拆掉，也少了一整层引用计数。
    /// </summary>
    private async ValueTask<T> WithRemoteSessionAsync<T>(
        PeerSection peer,
        Func<RemoteBrowser.Session, ValueTask<T>> use,
        Func<string, T> fail,
        CancellationToken ct,
        bool fresh = false)
    {
        var slot = RemoteSlot(peer.DeviceId);
        await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
        var keep = false;
        try
        {
            var now = Stopwatch.GetTimestamp();
            var address = peer.Address ?? string.Empty;

            if (fresh)
            {
                await DropRemoteSessionAsync(slot).ConfigureAwait(false);
            }
            else if (slot.Session is { } cached && !Reusable(slot, cached, address, now))
            {
                await DropRemoteSessionAsync(slot).ConfigureAwait(false);
            }

            var session = slot.Session;
            if (session is null)
            {
                var (opened, error) = await RemoteBrowser
                    .OpenAsync(peer, _config, _configPath, ct)
                    .ConfigureAwait(false);
                if (opened is null)
                {
                    return fail(error ?? "无法建立远端会话");
                }

                session = opened;
                slot.Session = opened;
                slot.Address = address;
                slot.Created = now;
            }

            slot.LastUsed = now;
            var result = await use(session).ConfigureAwait(false);
            keep = true;
            return result;
        }
        finally
        {
            slot.LastUsed = Stopwatch.GetTimestamp();

            // 老对端（没有 session-revalidate）或连接已断：这次用完就释放。
            // 复用只对"两端都能在会话内复核授权"生效，否则等于偷偷放宽吊销窗口。
            var session = slot.Session;
            try
            {
                if (!keep
                    || session is null
                    || !session.CanReuse
                    || !session.IsAlive)
                {
                    await DropRemoteSessionAsync(slot).ConfigureAwait(false);
                }
            }
            finally
            {
                slot.Gate.Release();
            }
        }
    }

    /// <summary>一条缓存的会话是否还能直接拿来用（地址没变、没超寿命、对端承诺复核）。</summary>
    private static bool Reusable(RemoteSessionSlot slot, RemoteBrowser.Session session, string address, long now) =>
        session.CanReuse
        && session.IsAlive
        && string.Equals(slot.Address, address, StringComparison.OrdinalIgnoreCase)
        && !RemoteSessionPolicy.Expired(slot.Created, slot.LastUsed, now);

    private RemoteSessionSlot RemoteSlot(string deviceId)
    {
        lock (_remoteGate)
        {
            if (!_remoteSessions.TryGetValue(deviceId, out var slot))
            {
                slot = new RemoteSessionSlot();
                _remoteSessions[deviceId] = slot;
            }

            return slot;
        }
    }

    private static async ValueTask DropRemoteSessionAsync(RemoteSessionSlot slot)
    {
        var session = slot.Session;
        slot.Session = null;
        if (session is not null)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>界面离开远端设备/切换设备时立刻释放（不等 30 s 空闲回收）。</summary>
    public async ValueTask CloseRemoteSessionAsync(string deviceId)
    {
        RemoteSessionSlot? slot;
        lock (_remoteGate)
        {
            _remoteSessions.TryGetValue(deviceId, out slot);
        }

        if (slot is null)
        {
            return;
        }

        await slot.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DropRemoteSessionAsync(slot).ConfigureAwait(false);
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>后台每秒调用一次：把空闲/超龄的会话断掉，别长期占着对端的连接槽。</summary>
    private async ValueTask SweepRemoteSessionsAsync()
    {
        RemoteSessionSlot[] slots;
        lock (_remoteGate)
        {
            if (_remoteSessions.Count == 0)
            {
                return;
            }

            slots = [.. _remoteSessions.Values];
        }

        foreach (var slot in slots)
        {
            if (slot.Session is null
                || !RemoteSessionPolicy.Expired(slot.Created, slot.LastUsed, Stopwatch.GetTimestamp())
                || !await slot.Gate.WaitAsync(0).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                // 拿到锁后复核：这一瞬间可能刚被一个用户操作刷新过。
                if (slot.Session is not null
                    && RemoteSessionPolicy.Expired(slot.Created, slot.LastUsed, Stopwatch.GetTimestamp()))
                {
                    await DropRemoteSessionAsync(slot).ConfigureAwait(false);
                }
            }
            finally
            {
                slot.Gate.Release();
            }
        }
    }

    private sealed class RemoteSessionSlot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public RemoteBrowser.Session? Session;

        /// <summary>建立这条会话时配置里的地址；地址改了就必须重拨。</summary>
        public string Address = string.Empty;

        /// <summary>会话建立时刻（单调）。用于绝对寿命上限。</summary>
        public long Created;

        /// <summary>最近一次使用时刻（单调）。用于空闲回收。</summary>
        public long LastUsed;
    }

    /// <summary>
    /// 与最近一份历史版本比较。版本库按"被覆盖的旧内容"生成快照，
    /// 所以没有快照就说明这个文件还没被同步覆盖过 —— 此时如实说明，而不是拿自己跟自己比。
    /// </summary>
    public async ValueTask<FileCompareDto> CompareFileAsync(FileReadDto request, CancellationToken ct)
    {
        var folder = FindFolder(request.FolderId);
        var local = await ReadPreviewAsync(folder, request.RelativePath, CompareSideBytes, ct).ConfigureAwait(false);
        if (local.Message is not null)
        {
            return new FileCompareDto(request.RelativePath, null, null, null, false, false, local.Message);
        }

        if (local.Binary)
        {
            return new FileCompareDto(request.RelativePath, null, null, null, true, false,
                "二进制文件不做文本比较");
        }

        var versions = await new Versioner(folder.Path)
            .ListAsync(folder.Id, request.RelativePath, ct)
            .ConfigureAwait(false);
        if (versions.Count == 0)
        {
            return new FileCompareDto(request.RelativePath, local.Text, null, null, false, false,
                "没有历史版本（文件还没被同步覆盖过），暂无可比较的另一侧");
        }

        var latest = versions[0];
        var old = await ReadTextAsync(latest.FullPath, CompareSideBytes, ct).ConfigureAwait(false);
        return new FileCompareDto(
            request.RelativePath,
            local.Text,
            old.Text,
            latest.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            old.Binary,
            local.Truncated || old.Truncated,
            old.Message);
    }

    /// <summary>
    /// 分段对比：服务端算行级差异，只把"改动块"按字节预算分页交给界面。
    /// <para>
    /// 旧 <see cref="CompareFileAsync"/> 把两侧全文塞进同一个 1 MiB 帧，所以每侧只能读 240 KiB，
    /// 超过就退化成"只比较了开头一部分"——**两个中等大小的文件根本没法比**。差异在服务端算，
    /// 线上跑的每次只是"这一段改动"，传输量与文件大小脱钩。（算法见 <see cref="BlockDiff"/>。）
    /// </para>
    /// <para>
    /// 零状态：每次请求重新读两侧文件、重算差异。翻 20 页就重算 20 次（3 万行约几十毫秒），
    /// 换来的是不需要会话、不需要失效、不需要清理 —— 与预览分页同一个取舍。
    /// </para>
    /// </summary>
    public async ValueTask<FileHunksDto> CompareHunksAsync(CompareHunksRequestDto request, CancellationToken ct)
    {
        var folder = FindFolder(request.FolderId);
        var rel = (request.RelativePath ?? string.Empty).Replace('\\', '/');
        if (PathGuard.Check(rel) != PathCheck.Ok)
        {
            throw new IpcFaultException("FS-4004", "相对路径不合法");
        }

        var current = await ReadTextAsync(PathGuard.Join(folder.Path, rel), DiffMaxSideBytes, ct)
            .ConfigureAwait(false);
        if (current.Message is not null || current.Binary || current.Truncated)
        {
            return TooLargeHunks(rel, current.Message
                ?? (current.Binary ? "二进制文件不做文本比较"
                    : $"文件超过 {DiffMaxSideBytes / (1024 * 1024)} MiB，暂不比较"));
        }

        var versions = await new Versioner(folder.Path)
            .ListAsync(folder.Id, rel, ct)
            .ConfigureAwait(false);
        if (versions.Count == 0)
        {
            return new FileHunksDto(rel, null, 0, 0, 0, 0, 0, [], false, false,
                "没有历史版本（文件还没被同步覆盖过），暂无可比较的另一侧");
        }

        var latest = versions[0];
        var old = await ReadTextAsync(latest.FullPath, DiffMaxSideBytes, ct).ConfigureAwait(false);
        if (old.Message is not null || old.Binary || old.Truncated || old.Text is null)
        {
            return TooLargeHunks(rel, old.Message
                ?? (old.Binary ? "历史版本是二进制文件，不做文本比较" : "历史版本超过比较上限"));
        }

        var oldLines = BlockDiff.SplitLines(old.Text);
        var newLines = BlockDiff.SplitLines(current.Text!);
        var diff = BlockDiff.Compute(oldLines, newLines, DiffLimit.Default);
        if (diff is null)
        {
            // 行数超界：报的是**行数**不是字节数，因为算法按行工作，上限就该说行。
            return TooLargeHunks(rel,
                $"行数超过比较上限（{DiffLimit.Default.MaxLines:N0} 行）：当前 {BlockDiff.LineCount(newLines):N0} 行、历史 {BlockDiff.LineCount(oldLines):N0} 行");
        }

        // 先切片再分页：切片把大块拆到「一帧装得下」的大小，分页把若干段凑成一页。
        // 顺序不能反 —— 反了就是"先按预算装一页，装不下再截断"，内容看不全。
        var budget = Math.Max(4 * 1024, PreviewMaxBytes);
        var changed = DiffPager.Segments(oldLines, newLines, DiffPager.Changed(diff.Blocks), budget);
        var total = changed.Count;
        var from = Math.Clamp(request.From, 0, total);
        var page = DiffPager.Page(
            oldLines,
            newLines,
            changed,
            from,
            request.Count > 0 ? request.Count : int.MaxValue,
            budget);

        return new FileHunksDto(
            rel,
            latest.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            BlockDiff.LineCount(oldLines),
            BlockDiff.LineCount(newLines),
            diff.ChangedLines,
            total,
            page.Next,
            page.Hunks.ToArray(),
            diff.GaveUp,
            false,
            diff.GaveUp
                ? "部分区域改动过于零碎，已按整段替换呈现（这不是最小差异，但没漏改）"
                : null);
    }

    private static FileHunksDto TooLargeHunks(string rel, string message) =>
        new(rel, null, 0, 0, 0, 0, 0, [], false, true, message);

    private async ValueTask<FilePreviewDto> ReadPreviewAsync(
        FolderSection folder,
        string relativePath,
        int maxBytes,
        CancellationToken ct)
    {
        var rel = (relativePath ?? string.Empty).Replace('\\', '/');
        if (PathGuard.Check(rel) != PathCheck.Ok)
        {
            return new FilePreviewDto(rel, 0, DateTimeOffset.MinValue, null, false, false, "相对路径不合法");
        }

        var read = await ReadTextAsync(PathGuard.Join(folder.Path, rel), maxBytes, ct).ConfigureAwait(false);
        return new FilePreviewDto(rel, read.Size, read.MtimeUtc, read.Text, read.Binary, read.Truncated, read.Message);
    }

    /// <summary>
    /// 最多读 <paramref name="maxBytes"/>；含 NUL 就当二进制（不猜编码、不塞乱码）。
    /// 打开时带 ReadWrite/Delete 共享，避免和正在跑的全量扫描抢文件。
    /// </summary>
    private async ValueTask<(string? Text, bool Binary, bool Truncated, long Size,
        DateTimeOffset MtimeUtc, string? Message)> ReadTextAsync(string fullPath, int maxBytes, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
            var size = stream.Length;
            var count = (int)Math.Min(size, maxBytes);

            // 256 KB 会直接进 LOH；预览每点一次都新分配就等于给 GC 送 Gen2（M1-07）。
            // 缓冲是请求内短命的，池化后归还即可，不需要动生命周期。
            var buffer = ArrayPool<byte>.Shared.Rent(count);
            try
            {
                await stream.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);

                var span = buffer.AsSpan(0, count);
                var binary = span[..Math.Min(count, 8 * 1024)].IndexOf((byte)0) >= 0;
                var text = binary ? null : Encoding.UTF8.GetString(span);
                if (text is not null && text.Length > 0 && text[0] == '\uFEFF')
                {
                    text = text[1..];
                }

                return (text, binary, size > count, size,
                    new DateTimeOffset(File.GetLastWriteTimeUtc(fullPath), TimeSpan.Zero), null);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or System.Security.SecurityException or ArgumentException)
        {
            return (null, false, false, 0, DateTimeOffset.MinValue, $"读取失败：{ex.GetType().Name}");
        }
    }

    /// <summary>暂停只影响调度：配置与索引各写一次，UI 立刻能看到，重启后仍然生效。</summary>
    public async ValueTask<CommandResultDto> PauseAsync(string id, CancellationToken ct)
    {
        var folder = FindFolder(id);
        await SetPausedAsync(folder.Id, paused: true, ct).ConfigureAwait(false);
        StopWatch(folder.Id);
        CancelFolderWork(folder.Id);
        AddEvent("info", folder.Label, "已暂停同步");
        return new CommandResultDto(true, "已暂停");
    }

    public async ValueTask<CommandResultDto> ResumeAsync(string id, CancellationToken ct)
    {
        var folder = FindFolder(id);
        await SetPausedAsync(folder.Id, paused: false, ct).ConfigureAwait(false);
        StartWatch(folder, CurrentBackgroundToken());
        RequestScan(folder.Id);
        AddEvent("info", folder.Label, "已恢复同步");
        return new CommandResultDto(true, "已恢复");
    }

    /// <summary>
    /// 触发一次全量扫描。**立刻返回**：扫描在独立连接上进行，进度查询不被它堵住。
    /// 命令只表示"已受理"，完成后由事件与下一次状态推送体现。
    /// </summary>
    public ValueTask<CommandResultDto> RescanAsync(string id, CancellationToken ct)
    {
        var folder = FindFolder(id);
        if (!TryBeginScan(folder.Id))
        {
            return ValueTask.FromResult(new CommandResultDto(false, "该文件夹正在扫描"));
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var added = await ScanFolderNowAsync(folder.Id, CancellationToken.None).ConfigureAwait(false);
                AddEvent("info", folder.Label, $"扫描完成，新增或更新 {added} 个条目");
            }
            catch (Exception ex)
            {
                // 后台任务的异常不能变成"无人观察的 Task 异常"，否则扫描会静默消失。
                AddEvent("error", folder.Label, $"扫描失败：{ex.Message}", "FS-1001");
            }
            finally
            {
                EndScan(folder.Id);
            }
        });

        return ValueTask.FromResult(new CommandResultDto(true, "已开始扫描"));
    }

    /// <summary>
    /// 同步扫完一个文件夹并返回落库新增数。自检用它把"配置 → 磁盘 → 索引"走成一条真链路，
    /// 也给后台重扫复用；不写控制台，daemon 的 stdout 只属于生命周期日志。
    /// </summary>
    public async ValueTask<long> ScanFolderNowAsync(string id, CancellationToken ct)
    {
        var folder = FindFolder(id);
        if (!Directory.Exists(folder.Path))
        {
            throw new StorageException($"目录不存在：{PathGuard.SanitizeForLog(folder.Path)}");
        }

        // 独立连接：与 CLI 的 --scan 同一行为，避免长扫描占住 daemon 的读连接。
        using var store = IndexStore.Open(_dbPath);
        store.Migrate();

        var folders = new FolderStore(store);
        var row = await folders
            .UpsertAsync(folder.Id, Label(folder), folder.Path, type: 0, blockPolicy: 0, ct)
            .ConfigureAwait(false);

        var writer = new EntryBatchWriter(store, row.Id);
        var ingestor = new ScanIngestor(store, writer, row.RootEntryId, _deviceShort);
        var summary = await new FullScanner().ScanAsync(folder.Path, ingestor, ct).ConfigureAwait(false);
        await writer.FlushAsync(ct).ConfigureAwait(false);

        return ingestor.Stats.Added + ingestor.Stats.Updated + ingestor.Stats.Moved;
    }

    public async ValueTask<ConflictDto[]> ConflictsAsync(CancellationToken ct)
    {
        var config = _config;
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rows = await _conflicts.ListAsync(null, includeResolved: false, ct).ConfigureAwait(false);
            return rows.Select(row => ToConflict(row, config)).ToArray();
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async ValueTask<ConflictExplainDto> ExplainAsync(string id, CancellationToken ct)
    {
        if (!long.TryParse(id, out var conflictId) || conflictId <= 0)
        {
            throw new IpcFaultException("FS-4004", $"冲突 id 不合法：{id}");
        }

        var config = _config;
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var row = await _conflicts.GetAsync(conflictId, ct).ConfigureAwait(false)
                      ?? throw new IpcFaultException("FS-5001", "冲突不存在或已被处理");
            var dto = ToConflict(row, config);
            return new ConflictExplainDto(dto.Local, dto.Remote, dto.Reason, dto.Suggestion);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    /// <summary>
    /// 裁决冲突。磁盘动作全部交给 <see cref="ConflictCommands"/>：
    /// 这里只做乐观并发校验（IfUnchanged）与结果播报。
    /// </summary>
    public async ValueTask<CommandResultDto> ResolveConflictAsync(
        ConflictResolveDto request,
        CancellationToken ct)
    {
        if (!long.TryParse(request.Id, out var conflictId) || conflictId <= 0)
        {
            return new CommandResultDto(false, "冲突 id 不合法");
        }

        var choice = request.Keep.ToLowerInvariant() switch
        {
            "local" => ConflictChoice.KeepLocal,
            "remote" => ConflictChoice.KeepRemote,
            "both" => ConflictChoice.KeepBoth,
            _ => (ConflictChoice?)null,
        };
        if (choice is null)
        {
            return new CommandResultDto(false, "未知的裁决选项");
        }

        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var row = await _conflicts.GetAsync(conflictId, ct).ConfigureAwait(false);
            if (row is null || row.Resolved)
            {
                return new CommandResultDto(false, "冲突不存在或已裁决（状态已变，请刷新）");
            }

            if (!string.Equals(Token(row), request.IfUnchanged, StringComparison.Ordinal))
            {
                return new CommandResultDto(false, "冲突状态已变化，请刷新后重试");
            }

            var commands = new ConflictCommands(
                _store,
                _deviceShort,
                versionStrategy: VersioningPolicy.Resolve(_config.Versioning));
            var resolved = await commands.ResolveAsync(conflictId, choice.Value, ct).ConfigureAwait(false);
            if (!resolved)
            {
                return new CommandResultDto(false, "文件缺失或状态已变，请刷新后重试");
            }

            AddEvent("info", "conflicts", $"冲突已裁决：{row.Path}（{choice.Value}）");
            return new CommandResultDto(true, "已提交裁决");
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public PeerDto[] Peers()
    {        var config = _config;
        return config.Peers
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new PeerDto(
                p.DeviceId,
                string.IsNullOrWhiteSpace(p.Name) ? p.DeviceId : p.Name,
                "offline",
                string.IsNullOrWhiteSpace(p.Address) ? "—" : p.Address,
                0,
                0,
                "—",
                DateTimeOffset.MinValue))
            .ToArray();
    }

    public async ValueTask<CommandResultDto> AddPeerAsync(PeerAddDto request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.DeviceId) || string.IsNullOrWhiteSpace(request.Fingerprint))
        {
            return new CommandResultDto(false, "设备 ID 与指纹不能为空");
        }

        await UpdateConfigAsync(
            cfg => cfg with
            {
                Peers = [.. cfg.Peers.Where(p => p.DeviceId != request.DeviceId),
                    new PeerSection
                    {
                        DeviceId = request.DeviceId,
                        Name = request.DeviceId,
                        Address = request.Address ?? string.Empty,
                        Fingerprint = request.Fingerprint,
                    }],
            },
            ct).ConfigureAwait(false);

        AddEvent("info", "peers", $"已添加设备 {request.DeviceId}，等待首次握手");
        return new CommandResultDto(true, "设备已添加");
    }

    /// <summary>
    /// 添加同步根。路径必须真实存在且未重复；成功后立刻开始监视与首次扫描，
    /// 不需要重启 daemon（与 ResumeAsync 同一条运行时接线）。
    /// </summary>
    public async ValueTask<CommandResultDto> AddFolderAsync(FolderAddDto request, CancellationToken ct)
    {
        // Explorer 的"复制文件地址"带引号，拖拽路径不带；统一剥掉再校验。
        var raw = request.Path?.Trim().Trim('"') ?? string.Empty;
        if (raw.Length == 0)
        {
            return new CommandResultDto(false, "路径不能为空");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or System.Security.SecurityException or IOException)
        {
            return new CommandResultDto(false, $"路径无效：{PathGuard.SanitizeForLog(raw)}");
        }

        if (!Directory.Exists(fullPath))
        {
            return new CommandResultDto(false, $"目录不存在：{PathGuard.SanitizeForLog(fullPath)}");
        }

        var duplicate = _config.Folders.FirstOrDefault(f =>
            string.Equals(NormalizePath(f.Path), fullPath, StringComparison.OrdinalIgnoreCase));
        if (duplicate is not null)
        {
            return new CommandResultDto(false, $"该目录已在同步列表中（{Label(duplicate)}）");
        }

        // id 跨次运行稳定（与 CLI --scan 同一派生规则）；同名叶子目录冲突时加序号。
        var baseId = IndexerCommand.DeriveFolderId(fullPath);
        var id = baseId;
        for (var n = 2; _config.Folders.Any(f => f.Id == id); n++)
        {
            id = $"{baseId}-{n}";
        }

        var section = new FolderSection { Id = id, Path = fullPath };
        await UpdateConfigAsync(cfg => cfg with { Folders = [.. cfg.Folders, section] }, ct).ConfigureAwait(false);

        StartWatch(section, CurrentBackgroundToken());
        RequestScan(section.Id);
        AddEvent("info", Label(section), $"已添加同步文件夹：{fullPath}");
        return new CommandResultDto(true, "文件夹已添加");
    }

    /// <summary>配置里的路径都是构造时校验过的绝对路径；这里兜底非法项，比较时不抛异常。</summary>
    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
            or NotSupportedException or System.Security.SecurityException)
        {
            return path;
        }
    }

    /// <summary>
    /// 移除同步根：停止监视、配置落盘、索引清空。**磁盘文件一律不动**，
    /// 回执文案里明确告知，避免"移除 = 删数据"的误解。
    /// </summary>
    public async ValueTask<CommandResultDto> RemoveFolderAsync(FolderRefDto request, CancellationToken ct)
    {
        var folder = _config.Folders.FirstOrDefault(f => f.Id == request.Id);
        if (folder is null)
        {
            return new CommandResultDto(false, "文件夹不存在");
        }

        StopWatch(folder.Id);
        await UpdateConfigAsync(
            cfg => cfg with { Folders = cfg.Folders.Where(f => f.Id != folder.Id).ToArray() },
            ct).ConfigureAwait(false);

        // 索引清理独立于配置：失败只留可再清理的孤儿行，不回滚"不再同步"这个用户意图。
        try
        {
            using var store = IndexStore.Open(_dbPath);
            store.Migrate();
            await new FolderStore(store).DeleteAsync(folder.Id, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AddEvent("warn", Label(folder), $"索引清理失败（配置已移除）：{ex.Message}", "FS-1001");
        }

        AddEvent("warning", Label(folder), $"已移除同步文件夹：{folder.Path}（磁盘文件未动）");
        return new CommandResultDto(true, "文件夹已移除（磁盘上的文件保留）");
    }

    public async ValueTask<CommandResultDto> RemovePeerAsync(PeerRemoveDto request, CancellationToken ct)
    {
        if (_config.Peers.All(p => p.DeviceId != request.DeviceId))
        {
            return new CommandResultDto(false, "设备不存在");
        }

        await UpdateConfigAsync(
            cfg => cfg with { Peers = cfg.Peers.Where(p => p.DeviceId != request.DeviceId).ToArray() },
            ct).ConfigureAwait(false);

        // 设备被删 = 这条会话再没有任何合法用途，立刻断掉（不等 30 s 空闲回收）。
        await CloseRemoteSessionAsync(request.DeviceId).ConfigureAwait(false);

        AddEvent("warning", "peers", $"已移除设备 {request.DeviceId}");
        return new CommandResultDto(true, "设备已移除");
    }

    public PageDto<EventDto> Events(EventQueryDto query)
    {
        // 事件里存的是**显示名**（label），客户端传的是文件夹 id：先按 id 解析出 label，
        // 同时保留"直接传 label"的匹配（手工调用/旧客户端）。以前直接拿 id 比 label，
        // 按文件夹筛选永远是空列表（审计 §66.2）。
        string? folderLabel = null;
        if (!string.IsNullOrEmpty(query.FolderId))
        {
            foreach (var section in _config.Folders)
            {
                if (string.Equals(section.Id, query.FolderId, StringComparison.OrdinalIgnoreCase))
                {
                    folderLabel = Label(section);
                    break;
                }
            }
        }

        lock (_eventGate)
        {
            var items = _events
                .Where(e => query.Since is null || e.Seq > query.Since)
                .Where(e => string.IsNullOrEmpty(query.Level) || e.Level == query.Level)
                .Where(e => string.IsNullOrEmpty(query.FolderId)
                    || e.Folder == query.FolderId
                    || (folderLabel is not null && e.Folder == folderLabel))
                .Take(Math.Clamp(query.Limit, 1, 500))
                .ToArray();
            return new PageDto<EventDto>(items, null);
        }
    }

    public SettingsDto Settings()
    {
        var config = _config;
        return new SettingsDto(
            AutoStart: false,
            CloseToTray: false,
            Language: "zh-CN",
            Theme: "system",
            Accent: "blue",
            Motion: "auto",
            ListenPort: config.Server.Port,
            LimitUpKbps: config.Limits.UpKbps,
            LimitDownKbps: config.Limits.DownKbps,
            IndexPath: _dbPath,
            LogLevel: "info",
            ConcurrentConnections: config.Limits.Connections,
            Version: DaemonVersion);
    }

    /// <summary>
    /// 只持久化 daemon 真正拥有的设置（端口/限速/并发/索引位置）。
    /// 主题、语言、托盘行为属于 UI 状态（HOST-M03 明确不写进配置），这里回执成功但不落盘。
    /// </summary>
    public async ValueTask<SettingsUpdateResultDto> UpdateSettingsAsync(
        SettingsPatchDto patch,
        CancellationToken ct)
    {
        var old = _config;
        var restart = false;

        if (patch.ListenPort is int port && (port is < 1 or > 65535))
        {
            return new SettingsUpdateResultDto(false, false, "端口必须在 1–65535 之间");
        }

        if (patch.ConcurrentConnections is int connections && (connections is < 1 or > 64))
        {
            return new SettingsUpdateResultDto(false, false, "并发连接数必须在 1–64 之间");
        }

        var next = old with
        {
            Server = old.Server with { Port = patch.ListenPort ?? old.Server.Port },
            Limits = old.Limits with
            {
                UpKbps = patch.LimitUpKbps ?? old.Limits.UpKbps,
                DownKbps = patch.LimitDownKbps ?? old.Limits.DownKbps,
                Connections = patch.ConcurrentConnections ?? old.Limits.Connections,
            },
            Index = string.IsNullOrWhiteSpace(patch.IndexPath)
                ? old.Index
                : old.Index with { File = patch.IndexPath },
        };

        restart = next.Server.Port != old.Server.Port
                  || !string.Equals(next.Index.File, old.Index.File, StringComparison.Ordinal);

        try
        {
            await UpdateConfigAsync(_ => next, ct).ConfigureAwait(false);
        }
        catch (ConfigException ex)
        {
            return new SettingsUpdateResultDto(false, false, ex.Message);
        }

        AddEvent("info", "settings", restart ? "设置已保存，部分设置需要重启服务" : "设置已保存");
        return new SettingsUpdateResultDto(true, restart, restart ? "已保存，部分设置需要重启服务" : "已保存");
    }

    /// <summary>导出真实摘要。不是"假动作"：内容来自当前配置与索引。</summary>
    public async ValueTask<DiagnosticsResultDto> ExportDiagnosticsAsync(CancellationToken ct)
    {
        var directory = Path.Join(Path.GetTempPath(), "fsync-diagnostics");
        Directory.CreateDirectory(directory);
        var path = Path.Join(directory, $"fsync-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

        var snapshot = await SnapshotAsync(ct).ConfigureAwait(false);
        var lines = new List<string>
        {
            $"导出时间：{DateTimeOffset.Now:O}",
            $"服务版本：{DaemonVersion}",
            $"配置：{_configPath}",
            $"索引库：{_dbPath}",
            $"文件夹：{snapshot.Status.Folders}，冲突：{snapshot.Status.Conflicts}，失败项：{snapshot.Status.FailedItems}",
            string.Empty,
            "— 文件夹 —",
        };
        lines.AddRange(snapshot.Folders.Select(f =>
            $"{f.Id} {f.Name} 文件 {f.Files} 字节 {f.TotalBytes} 待办 {f.Pending} 失败 {f.Failures} {f.State}"));

        lock (_eventGate)
        {
            lines.Add(string.Empty);
            lines.Add("— 最近事件（本进程）—");
            lines.AddRange(_events.Select(e => $"{e.At:HH:mm:ss} [{e.Level}] {e.Folder} {e.Message}"));
        }

        await File.WriteAllLinesAsync(path, lines, ct).ConfigureAwait(false);
        var info = new FileInfo(path);
        AddEvent("info", "diagnostics", $"诊断包已导出：{path}");
        return new DiagnosticsResultDto(path, info.Length);
    }

    /// <summary>每秒一次：只汇报"有没有新事件、冲突集合变没变"，不伪造进度。</summary>
    public async ValueTask<TickResult> TickAsync(CancellationToken ct)
    {
        EventDto[] produced;
        lock (_eventGate)
        {
            produced = [.. _pendingEvents];
            _pendingEvents.Clear();
        }

        var config = _config;
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rows = await _conflicts.ListAsync(null, includeResolved: false, ct).ConfigureAwait(false);
            var signature = string.Join('|', rows.Select(r => $"{r.Id}:{r.DetectedUtc}"));
            var changed = !string.Equals(signature, _conflictSignature, StringComparison.Ordinal);
            _conflictSignature = signature;

            return new TickResult(
                produced,
                changed,
                changed ? rows.Select(row => ToConflict(row, config)).ToArray() : []);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    /// <summary>
    /// 启动后台协调：本地变更（FSW）→ 去抖 → journal(Scan) → 扫描落库。
    ///
    /// 以**独立索引连接**跑 journal，避免后台写与 IPC 状态读抢同一条 SqliteConnection。
    /// 只处理 Scan：Push/Pull 还没有执行器，领走不结算会制造悬挂的 Inflight。
    /// 网络自动同步仍不在本方法内 —— 它需要先有对端地址/端口的确定契约。
    /// </summary>
    public void StartBackground(CancellationToken ct)
    {
        lock (_stateGate)
        {
            if (_disposed || _backgroundCts is not null)
            {
                return;
            }

            _backgroundCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = _backgroundCts.Token;
            _backgroundTask = Task.Run(() => RunBackgroundAsync(token), CancellationToken.None);
        }
    }

    private async Task RunBackgroundAsync(CancellationToken ct)
    {
        var loop = new RestartingLoop(HostDiagnostics.Log, _metrics);

        try
        {
            // 一次异常不再等于永久停摆：外层按 1s→30s 退避重跑，内层每次从干净状态重建
            // （新的索引连接、新的 scheduler、重新挂 watcher）。
            await loop.RunAsync("daemon", RunBackgroundOnceAsync, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_stateGate)
            {
                _scheduler = null;
            }
        }

        if (!ct.IsCancellationRequested)
        {
            AddEvent("warn", "daemon", $"后台同步已退出（累计重启 {loop.TotalRestarts} 次）", "FS-1001");
        }
    }

    /// <summary>
    /// 后台协调的"一轮"。正常返回只有一种情况：取消。抛异常则交给
    /// <see cref="RestartingLoop"/> 退避重跑 —— 所以这里**不要**吞异常。
    /// </summary>
    private async Task RunBackgroundOnceAsync(CancellationToken ct)
    {
        // 重启后旧 watcher 捕获的是上一轮的 scheduler（连接已随 using 释放）。
        // 不摘掉就会把变更投给一条坏连接；注册本身是幂等的，重来一遍即可。
        StopAllWatches();

        using var store = IndexStore.Open(_dbPath);
        store.Migrate();

        var journal = new JournalStore(store, HostDiagnostics.Log);
        var scheduler = new JournalScheduler(journal);
        var maintenanceFailures = new FailureStore(store, HostDiagnostics.Log);
        lock (_stateGate)
        {
            _scheduler = scheduler;
        }

        var recovered = await scheduler.RecoverAsync(ct).ConfigureAwait(false);
        _metrics.Observe("daemon.journal.recovered", recovered);

        if (recovered > 0)
        {
            AddEvent("warn", "daemon", $"恢复 {recovered} 条上次中断的任务");
            if (HostDiagnostics.Log.IsEnabled(LogLevel.Info))
            {
                HostDiagnostics.Log.Log(
                    LogEvents.IndexRecovered,
                    LogLevel.Info,
                    $"启动恢复：{recovered} 条 Inflight 任务退回 Pending",
                    [new LogField("recovered", recovered)]);
            }
        }

        // 启动即核对一次：离线期间的变更不会触发 FSW，但必须进索引。
        foreach (var folder in _config.Folders)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (folder.Paused)
            {
                continue;
            }

            StartWatch(folder, ct);
            if (await scheduler.ScheduleScanAsync(folder.Id, ct).ConfigureAwait(false))
            {
                _workSignal.Release();
            }
        }

        var nextMaintenance = Stopwatch.GetTimestamp();

        while (!ct.IsCancellationRequested)
        {
            if (Stopwatch.GetTimestamp() >= nextMaintenance)
            {
                nextMaintenance = Stopwatch.GetTimestamp()
                                  + (long)(DaemonMaintenance.Interval.TotalSeconds * Stopwatch.Frequency);
                await RunMaintenanceAsync(maintenanceFailures, journal, ct).ConfigureAwait(false);
            }

            var items = await scheduler.ClaimScansAsync(4, ct).ConfigureAwait(false);
            var pulls = await scheduler.ClaimPullsAsync(2, ct).ConfigureAwait(false);
            if (items.Count == 0 && pulls.Count == 0)
            {
                // 空闲这一秒顺手回收超龄/空闲的远端会话：它们只该在用户连续浏览时活着。
                await SweepRemoteSessionsAsync().ConfigureAwait(false);
                _ = await _workSignal.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                continue;
            }

            foreach (var item in items)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                await ExecuteScanAsync(scheduler, item, ct).ConfigureAwait(false);
            }

            foreach (var pull in pulls)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                await ExecutePullAsync(scheduler, pull, ct).ConfigureAwait(false);
            }
        }

    }

    /// <summary>启动先做一轮、之后每小时一轮：修剪版本库、清扫已解决失败记录、回收残留临时文件。</summary>
    private async ValueTask RunMaintenanceAsync(
        FailureStore failures,
        JournalStore journal,
        CancellationToken ct)
    {
        try
        {
            var live = await journal.ActiveEntryIdsAsync(ct).ConfigureAwait(false);
            var report = await DaemonMaintenance
                .RunAsync(_config, failures, live, TimeProvider.System, ct)
                .ConfigureAwait(false);
            if (report.Total > 0)
            {
                AddEvent(
                    "info",
                    "daemon",
                    $"周期维护：清理 {report.VersionsPruned} 个历史版本、{report.FailuresSwept} 条已解决失败记录、" +
                    $"{report.OrphansRemoved} 个残留临时文件");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StorageException)
        {
            AddEvent("warn", "daemon", $"周期维护未完成：{ex.Message}");
        }
    }

    private async ValueTask ExecuteScanAsync(
        JournalScheduler scheduler,
        JournalItem item,
        CancellationToken ct)
    {
        var folder = _config.Folders.FirstOrDefault(f => f.Id == item.FolderId);
        if (folder is null || folder.Paused)
        {
            if (folder is null && HostDiagnostics.Log.IsEnabled(LogLevel.Info))
            {
                HostDiagnostics.Log.Log(
                    LogEvents.FolderMissing,
                    LogLevel.Info,
                    $"journal 项 {item.Id} 属于已移除的文件夹 {item.FolderId}，直接结算",
                    [
                        new LogField("jobId", item.Id),
                        new LogField("folderId", item.FolderId),
                    ]);
            }

            await scheduler.SettleAsync(
                item,
                JournalState.Done,
                folder is null ? "文件夹已移除" : "已暂停",
                retryAfter: null,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (!TryBeginScan(folder.Id))
        {
            // 手动重扫正在跑：把 journal 项退回 Pending 并短延后，不叠第二遍扫描。
            await scheduler.SettleAsync(
                item,
                JournalState.Pending,
                "已有扫描在进行",
                TimeSpan.FromSeconds(1),
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        try
        {
            var changed = await ScanFolderNowAsync(folder.Id, ct).ConfigureAwait(false);
            await scheduler.SettleAsync(
                item,
                JournalState.Done,
                error: null,
                retryAfter: null,
                CancellationToken.None).ConfigureAwait(false);
            AddEvent(
                "info",
                Label(folder),
                changed > 0 ? $"自动扫描完成，更新 {changed} 个条目" : "自动扫描完成，无变化");

            // P0-2：扫描完顺手排一次网络同步。用 journal 去重，扫描频繁也不会叠出两条连接。
            await MaybeSchedulePullAsync(scheduler, folder).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 兜住所有非取消异常：漏掉一类就会让这项 journal 永远停在 Inflight
            // （领取只认 Pending），下一次 is not 重启就是"这个文件夹再也不自动扫"。
            var delay = JournalScheduler.NextDelay(item.Attempts, TimeProvider.System);
            await scheduler.SettleAsync(
                item,
                JournalState.Failed,
                ex.Message,
                delay,
                CancellationToken.None).ConfigureAwait(false);
            AddEvent("warn", Label(folder), $"自动扫描失败（第 {item.Attempts + 1} 次）：{ex.Message}", "FS-1001");
        }
        finally
        {
            EndScan(folder.Id);
        }
    }

    /// <summary>
    /// P0-2：把"从已配对对端拉取"排进 journal。没有可拨号的对端、文件夹不收、或已暂停时直接不排；
    /// 用户之后配置了对端，下一次扫描完成还会再调到这里，不需要重启。
    /// </summary>
    private async ValueTask MaybeSchedulePullAsync(JournalScheduler scheduler, FolderSection folder)
    {
        if (folder.Paused)
        {
            return;
        }

        if (!FolderModes.TryParse(folder.Mode, out var mode) || !mode.AllowsReceive())
        {
            return;
        }

        var dialable = _config.Peers.Any(p =>
            !string.IsNullOrWhiteSpace(p.Address) && !string.IsNullOrWhiteSpace(p.DeviceId));
        if (!dialable)
        {
            return;
        }

        if (await scheduler.SchedulePullAsync(folder.Id, CancellationToken.None).ConfigureAwait(false))
        {
            _workSignal.Release();
        }
    }

    /// <summary>
    /// 执行一轮自动同步：对该文件夹的每个可拨号对端跑一次 <c>--pull</c> 的同一套实现
    /// （<see cref="PeerCommand.PullAsync"/>），按对端汇总失败。
    ///
    /// 复用 CLI 通路而不是在守护进程里再写一份拉取逻辑：两个入口共用语义（删除保护、冲突、限速），
    /// 不会出现"命令行能拉、后台拉不了"的分叉。代价是每轮重新拨号、重新取索引 —— 对局域网可接受。
    /// </summary>
    private async ValueTask ExecutePullAsync(JournalScheduler scheduler, JournalItem item, CancellationToken ct)
    {
        // 调用方令牌与"本文件夹暂停令牌"合流：任一取消都立刻停下（在途块发完即停，
        // .part 留在磁盘上等下次续传）。这样"暂停"对已经在跑的同步也立即生效。
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct, FolderWorkCts(item.FolderId).Token);
        var work = stopping.Token;

        var folder = _config.Folders.FirstOrDefault(f => f.Id == item.FolderId);
        var modeOk = folder is not null
            && FolderModes.TryParse(folder.Mode, out var mode)
            && mode.AllowsReceive();
        var peers = _config.Peers
            .Where(p => !string.IsNullOrWhiteSpace(p.Address) && !string.IsNullOrWhiteSpace(p.DeviceId))
            .ToArray();

        if (folder is null || folder.Paused || !modeOk || peers.Length == 0 || !Directory.Exists(folder.Path))
        {
            // 条件不满足就结算掉：等条件恢复（扫描完成 / 用户取消暂停）时会重新入队，避免这里空转。
            await scheduler.SettleAsync(
                item,
                JournalState.Done,
                folder is null ? "文件夹已移除" : folder.Paused ? "已暂停" : "无可同步对端或不接收",
                retryAfter: null,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var failures = new List<string>();
        foreach (var peer in peers)
        {
            work.ThrowIfCancellationRequested();

            var (host, port) = SplitPeerAddress(peer.Address);
            var request = new PeerPullRequest(
                host,
                port,
                peer.DeviceId,
                folder.Path,
                folder.Id,
                folder.Label,
                _dbPath,
                _configPath,
                _config.Limits.DownKbps,
                Json: false,
                AllowDeletes: false);

            // 一轮 8 行过程日志会刷满守护进程 stdout；面向用户的结果统一走活动事件。
            var quiet = ConsoleOut.Quiet;
            ConsoleOut.Quiet = true;
            int code;
            try
            {
                code = await PeerCommand.PullAsync(request, work).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 只是这个文件夹被暂停/移除：任务作废并退回 Pending，**不能**把取消抛给后台循环
                // （抛出去会让所有文件夹的自动同步一起停）。
                await scheduler.SettleAsync(
                    item,
                    JournalState.Pending,
                    "已暂停",
                    TimeSpan.FromSeconds(1),
                    CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 网络/证书/数据库都可能在这里抛：一条对端失败不该带走整个守护进程。
                failures.Add($"{peer.Name}: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            finally
            {
                ConsoleOut.Quiet = quiet;
            }

            if (code != 0)
            {
                failures.Add($"{peer.Name}: exit {code}");
            }
        }

        if (failures.Count == 0)
        {
            await scheduler.SettleAsync(
                item,
                JournalState.Done,
                error: null,
                retryAfter: null,
                CancellationToken.None).ConfigureAwait(false);
            AddEvent("info", Label(folder), $"自动同步完成（{peers.Length} 个对端）");
            return;
        }

        // 退避沿用扫描那套（1 s 起，指数增长，±20%），事件里直接写"多少秒后重试"。
        var delay = JournalScheduler.NextDelay(item.Attempts, TimeProvider.System);
        var detail = string.Join("；", failures);
        await scheduler.SettleAsync(
            item,
            JournalState.Failed,
            detail,
            delay,
            CancellationToken.None).ConfigureAwait(false);
        AddEvent(
            "warn",
            Label(folder),
            $"自动同步失败（第 {item.Attempts + 1} 次），{(int)Math.Round(delay.TotalSeconds)} 秒后重试：{detail}",
            "FS-1002");
    }

    /// <summary>对端地址允许 <c>host</c> 或 <c>host:port</c>；端口缺省 22000（与 <c>--pull</c> 默认一致）。</summary>
    private static (string Host, int Port) SplitPeerAddress(string address)
    {
        var text = address.Trim();
        var colon = text.LastIndexOf(':');
        if (colon > 0
            && int.TryParse(text[(colon + 1)..], out var port)
            && port is > 0 and <= 65535)
        {
            return (text[..colon], port);
        }

        return (text, 22000);
    }

    private void StartWatch(FolderSection folder, CancellationToken token)
    {
        if (folder.Paused || !Directory.Exists(folder.Path))
        {
            return;
        }

        lock (_stateGate)
        {
            if (_backgroundCts is null || _scheduler is null || _watches.ContainsKey(folder.Id))
            {
                return;
            }

            var scheduler = _scheduler;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var feed = new ChangeFeed();
            var watcher = new FswWatcher();

            try
            {
                var subscription = watcher.Start(
                    folder.Path,
                    e => feed.Push(e),
                    ex => OnWatchError(folder.Id, ex));
                var drain = Task.Run(
                    () => DrainWatchAsync(folder, feed, scheduler, cts.Token),
                    CancellationToken.None);
                _watches[folder.Id] = new FolderWatch(subscription, cts, drain);
                AddEvent("info", Label(folder), "已开始监视本地变更");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                watcher.Dispose();
                cts.Cancel();
                AddEvent("warn", Label(folder), $"无法监视本地变更：{ex.Message}", "FS-1001");
            }
        }
    }

    private async Task DrainWatchAsync(
        FolderSection folder,
        ChangeFeed feed,
        JournalScheduler scheduler,
        CancellationToken ct)
    {
        try
        {
            await foreach (var batch in feed.DrainAsync(ct).ConfigureAwait(false))
            {
                var scheduled = await scheduler.ScheduleScanAsync(folder.Id, ct).ConfigureAwait(false);
                if (scheduled)
                {
                    _workSignal.Release();
                    AddEvent("info", Label(folder), $"检测到 {batch.Count} 处变更，已安排核对");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 暂停或退出。
        }
        catch (Exception ex)
        {
            // drain 死掉后 feed 会一直涨到把 FSW 回调线程堵住；宁可停掉监听并留一次全量核对。
            AddEvent("error", Label(folder), $"变更消费已停止：{ex.Message}", "FS-1001");
            RequestScan(folder.Id);
            StopWatch(folder.Id);
        }
    }

    private void OnWatchError(string folderId, Exception ex)
    {
        var folder = _config.Folders.FirstOrDefault(f => f.Id == folderId);
        AddEvent("warn", folder is null ? folderId : Label(folder), $"变更监听中断：{ex.Message}，安排全量核对");
        RequestScan(folderId);
    }

    /// <summary>后台安排一次扫描。调用方不等待；失败必须变成事件，而不是吞进无人观察的 Task。</summary>
    private void RequestScan(string folderId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                JournalScheduler? scheduler;
                lock (_stateGate)
                {
                    scheduler = _scheduler;
                }

                if (scheduler is not null
                    && await scheduler.ScheduleScanAsync(folderId, CancellationToken.None).ConfigureAwait(false))
                {
                    _workSignal.Release();
                }
            }
            catch (Exception ex)
            {
                AddEvent("error", folderId, $"安排扫描失败：{ex.Message}", "FS-1001");
            }
        });
    }

    /// <summary>摘掉全部本地监视。后台循环重启前必须调用，否则旧 watcher 会把变更
    /// 投给上一轮的 scheduler。</summary>
    private void StopAllWatches()
    {
        List<FolderWatch> stale;
        lock (_stateGate)
        {
            stale = [.. _watches.Values];
            _watches.Clear();
        }

        foreach (var watch in stale)
        {
            watch.Dispose();
        }
    }

    private void StopWatch(string folderId)
    {
        FolderWatch? watch;
        lock (_stateGate)
        {
            _watches.TryGetValue(folderId, out watch);
            _watches.Remove(folderId);
        }

        watch?.Dispose();
    }

    private CancellationToken CurrentBackgroundToken()
    {
        lock (_stateGate)
        {
            return _backgroundCts?.Token ?? CancellationToken.None;
        }
    }

    /// <summary>取该文件夹当前的工作令牌。已取消的（上次暂停留下的）不复用：令牌一旦取消就永久取消。</summary>
    private CancellationTokenSource FolderWorkCts(string folderId)
    {
        lock (_stateGate)
        {
            if (!_folderWork.TryGetValue(folderId, out var cts) || cts.IsCancellationRequested)
            {
                cts = new CancellationTokenSource();
                _folderWork[folderId] = cts;
            }

            return cts;
        }
    }

    /// <summary>取消该文件夹正在跑的传输（暂停/移除/退出）。</summary>
    private void CancelFolderWork(string folderId)
    {
        CancellationTokenSource? cts = null;
        lock (_stateGate)
        {
            if (_folderWork.Remove(folderId, out var found))
            {
                cts = found;
            }
        }

        // Cancel 放在锁外：它会同步执行已注册的回调，别让回调等这把锁。
        cts?.Cancel();
    }

    private bool TryBeginScan(string folderId)
    {
        lock (_stateGate)
        {
            return _scanning.Add(folderId);
        }
    }

    private void EndScan(string folderId)
    {
        lock (_stateGate)
        {
            _scanning.Remove(folderId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        CancellationTokenSource? background;
        Task? backgroundTask;
        FolderWatch[] watches;
        CancellationTokenSource[] works;
        lock (_stateGate)
        {
            background = _backgroundCts;
            backgroundTask = _backgroundTask;
            watches = [.. _watches.Values];
            _watches.Clear();
            works = [.. _folderWork.Values];
            _folderWork.Clear();
            _scheduler = null;
        }

        background?.Cancel();

        // 先把文件夹级传输停下来，再等后台循环：否则退出时还在写的 .part 会变成"半截但没人知道"。
        foreach (var work in works)
        {
            work.Cancel();
            work.Dispose();
        }
        foreach (var watch in watches)
        {
            watch.Dispose();
        }

        if (backgroundTask is not null)
        {
            try
            {
                await backgroundTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // 扫描可能在提交一个大批次；退出阶段不再等它。
            }
            catch (OperationCanceledException)
            {
                // 正常退出。
            }
        }

        background?.Dispose();

        RemoteBrowser.Session[] remoteSessions;
        lock (_remoteGate)
        {
            remoteSessions = [.. _remoteSessions.Values
                .Select(slot => slot.Session)
                .OfType<RemoteBrowser.Session>()];
            _remoteSessions.Clear();
        }

        foreach (var session in remoteSessions)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }

        _store.Dispose();
        _dbGate.Dispose();
        _configGate.Dispose();
        _workSignal.Dispose();
    }

    // ───────────────────────── 内部 ─────────────────────────

    private async ValueTask<FolderLoad> LoadFolderAsync(FolderSection folder, CancellationToken ct)
    {
        var stats = await _store.GetStatsAsync(folder.Id, ct).ConfigureAwait(false);
        var pending = await _store.CountPendingJournalAsync(folder.Id, ct).ConfigureAwait(false);
        var conflicts = await _store.CountUnresolvedConflictsAsync(folder.Id, ct).ConfigureAwait(false);
        var failures = await _failures
            .ListAsync(folder.Id, state: null, limit: 500, ct)
            .ConfigureAwait(false);

        var quarantined = failures.Count(f => f.State == FailureState.Quarantined);
        var skipped = failures.Count(f => f.State == FailureState.Skipped);
        var retryable = failures.Count(f => f.State == FailureState.Pending);

        var state = folder.Paused
            ? "paused"
            : IsScanning(folder.Id) ? "syncing"
            : quarantined > 0 ? "error"
            : "idle";

        var policy = AuthorityOf(folder.Id);
        var share = ShareOf(folder.Id);
        var dto = new FolderDto(
            folder.Id,
            Label(folder),
            folder.Path,
            folder.Mode,
            state,
            stats.Files,
            pending,
            stats.Files,
            failures.Count(f => f.State != FailureState.Resolved),
            stats.TotalBytes,
            stats.TotalBytes,
            0,
            DateTimeOffset.MinValue)
        {
            // 权威轴：与文件夹列表同一次装配，避免 UI 为了显示"主端是谁"再发一次请求。
            Authority = policy.ToConfigString(),
            Primary = policy.PrimaryText,
            PrimaryLabel = policy.HasPrimary ? AuthorityText(policy) : string.Empty,
            PrimaryIsSelf = policy.HasPrimary && policy.Primary.Short == _deviceShort,

            // 共享轴：同一次装配，UI 不必为"这个目录谁看得见"再发一次请求。
            Share = share.ToConfigString(),
            ShareWith = share.WithText(),
            ShareWithLabels = ShareWithLabels(share),
            ShareText = ShareText(share),
            ShareTargets = ShareTargets(share),
        };

        return new FolderLoad(dto, pending, conflicts, new FailureCounts(retryable, quarantined, skipped));
    }

    /// <summary>
    /// 同步计划：拨号到对端取一份索引，与本地索引逐路径比较，回答
    /// 「哪个文件最新 / 要推还是拉 / 发往哪台设备」。
    ///
    /// **只读索引，不传字节**：看计划永远不该改动磁盘。真正搬数据仍走 <c>--pull</c>
    /// 那条带冲突裁决与版本库的链路。
    ///
    /// 连不上是常态，不是异常 —— 与远端浏览同一约定：<c>Ok=false</c> + 可展示原因。
    /// </summary>
    public async ValueTask<SyncPlanDto> PlanAsync(PlanRequestDto request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var section = FindFolder(request.FolderId);
        var policy = AuthorityOf(section.Id);
        var authorityText = AuthorityText(policy);

        // 没指定设备就取第一个已配对：单设备用户只有一个选项，不该被迫先选。
        var peer = string.IsNullOrWhiteSpace(request.DeviceId)
            ? _config.Peers.FirstOrDefault()
            : FindPeer(request.DeviceId);

        if (peer is null)
        {
            var reason = _config.Peers.Length == 0
                ? "还没有配对任何设备（先到「设备」页添加）"
                : $"设备不存在：{request.DeviceId}";
            return new SyncPlanDto(false, reason, section.Id, string.Empty,
                policy.ToConfigString(), authorityText, [], 0, 0, 0);
        }

        if (!DeviceId.TryParse(peer.DeviceId, out var peerId))
        {
            return new SyncPlanDto(false, $"设备 ID 不合法：{peer.DeviceId}", section.Id, string.Empty,
                policy.ToConfigString(), authorityText, [], 0, 0, 0);
        }

        var peerLabel = PeerLabel(peer, peerId);

        var (session, connectError) = await RemoteBrowser
            .OpenAsync(peer, _config, _configPath, ct)
            .ConfigureAwait(false);
        if (session is null)
        {
            return new SyncPlanDto(false, connectError, section.Id, peerLabel,
                policy.ToConfigString(), authorityText, [], 0, 0, 0);
        }

        await using (session)
        {
            var remote = new FileEntry[session.Files.Count];
            for (var i = 0; i < remote.Length; i++)
            {
                remote[i] = session.Files[i].Entry;
            }

            IndexSnapshot local;
            await _dbGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var row = await _folders.GetAsync(section.Id, ct).ConfigureAwait(false)
                          ?? throw new IpcFaultException("FS-4004", $"文件夹尚未建库：{section.Id}（先跑一次扫描）");

                // 带墓碑：不然"我删了、它还在"会被算成"本地缺失"，方向直接反过来。
                local = await IndexSnapshot
                    .BuildAsync(_store, row, provider: null, ct, includeTombstones: true)
                    .ConfigureAwait(false);
            }
            finally
            {
                _dbGate.Release();
            }

            var plan = SyncPlanner.Build(
                section.Id,
                PeerCommand.BuildLocalView(local),
                remote,
                policy,
                new DeviceId(_deviceShort, 0, 0, 0),
                peerId,
                peerLabel);

            var rows = new PlanRowDto[plan.Rows.Count];
            for (var i = 0; i < rows.Length; i++)
            {
                var row = plan.Rows[i];
                rows[i] = new PlanRowDto(
                    row.Path,
                    row.Relation.ToString(),
                    row.Action.ToString(),
                    row.Winner.ToString(),
                    row.LocalMtimeUtc > 0 ? FromTicks(row.LocalMtimeUtc) : null,
                    row.RemoteMtimeUtc > 0 ? FromTicks(row.RemoteMtimeUtc) : null,
                    row.LocalVersion,
                    row.RemoteVersion,
                    row.DirectionText,
                    row.Reason);
            }

            return new SyncPlanDto(
                true,
                null,
                section.Id,
                plan.PeerLabel,
                policy.ToConfigString(),
                authorityText,
                rows,
                plan.Conflicts,
                plan.Pushes,
                plan.Pulls);
        }
    }

    /// <summary>
    /// 设置权威策略并落盘。校验与 <see cref="ConfigLoader.Normalize"/> 同一套规则 ——
    /// 主端只能指向本机或已配对设备，否则等于写入一个"永远判冲突"的值，
    /// 而用户会以为保护已经生效。
    /// </summary>
    public async ValueTask<CommandResultDto> SetAuthorityAsync(AuthoritySetDto request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var section = FindFolder(request.FolderId);
        var mode = request.Mode?.Trim() ?? string.Empty;
        var primary = request.Primary?.Trim() ?? string.Empty;

        // UI 拿不到本机 id（它是 daemon 的身份，刻意不在契约里），允许传 "self" 代指本机。
        // 只在这一个入口做转换：配置文件里写 "self" 仍然判错，避免出现"配置里有个魔法字符串"。
        if (string.Equals(primary, "self", StringComparison.OrdinalIgnoreCase))
        {
            primary = _deviceShort.ToString("x16");
        }

        if (!Authority.Parse(mode, primary, out var policy))
        {
            return new CommandResultDto(
                false,
                $"非法的权威模式：{mode}（可选 peer / primary / mirror / backup）");
        }

        if (policy.Mode == AuthorityMode.Primary && !policy.HasPrimary)
        {
            return new CommandResultDto(false, "primary 模式必须指定主端设备");
        }

        if (policy.HasPrimary && !IsKnownDevice(policy.Primary.Short))
        {
            return new CommandResultDto(false, $"主端 {policy.PrimaryText} 既不是本机也不是已配对设备");
        }

        // out/in 参数不能被 lambda 捕获（CS1628），先在 lambda 外落到局部值。
        var modeText = policy.ToConfigString();
        var primaryText = policy.PrimaryText;

        await UpdateConfigAsync(
            cfg => cfg with
            {
                Folders = cfg.Folders
                    .Select(f => string.Equals(f.Id, section.Id, StringComparison.OrdinalIgnoreCase)
                        ? f with { Authority = modeText, Primary = primaryText }
                        : f)
                    .ToArray(),
            },
            ct).ConfigureAwait(false);

        AddEvent("info", section.Label, $"权威模式已改为 {policy.ToConfigString()}（{AuthorityText(policy)}）");
        return new CommandResultDto(true, "已更新");
    }

    /// <summary>
    /// 从配置读某个同步根的权威策略。<see cref="FolderLoad"/> 与 <see cref="PlanAsync"/> 共用这一份取值：
    /// 各算一遍迟早出现"文件夹页显示主端 X、计划页按无主判"。
    /// </summary>
    private AuthorityPolicy AuthorityOf(string folderId)
    {
        if (_config.Folders.FirstOrDefault(f => string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase)) is not { } section)
        {
            return AuthorityPolicy.Peer;
        }

        return Authority.Parse(section.Authority, section.Primary, out var policy) ? policy : AuthorityPolicy.Peer;
    }

    /// <summary>权威策略的可读描述："无主（对等）" / "客厅 NAS" / "本机"。</summary>
    private string AuthorityText(in AuthorityPolicy policy)
    {
        if (policy.Mode == AuthorityMode.Peer)
        {
            return "无主（对等）";
        }

        if (!policy.HasPrimary)
        {
            return "主端未指定";
        }

        if (policy.Primary.Short == _deviceShort)
        {
            return "本机";
        }

        // in 参数不能被 lambda 捕获（CS1628）；先落到局部值。
        var primaryShort = policy.Primary.Short;
        var name = _config.Peers
            .FirstOrDefault(p => Authority.TryParseDevice(p.DeviceId, out var id) && id.Short == primaryShort)
            ?.Name;

        return string.IsNullOrWhiteSpace(name) ? policy.PrimaryText : name;
    }

    private bool IsKnownDevice(ulong shortId) =>
        shortId == _deviceShort
        || _config.Peers.Any(p => Authority.TryParseDevice(p.DeviceId, out var id) && id.Short == shortId);

    /// <summary>
    /// 从配置读某个同步根的共享策略。解析走 <see cref="SharePolicy.FromConfig"/> ——
    /// 与 <c>--serve</c> 的放行判断同一个入口，避免"界面说已共享、对端连上却被拒"。
    /// </summary>
    private SharePolicy ShareOf(string folderId)
    {
        var section = _config.Folders.FirstOrDefault(f =>
            string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase));

        return SharePolicy.FromConfig(
            section?.Share?.Access ?? ShareAccesses.Read,
            section?.Share?.With ?? [],
            [.. _config.Peers.Select(p => p.DeviceId)],

            // 与 --serve 同一个入口、同一个参数：界面显示"共享给谁"必须与真正放行的判定一致，
            // 少传这个标志会让界面显示"已共享"而 --serve 拒绝启动。
            section?.Share?.AllowUnpaired ?? false);
    }

    /// <summary>共享策略的可读描述。白名单留空要说出"其实是哪些设备"，否则用户以为谁都看不见。</summary>
    private string ShareText(in SharePolicy share)
    {
        if (!share.IsShared)
        {
            return "不共享（对端看不到这个目录）";
        }

        if (share.HasNoAuthorizedDevice)
        {
            // 必须说出来：只写"只读共享"会让用户以为对端能读，实际一个都读不到，
            // 而 --serve 此时会拒绝启动（修法见配置里的 share.allowUnpaired）。
            return "只读共享（暂无已配对设备，当前没有设备可读）";
        }

        if (share.IsOpenToAllPeers)
        {
            return "只读共享（已显式对未配对设备开放）";
        }

        // 不写"指定设备"：白名单为空时这份名单来自 peers，写成"指定"会让人以为
        // 自己勾过谁。只陈述台数，来源由配置本身说明。
        return $"只读共享（{share.With.Length} 台设备）";
    }

    /// <summary>白名单里那些设备的名字；找不到对应设备时退回短 id（不留空串，否则界面像丢数据）。</summary>
    private string[] ShareWithLabels(in SharePolicy share)
    {
        if (share.With.IsDefaultOrEmpty)
        {
            return [];
        }

        var labels = new string[share.With.Length];
        for (var i = 0; i < share.With.Length; i++)
        {
            var shortId = share.With[i].Short;
            labels[i] = _config.Peers
                .FirstOrDefault(p => Authority.TryParseDevice(p.DeviceId, out var id) && id.Short == shortId)
                ?.Name
                ?? shortId.ToString("x16", CultureInfo.InvariantCulture);
        }

        return labels;
    }

    /// <summary>
    /// 白名单勾选项。白名单存短 id、设备是完整 Base32，归一化必须在这里做
    /// （UI 层刻意不引用 Core，拿不到 DeviceId）。
    /// </summary>
    private ShareTargetDto[] ShareTargets(in SharePolicy share)
    {
        if (_config.Peers.Length == 0)
        {
            return [];
        }

        var result = new ShareTargetDto[_config.Peers.Length];
        for (var i = 0; i < _config.Peers.Length; i++)
        {
            var peer = _config.Peers[i];
            var isChecked = false;
            if (Authority.TryParseDevice(peer.DeviceId, out var id))
            {
                foreach (var device in share.With)
                {
                    if (device.Short == id.Short)
                    {
                        isChecked = true;
                        break;
                    }
                }
            }

            result[i] = new ShareTargetDto(
                peer.DeviceId,
                string.IsNullOrWhiteSpace(peer.Name) ? peer.DeviceId : peer.Name,
                isChecked);
        }

        return result;
    }

    /// <summary>
    /// 改共享策略。与 <see cref="SetAuthorityAsync"/> 同一套约束：
    /// 非法值当场拒绝、不写配置；白名单只接受**已配对**设备，且不接受本机。
    /// </summary>
    public async ValueTask<CommandResultDto> SetShareAsync(ShareSetDto request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var section = FindFolder(request.FolderId);
        var accessText = request.Access?.Trim() ?? string.Empty;

        if (!ShareAccesses.TryParse(accessText, out var access))
        {
            return new CommandResultDto(false, $"非法的共享级别：{accessText}（可选 none / read）");
        }

        var whitelist = new List<string>();
        foreach (var id in request.With ?? [])
        {
            var text = id?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            if (!Authority.TryParseDevice(text, out var device))
            {
                return new CommandResultDto(false, $"白名单里有非法设备 id：{text}");
            }

            if (device.Short == _deviceShort)
            {
                return new CommandResultDto(false, "白名单写的是「谁能访问本机」，不应包含本机自己");
            }

            if (!IsKnownDevice(device.Short))
            {
                return new CommandResultDto(false, $"白名单里的设备 {text} 还没有配对");
            }

            var normalized = device.Short.ToString("x16", CultureInfo.InvariantCulture);
            if (!whitelist.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                whitelist.Add(normalized);
            }
        }

        // 不共享却带白名单：自相矛盾，直接拒绝而不是替用户猜意图。
        if (access == ShareAccess.None && whitelist.Count > 0)
        {
            return new CommandResultDto(false, "不共享时不应带白名单（要么改成只读共享，要么清空白名单）");
        }

        var accessOut = accessText.ToLowerInvariant() is "read" ? ShareAccesses.Read : ShareAccesses.None;
        var with = whitelist.ToArray();

        // allowUnpaired 的保留规则：只在这两种"还能生效"的情况下保留，否则必须关掉 ——
        // 配置层会把"allowUnpaired + 白名单"与"allowUnpaired + access=none"判错，
        // 若这里原样写回，用户下一次启动就会撞到 ConfigException（而且是改完共享设置才炸）。
        // 关掉是往更严格的方向收，且下面会在返回值里说出来，不是静默改。
        var hadUnpaired = section.Share?.AllowUnpaired ?? false;
        var allowUnpairedOut = hadUnpaired && accessOut != ShareAccesses.None && with.Length == 0;
        var note = hadUnpaired && !allowUnpairedOut
            ? "（已关闭该目录的 allowUnpaired：白名单/不共享与它冲突）"
            : string.Empty;

        await UpdateConfigAsync(
            cfg => cfg with
            {
                Folders = cfg.Folders
                    .Select(f => string.Equals(f.Id, section.Id, StringComparison.OrdinalIgnoreCase)
                        ? f with
                        {
                            Share = new ShareSection
                            {
                                Access = accessOut,
                                With = with,
                                AllowUnpaired = allowUnpairedOut,
                            },
                        }
                        : f)
                    .ToArray(),
            },
            ct).ConfigureAwait(false);

        AddEvent("info", section.Label, $"共享策略已改为 {accessOut}（{ShareText(ShareOf(section.Id))}）");

        // "改成了 read"与"真的有人能读"是两件事：没有已配对设备时这台机器上谁都读不到，
        // 启动 --serve 还会被拒。这句话省掉一次"我明明共享了怎么对面连不上"的排查。
        var after = ShareOf(section.Id);
        var caveat = after.HasNoAuthorizedDevice
            ? "（注意：当前没有已配对设备，暂时没有设备能读取）"
            : string.Empty;

        return new CommandResultDto(true, $"已更新{note}{caveat}");
    }

    private static string PeerLabel(PeerSection peer, DeviceId id) =>
        string.IsNullOrWhiteSpace(peer.Name) ? id.Short.ToString("x16") : peer.Name;

    private async ValueTask SetPausedAsync(string id, bool paused, CancellationToken ct)
    {
        await UpdateConfigAsync(
            cfg => cfg with
            {
                Folders = cfg.Folders.Select(f => f.Id == id ? f with { Paused = paused } : f).ToArray(),
            },
            ct).ConfigureAwait(false);

        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _ = await _folders.SetPausedAsync(id, paused, ct).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    private async ValueTask UpdateConfigAsync(Func<AppConfig, AppConfig> change, CancellationToken ct)
    {
        await _configGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = change(_config);
            await ConfigLoader.SaveAsync(next, _configPath, ct).ConfigureAwait(false);
            _config = next;
        }
        finally
        {
            _configGate.Release();
        }
    }

    private bool IsScanning(string folderId)
    {
        lock (_stateGate)
        {
            return _scanning.Contains(folderId);
        }
    }

    private FolderSection FindFolder(string id)
    {
        var folder = _config.Folders.FirstOrDefault(f => f.Id == id);
        return folder ?? throw new IpcFaultException("FS-4004", $"文件夹不存在：{id}");
    }

    private PeerSection? FindPeer(string deviceId) =>
        _config.Peers.FirstOrDefault(p => string.Equals(p.DeviceId, deviceId, StringComparison.Ordinal));

    private static string Label(FolderSection folder) =>
        string.IsNullOrWhiteSpace(folder.Label)
            ? Path.GetFileName(folder.Path.TrimEnd('\\', '/'))
            : folder.Label;

    private static FailureDto ToFailure(FailureView row) =>
        new(
            row.RelPath,
            row.Phase.ToString().ToLowerInvariant(),
            $"FS-{(int)row.Code}",
            row.Detail ?? Errors.Describe(row.Code),
            row.Attempts,
            row.State.ToString().ToLowerInvariant());

    private ConflictDto ToConflict(ConflictRow row, AppConfig config) =>
        new(
            row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            row.Path,
            FromTicks(row.DetectedUtc),
            ToSide(row.Local, config),
            ToSide(row.Remote, config),
            "两端都修改了同一文件，系统已保留两份",
            "选择要沿用的版本：另一份会移入版本库，保留下来的那份继续同步",
            Token(row));

    private static ConflictSideDto ToSide(ConflictSideRow side, AppConfig config) =>
        new(
            DisplayDevice(side.Device, config),
            FromTicks(side.MtimeUtc),
            side.Size,
            side.Hash is null ? string.Empty : Convert.ToHexString(side.Hash).ToLowerInvariant(),
            CopyPath: null);

    private static string DisplayDevice(string device, AppConfig config)
    {
        if (string.IsNullOrWhiteSpace(device))
        {
            return "未知设备";
        }

        if (string.Equals(device, config.Device.Id, StringComparison.Ordinal))
        {
            return string.IsNullOrWhiteSpace(config.Device.Name) ? "本机" : config.Device.Name;
        }

        var peer = config.Peers.FirstOrDefault(p => string.Equals(p.DeviceId, device, StringComparison.Ordinal));
        if (peer is not null)
        {
            return string.IsNullOrWhiteSpace(peer.Name) ? Shorten(device) : peer.Name;
        }

        return Shorten(device);
    }

    private static string Shorten(string device) => device.Length <= 12 ? device : device[..8] + "…";

    /// <summary>冲突的乐观并发令牌。内容不变即可重试；任何一侧被裁决后令牌随之失效。</summary>
    private static string Token(ConflictRow row) =>
        $"v1:{row.Id}:{row.DetectedUtc}";

    private static DateTimeOffset FromTicks(long ticks)
    {
        if (ticks <= 0 || ticks > DateTime.MaxValue.Ticks)
        {
            return DateTimeOffset.MinValue;
        }

        return new DateTimeOffset(new DateTime(ticks, DateTimeKind.Utc));
    }

    private EventDto AddEvent(string level, string folder, string message, string? code = null)
    {
        var dto = new EventDto(NextSeq(), DateTimeOffset.Now, level, folder, message, code);
        lock (_eventGate)
        {
            _events.Insert(0, dto);
            if (_events.Count > 500)
            {
                _events.RemoveRange(500, _events.Count - 500);
            }

            _pendingEvents.Add(dto);
            if (_pendingEvents.Count > 200)
            {
                _pendingEvents.RemoveRange(0, _pendingEvents.Count - 200);
            }
        }

        return dto;
    }

    private readonly record struct FolderLoad(
        FolderDto Dto,
        int Pending,
        int Conflicts,
        FailureCounts Failures);

    private sealed class FolderWatch(IDisposable subscription, CancellationTokenSource cts, Task drain) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            cts.Cancel();
            subscription.Dispose();

            // CTS 的释放放到 drain 结束之后：提前 Dispose 会让仍在退出的
            // WaitAsync/Delay 抛 ObjectDisposedException，看起来像监听器自己坏了。
            _ = drain.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private readonly record struct FailureCounts(int Pending, int Quarantined, int Skipped);

    /// <summary>一次推送所需的全部状态。</summary>
    public sealed record DaemonSnapshot(StatusDto Status, FolderDto[] Folders);

    /// <summary>一次 tick 的推送素材。</summary>
    public sealed record TickResult(
        IReadOnlyList<EventDto> NewEvents,
        bool ConflictsChanged,
        ConflictDto[] Conflicts);
}

/// <summary>IPC 可展示的业务失败。与"未知异常"分开，前者带错误码。</summary>
public sealed class IpcFaultException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}