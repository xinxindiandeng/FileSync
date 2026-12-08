using System.Text.Json;
using FileSync.Ipc;
using FileSync.Ui.Core.State;

namespace FileSync.Ui.Core.Connection;

/// <summary>
/// 服务门面：把"连接 + 事件合并 + 命令"包成一个对象，ViewModel 只依赖它。
/// 这样页面层看不到管道、帧、seq，也看不到同步域类型（P2：一个数字一个来源）。
/// </summary>
public sealed class SyncClient : IAsyncDisposable
{
    private readonly IpcClient _ipc = new();
    private readonly StateStore _store;
    private readonly SynchronizationContext? _uiContext;
    private CancellationTokenSource? _cts;

    /// <summary>快照发生变化。由后台线程发起，已切回 UI 上下文。</summary>
    public event Action? Changed;

    /// <summary>页面状态变化（五态机）。</summary>
    public event Action<PageState>? StateChanged;

    public SyncClient() : this(new StateStore())
    {
    }

    /// <summary>
    /// 测试/渲染接缝：允许外部预置一个已经灌好数据的存储，
    /// 这样截图与自检不必为了"有内容"去起一个真实 daemon。
    /// </summary>
    internal SyncClient(StateStore store)
    {
        _store = store;

        // 构造发生在 UI 线程，借同步上下文把通知送回界面线程。
        _uiContext = SynchronizationContext.Current;
        _ipc.Connected += OnConnected;
        _ipc.Disconnected += OnDisconnected;
        _ipc.Incompatible += OnIncompatible;
        _ipc.EventReceived += OnEventReceived;
    }

    /// <summary>当前页面状态。</summary>
    public PageState State { get; private set; } = PageState.Connecting;

    /// <summary>最近一次连接错误，用于 DaemonDown 页的"查看原因"。</summary>
    public string? LastError { get; private set; }

    /// <summary>daemon 能力位。</summary>
    public string[] Caps => _ipc.Caps;

    /// <summary>
    /// daemon 缺少的能力位（相对界面自身支持的全集）。非空说明服务版本偏旧，
    /// 界面已按位降级；设置页据此给出"服务版本过旧"的明确提示，而不是静默少几个按钮。
    /// </summary>
    public IReadOnlyList<string> MissingCaps =>
        IpcProtocol.AllCaps.Where(cap => Array.IndexOf(_ipc.Caps, cap) < 0).ToArray();

    /// <summary>是否有连接。</summary>
    public bool IsConnected => _ipc.IsConnected;

    /// <summary>启动后台连接循环。重复调用无副作用。</summary>
    public void Start(CancellationToken ct)
    {
        _cts ??= CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = _ipc.RunAsync(_cts.Token);
    }

    /// <summary>手动重试：跳过剩余退避立刻重连（后台退避最长 30 s）。</summary>
    public void Reconnect() => _ipc.Wake();

    /// <summary>
    /// 把刚提交成功的补丁写回本地快照。
    /// daemon 不持久化外观/托盘类设置（HOST-M03），不回写的话下一拍推送会把开关弹回旧值。
    /// </summary>
    public void ApplySettingsPatch(SettingsPatchDto patch)
    {
        _store.PatchSettings(patch);

        // 补丁也可能改变外观（主题），立即通知一次，界面不用等下一拍推送。
        Post(() => Changed?.Invoke());
    }

    /// <summary>读取当前快照。</summary>
    public AppSnapshot Snapshot() => _store.Snapshot();

    /// <summary>
    /// 测试/渲染接缝：跳过 IPC，直接把快照推进到"数据已就绪"。
    /// 只复刻 <see cref="BootstrapAsync"/> 末尾那两件事（定状态 + 通知），
    /// 不假装连上了 daemon——所以渲染出来的图不能用来证明"连接逻辑正确"。
    /// </summary>
    internal void MarkSnapshotReady()
    {
        var state = _store.Snapshot().IsEmpty ? PageState.Empty : PageState.Ready;
        Post(() =>
        {
            SetState(state);
            Changed?.Invoke();
        });
    }

    /// <summary>暂停一个文件夹。</summary>
    public Task<CommandResultDto> PauseAsync(string folderId, CancellationToken ct) =>
        CommandAsync(IpcProtocol.Methods.FoldersPause, folderId, ct);

    /// <summary>恢复一个文件夹。</summary>
    public Task<CommandResultDto> ResumeAsync(string folderId, CancellationToken ct) =>
        CommandAsync(IpcProtocol.Methods.FoldersResume, folderId, ct);

    /// <summary>重扫一个文件夹。</summary>
    public Task<CommandResultDto> RescanAsync(string folderId, CancellationToken ct) =>
        CommandAsync(IpcProtocol.Methods.FoldersRescan, folderId, ct);

