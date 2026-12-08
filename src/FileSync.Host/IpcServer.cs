using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FileSync.Core.Diagnostics;
using FileSync.Ipc;

namespace FileSync.Host;

/// <summary>
/// 命名管道服务端。只做三件事：
///   1. 接受连接（限定当前用户）；
///   2. 请求分发与响应；
///   3. 订阅后的状态推送。
/// 同步域逻辑全部在 <see cref="DaemonData"/>，本文件不出现任何业务判断。
/// </summary>
public sealed class IpcServer(DaemonData data, Action? requestShutdown = null)
{
    private const int MaxInstances = 4;

    /// <summary>持续接受连接，直到取消。</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;

            try
            {
                // CurrentUserOnly 等价于"按当前用户设置 ACL"，避免其他用户连接（§19.1）。
                // 构造必须在 try 内：实例耗尽时 Windows 直接抛 IOException，
                // 落在外面会冲出 RunAsync 让守护进程退出。
                pipe = new NamedPipeServerStream(
                    IpcProtocol.PipeName,
                    PipeDirection.InOut,
                    MaxInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);

                // 每个连接独立会话；不 await，让接受循环继续接下一个。
                var session = new Session(pipe, data, requestShutdown);
                _ = session.RunAsync(ct);
                pipe = null; // 所有权已交给会话，catch 不得再 Dispose。
            }
            catch (OperationCanceledException)
            {
                if (pipe is not null)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                }

