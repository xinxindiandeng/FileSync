using FileSync.Ipc;

namespace FileSync.Ui.Core.State;

/// <summary>
/// 事件合并存储。三条规则（docs/UI设计文档.md §11.3）：
///   1. seq 去重：seq 不大于 lastSeq 的事件直接丢弃；
///   2. 合并优先于追加：进度按 id 覆盖，事件才追加；
///   3. UI 不计算业务量：这里只存 daemon 给的值。
/// 读线程与 UI 线程都会访问，因此所有读写都在同一把锁内完成。
/// </summary>
public sealed class StateStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, FolderDto> _folders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConflictDto> _conflicts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PeerDto> _peers = new(StringComparer.Ordinal);
    private readonly List<EventDto> _events = [];
    private StatusDto? _status;
    private SettingsDto? _settings;
    private long _lastSeq;
    private DateTimeOffset? _lastConnectedAt;

    /// <summary>事件是否全部被丢弃过。UI 收到后应全量刷新一次。</summary>
    public bool DropDetected { get; private set; }

    /// <summary>连接建立时记录时间，用于 DaemonDown 页的"上次连接"。</summary>
    public void MarkConnected() => _lastConnectedAt = DateTimeOffset.Now;

    /// <summary>应用一条服务端推送。未知事件忽略，坏载荷忽略。</summary>
    public void Apply(Envelope envelope)
    {
        if (envelope.Event is null)
        {
            return;
        }

        lock (_gate)
        {
            // 规则 1：seq 去重。没有 seq 的事件（若未来出现）按不过期处理。
            if (envelope.Seq is long seq)
            {
                if (seq <= _lastSeq)
                {
                    return;
                }

                _lastSeq = seq;
            }

            switch (envelope.Event)
            {
                case IpcProtocol.Events.Status:
                    ApplyStatus(envelope.Payload);
                    break;
                case IpcProtocol.Events.FolderProgress:
                case IpcProtocol.Events.FolderState:
                    ApplyFolder(envelope.Payload);
                    break;
                case IpcProtocol.Events.FolderRemoved:
                    ApplyFolderRemoved(envelope.Payload);
                    break;
                case IpcProtocol.Events.ConflictsChanged:
                    ApplyConflicts(envelope.Payload);
                    break;
                case IpcProtocol.Events.PeerState:
                    ApplyPeer(envelope.Payload);
                    break;
                case IpcProtocol.Events.EventNew:
                    ApplyEvent(envelope.Payload);
                    break;
            }
        }
    }

    /// <summary>
    /// 全量重同步。收到 dropped 标记或 resync 时调用，
    /// 保证 UI 不会因为丢过事件而永久落后。
    /// </summary>
    public void Resync(
        StatusDto? status,
        IEnumerable<FolderDto> folders,
        IEnumerable<ConflictDto> conflicts,
        IEnumerable<PeerDto> peers,
        IEnumerable<EventDto> events,
        SettingsDto? settings)
    {
        lock (_gate)
        {
            _status = status;
            _settings = settings;
            _folders.Clear();
            foreach (var folder in folders)
            {
                _folders[folder.Id] = folder;
            }

            _conflicts.Clear();
            foreach (var conflict in conflicts)
            {
                _conflicts[conflict.Id] = conflict;
            }

            _peers.Clear();
            foreach (var peer in peers)
            {
                _peers[peer.DeviceId] = peer;
            }

            _events.Clear();
            _events.AddRange(events.OrderByDescending(e => e.Seq).Take(500));
            if (_events.Count > 0)
            {
                _lastSeq = Math.Max(_lastSeq, _events.Max(e => e.Seq));
            }

            DropDetected = false;
        }
    }

    /// <summary>
    /// 把 UI 刚提交的补丁合并进本地快照。
    /// daemon 对语言/主题/托盘等 UI 自有设置只回执不落盘，合并后界面才不会每秒被弹回默认值。
    /// </summary>
    public void PatchSettings(SettingsPatchDto patch)
    {
        lock (_gate)
        {
            if (_settings is null)
            {
                return;
            }

            _settings = _settings with
            {
                AutoStart = patch.AutoStart ?? _settings.AutoStart,
                CloseToTray = patch.CloseToTray ?? _settings.CloseToTray,
                Language = patch.Language ?? _settings.Language,
                Theme = patch.Theme ?? _settings.Theme,
                Accent = patch.Accent ?? _settings.Accent,
                Motion = patch.Motion ?? _settings.Motion,
                ListenPort = patch.ListenPort ?? _settings.ListenPort,
                LimitUpKbps = patch.LimitUpKbps ?? _settings.LimitUpKbps,
                LimitDownKbps = patch.LimitDownKbps ?? _settings.LimitDownKbps,
                // daemon 对空索引路径视为"不修改"，这里保持同一语义。
                IndexPath = string.IsNullOrWhiteSpace(patch.IndexPath) ? _settings.IndexPath : patch.IndexPath,
                LogLevel = patch.LogLevel ?? _settings.LogLevel,
                ConcurrentConnections = patch.ConcurrentConnections ?? _settings.ConcurrentConnections,
            };
        }
    }

    /// <summary>生成不可变快照。排序规则固定，避免每次刷新顺序抖动。</summary>
    public AppSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new AppSnapshot(
                _status,
                _folders.Values.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray(),
                _conflicts.Values.OrderByDescending(c => c.DetectedAt).ToArray(),
                _peers.Values.OrderBy(p => p.Name, StringComparer.Ordinal).ToArray(),
                _events.OrderByDescending(e => e.Seq).ToArray(),
                _settings,
                _lastSeq,
                _lastConnectedAt);
        }
    }

    private void ApplyStatus(System.Text.Json.JsonElement? payload)
    {
        var dto = Read<StatusDto>(payload, IpcJsonContext.Default.StatusDto);
        if (dto is not null)
        {
            _status = dto;
        }
    }

    private void ApplyFolder(System.Text.Json.JsonElement? payload)
    {
        var dto = Read<FolderDto>(payload, IpcJsonContext.Default.FolderDto);
        if (dto is not null)
        {
            _folders[dto.Id] = dto;
        }
    }

    /// <summary>folder.removed 只带 id：进度推送是"存在即推"，缺席不带信息，删除必须显式说。</summary>
    private void ApplyFolderRemoved(System.Text.Json.JsonElement? payload)
    {
        var dto = Read<FolderRefDto>(payload, IpcJsonContext.Default.FolderRefDto);
        if (dto is not null)
        {
            _folders.Remove(dto.Id);
        }
    }

    private void ApplyConflicts(System.Text.Json.JsonElement? payload)
    {
        var list = Read<ConflictDto[]>(payload, IpcJsonContext.Default.ConflictDtoArray);
        if (list is null)
        {
            return;
        }

        _conflicts.Clear();
        foreach (var conflict in list)
        {
            _conflicts[conflict.Id] = conflict;
        }
    }

    private void ApplyPeer(System.Text.Json.JsonElement? payload)
    {
        var dto = Read<PeerDto>(payload, IpcJsonContext.Default.PeerDto);
        if (dto is not null)
        {
            _peers[dto.DeviceId] = dto;
        }
    }

    private void ApplyEvent(System.Text.Json.JsonElement? payload)
    {
        var dto = Read<EventDto>(payload, IpcJsonContext.Default.EventDto);
        if (dto is null)
        {
            return;
        }

        _events.Insert(0, dto);

        // 时间线只保留最近 500 条，避免长时间运行内存无界增长。
        if (_events.Count > 500)
        {
            _events.RemoveRange(500, _events.Count - 500);
        }
    }

    private static T? Read<T>(System.Text.Json.JsonElement? element, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
        where T : class =>
        element is null ? null : NdjsonCodec.FromElement(element.Value, info);
}