    /// <summary>读取失败项（分页由服务端限制，UI 首屏只取一页）。</summary>
    public Task<PageDto<FailureDto>> GetFailuresAsync(string folderId, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FoldersFailures,
            Param(new FolderRefDto(folderId), IpcJsonContext.Relaxed.FolderRefDto),
            IpcJsonContext.Relaxed.PageDtoFailureDto,
            ct);

    /// <summary>文件夹详情头部统计。</summary>
    public Task<FolderDetailDto> GetFolderAsync(string folderId, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FoldersGet,
            Param(new FolderRefDto(folderId), IpcJsonContext.Relaxed.FolderRefDto),
            IpcJsonContext.Relaxed.FolderDetailDto,
            ct);

    /// <summary>列出文件夹下的文件（服务端递归，最多 500 行）。</summary>
    public Task<FileListResultDto> GetFilesAsync(string folderId, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FilesList,
            Param(new FolderRefDto(folderId), IpcJsonContext.Relaxed.FolderRefDto),
            IpcJsonContext.Relaxed.FileListResultDto,
            ct);

    /// <summary>文本预览（服务端上限 = 配置 preview.maxBytes，默认 256 KiB；二进制返回 Binary=true，不带文本）。</summary>
    public Task<FilePreviewDto> PreviewFileAsync(string folderId, string relativePath, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FilesPreview,
            Param(new FileReadDto(folderId, relativePath), IpcJsonContext.Relaxed.FileReadDto),
            IpcJsonContext.Relaxed.FilePreviewDto,
            ct);