                break;
            }
            catch (Exception ex)
            {
                if (HostDiagnostics.Log.IsEnabled(LogLevel.Error))
                {
                    HostDiagnostics.Log.Log(
                        LogEvents.IpcAcceptFailed,
                        LogLevel.Error,
                        $"接受连接失败：{ex.Message}",
                        [new LogField("exception", ex.GetType().Name)],
                        ex);
                }

                if (pipe is not null)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                }

                // 实例耗尽/管道名冲突等是持续状态：不退避会变成忙等刷日志。
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
        }
    }

    /// <summary>单连接会话：读请求、写响应、按订阅推送。</summary>
    private sealed class Session(NamedPipeServerStream pipe, DaemonData data, Action? requestShutdown)
    {
        /// <summary>每连接有界队列上限（§13.6 背压）。</summary>
        private const int MaxOutbox = 256;

        /// <summary>
        /// 事件队列的硬上限。超过 <see cref="MaxOutbox"/> 后先挤掉进度帧，若仍是满的
        /// （订阅者一连串 file.changed 却从不读），就丢最旧的事件：
        /// 事件是"状态快照 + 序号"，最新一条永远在后面对应新状态，丢旧的下限比无界增长安全。
        /// </summary>
        private const int MaxOutboxEvents = MaxOutbox * 4;

        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly Queue<Envelope> _outbox = new();
        private readonly object _outboxGate = new();
        private readonly SemaphoreSlim _outboxSignal = new(0, int.MaxValue);
        private volatile bool _subscribed;

        /// <summary>累计丢弃的事件数，以及上次打告警的时间（限流，避免洪水时刷爆日志）。</summary>
        private long _droppedEvents;
        private long _dropLogAt;

        /// <summary>上一拍推送过进度的文件夹 id。用于对比出被移除的文件夹（folder.removed）。</summary>
        private HashSet<string> _pushedFolderIds = [];

        public async Task RunAsync(CancellationToken serverToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            var pushTask = PushLoopAsync(linked.Token);
            var writeTask = WriteLoopAsync(linked.Token);

            try
            {
                await ReadLoopAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常退出。
            }
            catch (IpcFrameTooLargeException ex)
            {
                if (HostDiagnostics.Log.IsEnabled(LogLevel.Warn))
                {
                    HostDiagnostics.Log.Log(
                        LogEvents.IpcClientGone,
                        LogLevel.Warn,
                        $"断开超限连接：{ex.Message}",
                        [new LogField("exception", ex.GetType().Name)],
                        ex);
                }
            }
            catch (Exception ex)
            {
                if (HostDiagnostics.Log.IsEnabled(LogLevel.Warn))
                {
                    HostDiagnostics.Log.Log(
                        LogEvents.IpcSessionFailed,
                        LogLevel.Warn,
                        $"会话结束：{ex.Message}",
                        [new LogField("stage", "session"), new LogField("exception", ex.GetType().Name)],
                        ex);
                }
            }
            finally
            {
                linked.Cancel();
                try
                {
                    await Task.WhenAll(pushTask, writeTask).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 正常关闭路径。
                }
                catch (Exception ex)
                {
                    if (HostDiagnostics.Log.IsEnabled(LogLevel.Warn))
                    {
                        HostDiagnostics.Log.Log(
                            LogEvents.IpcSessionFailed,
                            LogLevel.Warn,
                            $"会话收尾异常：{ex.Message}",
                            [new LogField("stage", "cleanup"), new LogField("exception", ex.GetType().Name)],
                            ex);
                    }
                }

                _writeGate.Dispose();
                _outboxSignal.Dispose();
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }

        private async Task ReadLoopAsync(CancellationToken ct)
        {
            var reader = new NdjsonReader(pipe);

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(IpcProtocol.MaxFrameBytes, ct).ConfigureAwait(false);
                if (line is null)
                {
                    return;
                }

                if (!NdjsonCodec.TryParse(line, out var request) || request is null)
                {
                    continue;
                }

                // 客户端告别。
                if (request.Event == "bye")
                {
                    return;
                }

                if (request.Id is not int id || request.Method is null)
                {
                    continue;
                }

                Envelope response;
                try
                {
                    var result = await HandleAsync(request, ct).ConfigureAwait(false);
                    response = Envelope.Reply(id, result);
                }
                catch (IpcFaultException ex)
                {
                    response = Envelope.Fail(id, new ErrorDto(ex.Code, "Transient", ex.Message));
                }
                catch (Exception ex)
                {
                    // 未知错误也必须是合法响应，客户端不能因为一个坏请求卡死。
                    response = Envelope.Fail(id, new ErrorDto("FS-5001", "Transient", ex.Message));
                }

                try
                {
                    await WriteAsync(response, ct).ConfigureAwait(false);
                }
                catch (IpcFrameTooLargeException)
                {
                    // 单条响应装不进 1 MiB 帧（典型：大文件的预览/比较）。降级成一条错误响应，
                    // 而不是让写侧异常断掉整条连接 —— 断开让后面所有页面一起失联。
                    // 错误信封只有几百字节，必然写得出去。
                    await WriteAsync(
                        Envelope.Fail(id, new ErrorDto(
                            "FS-5002", "Transient",
                            "响应内容超过 IPC 帧上限（文件过大）：调小 preview.maxBytes，或换更小的文件")),
                        ct).ConfigureAwait(false);
                }
            }
        }

        /// <summary>请求分发。返回值统一为 JsonElement，响应外壳由调用方组装。</summary>
        private async ValueTask<JsonElement> HandleAsync(Envelope request, CancellationToken ct)
        {
            switch (request.Method)
            {
                case IpcProtocol.Methods.Hello:
                {
                    var hello = Read(request, IpcJsonContext.Relaxed.HelloRequestDto)
                                ?? throw new IpcFaultException("FS-5001", "握手参数缺失");
                    var version = IpcVersion.Negotiate(hello.V, [IpcProtocol.Version]);
                    if (version is null)
                    {
                        throw new IpcFaultException("FS-4003", "界面与服务版本不兼容");
                    }

                    return D(new HelloResultDto(version.Value, "fsyncd/0.1.0-demo", IpcProtocol.AllCaps),
                        IpcJsonContext.Relaxed.HelloResultDto);
                }

                case IpcProtocol.Methods.StatusGet:
                    return D(await data.StatusAsync(ct).ConfigureAwait(false), IpcJsonContext.Relaxed.StatusDto);

                case IpcProtocol.Methods.FoldersList:
                    return D(await data.FoldersAsync(ct).ConfigureAwait(false), IpcJsonContext.Relaxed.FolderDtoArray);

                case IpcProtocol.Methods.FoldersGet:
                {
                    var body = FolderRef(request);
                    return D(await data.FolderAsync(body.Id, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.FolderDetailDto);
                }

                case IpcProtocol.Methods.FoldersAdd:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.FolderAddDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.AddFolderAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.CommandResultDto);
                }

                case IpcProtocol.Methods.FoldersRemove:
                    return D(await data.RemoveFolderAsync(FolderRef(request), ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.CommandResultDto);

                case IpcProtocol.Methods.FoldersFailures:
                {
                    var body = FolderRef(request);
                    return D(await data.FailuresAsync(body.Id, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.PageDtoFailureDto);
                }

                case IpcProtocol.Methods.FoldersPause:
                    return D(await data.PauseAsync(FolderRef(request).Id, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.CommandResultDto);

                case IpcProtocol.Methods.FoldersResume:
                    return D(await data.ResumeAsync(FolderRef(request).Id, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.CommandResultDto);

                case IpcProtocol.Methods.FoldersRescan:
                    return D(await data.RescanAsync(FolderRef(request).Id, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.CommandResultDto);

                case IpcProtocol.Methods.FoldersSetAuthority:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.AuthoritySetDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.SetAuthorityAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.CommandResultDto);
                }

                case IpcProtocol.Methods.FoldersSetShare:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.ShareSetDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.SetShareAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.CommandResultDto);
                }

                case IpcProtocol.Methods.FilesList:
                    return D(await data.FilesAsync(FolderRef(request).Id, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.FileListResultDto);

                case IpcProtocol.Methods.FilesPreview:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.FileReadDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.PreviewFileAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.FilePreviewDto);
                }

                case IpcProtocol.Methods.FilesPreviewPage:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.PreviewPageRequestDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.PreviewPageAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.PreviewPageDto);
                }

                case IpcProtocol.Methods.FilesPreviewSeek:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.PreviewSeekRequestDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.PreviewSeekAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.PreviewSeekDto);
                }

                case IpcProtocol.Methods.FilesCompare:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.FileReadDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.CompareFileAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.FileCompareDto);
                }

                case IpcProtocol.Methods.FilesCompareHunks:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.CompareHunksRequestDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.CompareHunksAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.FileHunksDto);
                }

                case IpcProtocol.Methods.FilesRemoteList:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.RemoteDeviceRefDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.RemoteTreeAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.RemoteTreeDto);
                }

                case IpcProtocol.Methods.FilesRemotePreview:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.RemoteReadDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.RemotePreviewAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.FilePreviewDto);
                }

                case IpcProtocol.Methods.FilesRemoteClose:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.RemoteDeviceRefDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    await data.CloseRemoteSessionAsync(body.DeviceId).ConfigureAwait(false);
                    return D(new CommandResultDto(true, "远端会话已关闭"),
                        IpcJsonContext.Relaxed.CommandResultDto);
                }

                case IpcProtocol.Methods.SyncPlan:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.PlanRequestDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.PlanAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.SyncPlanDto);
                }

                case IpcProtocol.Methods.ConflictsList:
                    return D(await data.ConflictsAsync(ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.ConflictDtoArray);

                case IpcProtocol.Methods.ConflictsExplain:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.ConflictResolveDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.ExplainAsync(body.Id, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.ConflictExplainDto);
                }

                case IpcProtocol.Methods.ConflictsResolve:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.ConflictResolveDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.ResolveConflictAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.CommandResultDto);
                }

                case IpcProtocol.Methods.PeersList:
                    return D(data.Peers(), IpcJsonContext.Relaxed.PeerDtoArray);

                case IpcProtocol.Methods.PeersAdd:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.PeerAddDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.AddPeerAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.CommandResultDto);
                }

                case IpcProtocol.Methods.PeersRemove:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.PeerRemoveDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.RemovePeerAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.CommandResultDto);
                }

                case IpcProtocol.Methods.EventsQuery:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.EventQueryDto)
                               ?? new EventQueryDto(null, null, null, 200);
                    return D(data.Events(body), IpcJsonContext.Relaxed.PageDtoEventDto);
                }

                case IpcProtocol.Methods.SettingsGet:
                    return D(data.Settings(), IpcJsonContext.Relaxed.SettingsDto);

                case IpcProtocol.Methods.SettingsUpdate:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.SettingsPatchDto)
                               ?? throw new IpcFaultException("FS-5001", "参数缺失");
                    return D(await data.UpdateSettingsAsync(body, ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.SettingsUpdateResultDto);
                }

                case IpcProtocol.Methods.DiagnosticsBundle:
                    return D(await data.ExportDiagnosticsAsync(ct).ConfigureAwait(false),
                        IpcJsonContext.Relaxed.DiagnosticsResultDto);

                case IpcProtocol.Methods.DaemonShutdown:
                    // 先回执再退出：客户端需要"已受理"的确定回答，而不是靠管道断开去猜。
                    requestShutdown?.Invoke();
                    return D(new CommandResultDto(true, "服务正在停止"), IpcJsonContext.Relaxed.CommandResultDto);

                case IpcProtocol.Methods.Subscribe:
                {
                    var body = Read(request, IpcJsonContext.Relaxed.SubscribeDto)
                               ?? new SubscribeDto([], 0);
                    _subscribed = true;
                    ReplayEvents(body.Since);
                    return D(new CommandResultDto(true, null), IpcJsonContext.Relaxed.CommandResultDto);
                }

                default:
                    throw new IpcFaultException("FS-4004", $"未知方法 {request.Method}");
            }
        }

        /// <summary>订阅后补发客户端错过的事件，与实时推送走同一路径。</summary>
        private void ReplayEvents(long since)
        {
            var page = data.Events(new EventQueryDto(since, null, null, 200));
            foreach (var item in page.Items.OrderBy(e => e.Seq))
            {
                EnqueuePush(IpcProtocol.Events.EventNew, item.Seq, D(item, IpcJsonContext.Relaxed.EventDto));
            }
        }

        /// <summary>每秒刷新一次真实状态并推送。只入队，不被慢客户端拖住。</summary>
        private async Task PushLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    if (!_subscribed)
                    {
                        continue;
                    }

                    try
                    {
                        var tick = await data.TickAsync(ct).ConfigureAwait(false);
                        foreach (var item in tick.NewEvents)
                        {
                            EnqueuePush(IpcProtocol.Events.EventNew, item.Seq,
                                D(item, IpcJsonContext.Relaxed.EventDto));
                        }

                        // 状态与文件夹共用同一轮查询，避免每秒重复读两遍索引。
                        var snapshot = await data.SnapshotAsync(ct).ConfigureAwait(false);
                        EnqueuePush(IpcProtocol.Events.Status, data.NextSeq(),
                            D(snapshot.Status, IpcJsonContext.Relaxed.StatusDto));

                        foreach (var folder in snapshot.Folders)
                        {
                            // 进度可以丢：下一拍就有更新的值（§13.6 背压）。
                            EnqueuePush(IpcProtocol.Events.FolderProgress, data.NextSeq(),
                                D(folder, IpcJsonContext.Relaxed.FolderDto));
                        }

                        // 进度推送是"存在即推"，文件夹被移除后只会从推送里消失；
                        // UI 侧字典没有删除语义，必须显式补一条 folder.removed。
                        var currentIds = snapshot.Folders.Select(f => f.Id).ToHashSet();
                        foreach (var removed in _pushedFolderIds.Where(id => !currentIds.Contains(id)).ToArray())
                        {
                            EnqueuePush(IpcProtocol.Events.FolderRemoved, data.NextSeq(),
                                D(new FolderRefDto(removed), IpcJsonContext.Relaxed.FolderRefDto));
                        }

                        _pushedFolderIds = currentIds;

                        if (tick.ConflictsChanged)
                        {
                            EnqueuePush(IpcProtocol.Events.ConflictsChanged, data.NextSeq(),
                                D(tick.Conflicts, IpcJsonContext.Relaxed.ConflictDtoArray));
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // 一次读库失败不该结束整条推送；下一拍会重试。
                        if (HostDiagnostics.Log.IsEnabled(LogLevel.Warn))
                        {
                            HostDiagnostics.Log.Log(
                                LogEvents.IpcSessionFailed,
                                LogLevel.Warn,
                                $"状态推送失败：{ex.Message}",
                                [new LogField("stage", "push"), new LogField("exception", ex.GetType().Name)],
                                ex);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常退出。
            }
            catch (Exception ex)
            {
                if (HostDiagnostics.Log.IsEnabled(LogLevel.Warn))
                {
                    HostDiagnostics.Log.Log(
                        LogEvents.IpcSessionFailed,
                        LogLevel.Warn,
                        $"推送终止：{ex.Message}",
                        ex);
                }
            }
        }

        /// <summary>
        /// 唯一的写循环。推送和响应都从这里出去，避免两个任务同时抢管道。
        /// 队列满时优先丢 <c>folder.progress</c>，事件一条都不丢。
        /// </summary>
        private async Task WriteLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // 必须真异步等待：同步阻塞会让调用方（RunAsync）卡在这里，
                    // 读循环永远启动不了，握手直接超时。
                    await _outboxSignal.WaitAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);

                    Envelope? next = null;
                    lock (_outboxGate)
                    {
                        if (_outbox.Count > 0)
                        {
                            next = _outbox.Dequeue();
                        }
                    }

                    if (next is null)
                    {
                        continue;
                    }

                    try
                    {
                        await WriteAsync(next, ct).ConfigureAwait(false);
                    }
                    catch (IpcFrameTooLargeException)
                    {
                        // 推送装不进帧：丢这一条并记日志，写循环必须活着 —— 推送是
                        // 每秒重生的状态快照，下一拍会有新的；为它终止循环等于让
                        // 后面所有推送一起陪葬。事件由 D<T> 序列化，正常都远小于帧限。
                        if (HostDiagnostics.Log.IsEnabled(LogLevel.Warn))
                        {
                            HostDiagnostics.Log.Log(
                                LogEvents.IpcSessionFailed,
                                LogLevel.Warn,
                                $"推送超过帧上限，已丢弃：{next.Event}",
                                [new LogField("stage", "push"), new LogField("event", next.Event)]);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常退出。
            }
            catch (Exception ex)
            {
                if (HostDiagnostics.Log.IsEnabled(LogLevel.Warn))
                {
                    HostDiagnostics.Log.Log(
                        LogEvents.IpcSessionFailed,
                        LogLevel.Warn,
                        $"写入终止：{ex.Message}",
                        [new LogField("stage", "write"), new LogField("exception", ex.GetType().Name)],
                        ex);
                }
            }
        }

        private void EnqueuePush(string name, long seq, JsonElement payload) =>
            Enqueue(Envelope.Push(name, seq, payload));

        private void Enqueue(Envelope envelope)
        {
            var dropped = 0;
            lock (_outboxGate)
            {
                if (_outbox.Count >= MaxOutbox)
                {
                    if (envelope.Event == IpcProtocol.Events.FolderProgress)
                    {
                        return;
                    }

                    DropAllProgressLocked();

                    // 进度帧挤完仍然满：订阅者没在读，事件不能无上限堆积（本地内存 DoS）。
                    // 丢最旧的一条；所有事件都带序号，后续推送会带来更新的状态。
                    while (_outbox.Count >= MaxOutboxEvents)
                    {
                        _outbox.Dequeue();
                        dropped++;
                    }
                }

                _outbox.Enqueue(envelope);
            }

            if (dropped > 0)
            {
                LogDroppedEvents(dropped);
            }

            // 队列里可能刚被挤掉过进度帧，信号量允许"多醒一次"，写循环会自行跳过空队列。
            _outboxSignal.Release();
        }

        /// <summary>丢弃事件时按 1 秒限流记一条告警，避免洪水本身把日志写爆。</summary>
        private void LogDroppedEvents(int dropped)
        {
            var total = Interlocked.Add(ref _droppedEvents, dropped);
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _dropLogAt);
            if (now - last < 1000 || Interlocked.CompareExchange(ref _dropLogAt, now, last) != last)
            {
                return;
            }

            if (HostDiagnostics.Log.IsEnabled(LogLevel.Warn))
            {
                HostDiagnostics.Log.Log(
                    LogEvents.IpcSessionFailed,
                    LogLevel.Warn,
                    $"推送积压，已丢弃最旧事件（累计 {total} 条）",
                    [new LogField("stage", "pushdrop"), new LogField("dropped", total.ToString())]);
            }
        }

        /// <summary>把**所有**进度帧挤出去，给必须送达的事件让位（不是只挤最老的一条）。</summary>
        private void DropAllProgressLocked()
        {
            if (!_outbox.Any(e => e.Event == IpcProtocol.Events.FolderProgress))
            {
                return;
            }

            var kept = _outbox.Where(e => e.Event != IpcProtocol.Events.FolderProgress).ToArray();
            _outbox.Clear();
            foreach (var item in kept)
            {
                _outbox.Enqueue(item);
            }
        }

        private Task WriteAsync(Envelope envelope, CancellationToken ct) =>
            NdjsonCodec.WriteAsync(pipe, envelope, _writeGate, ct).AsTask();

        private static FolderRefDto FolderRef(Envelope request) =>
            Read(request, IpcJsonContext.Relaxed.FolderRefDto)
            ?? throw new IpcFaultException("FS-5001", "文件夹参数缺失");

        private static T? Read<T>(Envelope request, JsonTypeInfo<T> info)
            where T : class =>
            request.Params is null ? null : NdjsonCodec.FromElement(request.Params.Value, info);

        private static JsonElement D<T>(T value, JsonTypeInfo<T> info) =>
            JsonSerializer.SerializeToElement(value, info);
    }
}