    /// <summary>
    /// 分页预览的一页。daemon 支持 <c>files.preview.page</c> 时界面才走这条路
    /// （能力位缺失说明是老 daemon，退回整份预览，不猜测）。
    /// </summary>
    public Task<PreviewPageDto> PreviewPageAsync(
        string folderId,
        string relativePath,
        long offset,
        string token,
        CancellationToken ct,
        bool alignToLine = false,
        long windowStart = -1) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FilesPreviewPage,
            Param(
                new PreviewPageRequestDto(folderId, relativePath, offset, 0, token ?? string.Empty, alignToLine, windowStart),
                IpcJsonContext.Relaxed.PreviewPageRequestDto),
            IpcJsonContext.Relaxed.PreviewPageDto,
            ct);

    /// <summary>
    /// 按行定位（1 基）。只返回偏移与指纹，内容仍走 <see cref="PreviewPageAsync"/> ——
    /// 定位一次、读多页，不会因为"再定位一次"把已读的拼接作废。
    /// </summary>
    public Task<PreviewSeekDto> PreviewSeekAsync(
        string folderId,
        string relativePath,
        long line,
        CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FilesPreviewSeek,
            Param(
                new PreviewSeekRequestDto(folderId, relativePath, line),
                IpcJsonContext.Relaxed.PreviewSeekRequestDto),
            IpcJsonContext.Relaxed.PreviewSeekDto,
            ct);

    /// <summary>与最近一份历史版本比较。</summary>
    public Task<FileCompareDto> CompareFileAsync(string folderId, string relativePath, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FilesCompare,
            Param(new FileReadDto(folderId, relativePath), IpcJsonContext.Relaxed.FileReadDto),
            IpcJsonContext.Relaxed.FileCompareDto,
            ct);

    /// <summary>
    /// 服务端算差异、按改动块分页返回。<paramref name="from"/> 是改动块序号（0 基），
    /// 上一次响应的 <c>Next</c> 直接传回来即可续取。
    /// </summary>
    public Task<FileHunksDto> CompareHunksAsync(
        string folderId,
        string relativePath,
        int from,
        CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FilesCompareHunks,
            Param(
                new CompareHunksRequestDto(folderId, relativePath, from),
                IpcJsonContext.Relaxed.CompareHunksRequestDto),
            IpcJsonContext.Relaxed.FileHunksDto,
            ct);

    /// <summary>远端设备的目录树（对端 --serve 暴露的那一份索引）。</summary>
    public Task<RemoteTreeDto> GetRemoteTreeAsync(string deviceId, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FilesRemoteList,
            Param(new RemoteDeviceRefDto(deviceId), IpcJsonContext.Relaxed.RemoteDeviceRefDto),
            IpcJsonContext.Relaxed.RemoteTreeDto,
            ct);

    /// <summary>远端文本预览（只读；不做历史版本比较）。daemon 会在会话寿命内复用连接。</summary>
    public Task<FilePreviewDto> PreviewRemoteFileAsync(string deviceId, string relativePath, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FilesRemotePreview,
            Param(new RemoteReadDto(deviceId, relativePath), IpcJsonContext.Relaxed.RemoteReadDto),
            IpcJsonContext.Relaxed.FilePreviewDto,
            ct);

    /// <summary>
    /// 释放远端预览会话。界面离开某台设备时调用：连接不占着对端的并发槽，
    /// 也保证下次回来时重新取索引，而不是看到旧快照。
    /// </summary>
    public Task<CommandResultDto> CloseRemoteSessionAsync(string deviceId, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FilesRemoteClose,
            Param(new RemoteDeviceRefDto(deviceId), IpcJsonContext.Relaxed.RemoteDeviceRefDto),
            IpcJsonContext.Relaxed.CommandResultDto,
            ct);

    /// <summary>
    /// 同步计划：daemon 会拨号到对端取一份索引再与本地比较，所以这是**网络请求**，
    /// 可能要等几秒；对端不在线时按 <c>Ok=false</c> + 原因返回，不抛异常。
    /// </summary>
    public Task<SyncPlanDto> GetPlanAsync(string folderId, string? deviceId, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.SyncPlan,
            Param(new PlanRequestDto(folderId, deviceId), IpcJsonContext.Relaxed.PlanRequestDto),
            IpcJsonContext.Relaxed.SyncPlanDto,
            ct);

    /// <summary>设置权威模式（主从）：peer / primary / mirror / backup。</summary>
    public Task<CommandResultDto> SetAuthorityAsync(
        string folderId,
        string mode,
        string? primary,
        CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FoldersSetAuthority,
            Param(new AuthoritySetDto(folderId, mode, primary), IpcJsonContext.Relaxed.AuthoritySetDto),
            IpcJsonContext.Relaxed.CommandResultDto,
            ct);

    /// <summary>设置共享策略（谁能看见这个目录）：none / read + 设备白名单。</summary>
    public Task<CommandResultDto> SetShareAsync(
        string folderId,
        string access,
        string[]? with,
        CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FoldersSetShare,
            Param(new ShareSetDto(folderId, access, with), IpcJsonContext.Relaxed.ShareSetDto),
            IpcJsonContext.Relaxed.CommandResultDto,
            ct);

    /// <summary>查询活动事件。</summary>
    public Task<PageDto<EventDto>> QueryEventsAsync(string? level, string? folderId, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.EventsQuery,
            Param(new EventQueryDto(null, level, folderId, 200), IpcJsonContext.Relaxed.EventQueryDto),
            IpcJsonContext.Relaxed.PageDtoEventDto,
            ct);

    /// <summary>冲突裁决。必须带 ifUnchanged，防止对旧状态做决定。</summary>
    public Task<CommandResultDto> ResolveAsync(
        string conflictId,
        string keep,
        string ifUnchanged,
        CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.ConflictsResolve,
            Param(new ConflictResolveDto(conflictId, keep, ifUnchanged), IpcJsonContext.Relaxed.ConflictResolveDto),
            IpcJsonContext.Relaxed.CommandResultDto,
            ct);

    /// <summary>添加设备。</summary>
    public Task<CommandResultDto> AddPeerAsync(
        string deviceId,
        string? address,
        string fingerprint,
        CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.PeersAdd,
            Param(new PeerAddDto(deviceId, address, fingerprint), IpcJsonContext.Relaxed.PeerAddDto),
            IpcJsonContext.Relaxed.CommandResultDto,
            ct);

    /// <summary>移除设备。</summary>
    public Task<CommandResultDto> RemovePeerAsync(string deviceId, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.PeersRemove,
            Param(new PeerRemoveDto(deviceId), IpcJsonContext.Relaxed.PeerRemoveDto),
            IpcJsonContext.Relaxed.CommandResultDto,
            ct);

    /// <summary>添加同步文件夹（路径来自系统选择器或拖拽）。</summary>
    public Task<CommandResultDto> AddFolderAsync(string path, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FoldersAdd,
            Param(new FolderAddDto(path), IpcJsonContext.Relaxed.FolderAddDto),
            IpcJsonContext.Relaxed.CommandResultDto,
            ct);

    /// <summary>移除同步文件夹。磁盘文件由 daemon 保证不动。</summary>
    public Task<CommandResultDto> RemoveFolderAsync(string folderId, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.FoldersRemove,
            Param(new FolderRefDto(folderId), IpcJsonContext.Relaxed.FolderRefDto),
            IpcJsonContext.Relaxed.CommandResultDto,
            ct);

    /// <summary>更新设置。返回是否需要重启服务。</summary>
    public Task<SettingsUpdateResultDto> UpdateSettingsAsync(SettingsPatchDto patch, CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.SettingsUpdate,
            Param(patch, IpcJsonContext.Relaxed.SettingsPatchDto),
            IpcJsonContext.Relaxed.SettingsUpdateResultDto,
            ct);

    /// <summary>导出诊断包，返回落盘路径。</summary>
    public Task<DiagnosticsResultDto> ExportDiagnosticsAsync(CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.DiagnosticsBundle,
            null,
            IpcJsonContext.Relaxed.DiagnosticsResultDto,
            ct);

    /// <summary>请求 daemon 停止。托盘"停止服务"用，UI 本身继续活着。</summary>
    public Task<CommandResultDto> ShutdownDaemonAsync(CancellationToken ct) =>
        _ipc.RequestAsync(
            IpcProtocol.Methods.DaemonShutdown,
            null,
            IpcJsonContext.Relaxed.CommandResultDto,
            ct);

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        await _ipc.DisposeAsync().ConfigureAwait(false);
    }

    // ───────────────────────── 内部：连接与数据 ─────────────────────────

    private void OnConnected()
    {
        _store.MarkConnected();
        LastError = null;
        Post(() =>
        {
            SetState(PageStateMachine.Transition(State, UiSignal.Connected));
            _ = BootstrapAsync();
        });
    }

    private void OnDisconnected()
    {
        // 把底层原因带出来：否则界面只能显示"服务未运行"，
        // 用户无法区分"没启动"和"握手失败/管道错误"（审计 P2-1）。
        LastError = _ipc.LastError ?? LastError;
        Post(() => SetState(PageState.DaemonDown));
    }

    private void OnIncompatible(string message)
    {
        LastError = message;
        Post(() => SetState(PageState.Incompatible));
    }

    private void OnEventReceived(Envelope envelope)
    {
        _store.Apply(envelope);
        Post(() => Changed?.Invoke());
    }

    /// <summary>连接后拉取全量快照并订阅事件。先订阅再拉取，避免中间漏事件。</summary>
    private async Task BootstrapAsync()
    {
        var ct = _cts?.Token ?? CancellationToken.None;
        try
        {
            await _ipc.RequestAsync(
                IpcProtocol.Methods.Subscribe,
                Param(new SubscribeDto(AllTopics, _store.Snapshot().LastSeq), IpcJsonContext.Relaxed.SubscribeDto),
                IpcJsonContext.Relaxed.CommandResultDto,
                ct).ConfigureAwait(false);

            var status = await _ipc.RequestAsync(
                IpcProtocol.Methods.StatusGet, null, IpcJsonContext.Relaxed.StatusDto, ct).ConfigureAwait(false);

            var folders = await _ipc.RequestAsync(
                IpcProtocol.Methods.FoldersList, null, IpcJsonContext.Relaxed.FolderDtoArray, ct).ConfigureAwait(false);

            var conflicts = await _ipc.RequestAsync(
                IpcProtocol.Methods.ConflictsList, null, IpcJsonContext.Relaxed.ConflictDtoArray, ct).ConfigureAwait(false);

            var peers = await _ipc.RequestAsync(
                IpcProtocol.Methods.PeersList, null, IpcJsonContext.Relaxed.PeerDtoArray, ct).ConfigureAwait(false);

            var events = await QueryEventsAsync(null, null, ct).ConfigureAwait(false);

            var settings = await _ipc.RequestAsync(
                IpcProtocol.Methods.SettingsGet, null, IpcJsonContext.Relaxed.SettingsDto, ct).ConfigureAwait(false);

            _store.Resync(status, folders, conflicts, peers, events.Items, settings);

            Post(() =>
            {
                SetState(_store.Snapshot().IsEmpty ? PageState.Empty : PageState.Ready);
                Changed?.Invoke();
            });
        }
        catch (OperationCanceledException)
        {
            // 正常退出。
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Post(() => SetState(PageState.Error));
        }
    }

    private static readonly string[] AllTopics =
    [
        IpcProtocol.Events.Status,
        IpcProtocol.Events.FolderProgress,
        IpcProtocol.Events.FolderState,
        IpcProtocol.Events.FolderRemoved,
        IpcProtocol.Events.ConflictsChanged,
        IpcProtocol.Events.PeerState,
        IpcProtocol.Events.EventNew,
    ];

    private async Task<CommandResultDto> CommandAsync(string method, string folderId, CancellationToken ct) =>
        await _ipc.RequestAsync(
            method,
            Param(new FolderRefDto(folderId), IpcJsonContext.Relaxed.FolderRefDto),
            IpcJsonContext.Relaxed.CommandResultDto,
            ct).ConfigureAwait(false);

    private static JsonElement? Param<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        NdjsonCodec.ToElement(value, info);

    private void SetState(PageState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        StateChanged?.Invoke(state);
    }

    /// <summary>把回调切回 UI 线程；没有同步上下文时直接执行（自检用）。</summary>
    private void Post(Action action)
    {
        if (_uiContext is null)
        {
            action();
        }
        else
        {
            _uiContext.Post(_ => action(), null);
        }
    }
}
