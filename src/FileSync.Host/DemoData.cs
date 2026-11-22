using FileSync.Ipc;

namespace FileSync.Host;

/// <summary>
/// 演示数据与业务模拟。
/// 真实产品中这些职责属于 Storage / Engine，本文件只是让 UI 有真实形状的数据可看：
///   * 每秒推进一次进度，让"同步中"不是静态截图；
///   * 事件与推送共用同一个 seq 生成器，保证客户端去重逻辑被真正走到；
///   * 所有命令都返回 UI 需要的结构，不返回"假成功"。
/// </summary>
public sealed class DemoData
{
    private readonly object _gate = new();
    private readonly Dictionary<string, FolderDto> _folders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConflictDto> _conflicts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PeerDto> _peers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<FailureDto>> _failures = new(StringComparer.Ordinal);
    private readonly List<EventDto> _events = [];
    private SettingsDto _settings;
    private long _seq;
    private long _transferredToday;
    private bool _conflictsDirty;
    private int _tick;

    public DemoData()
    {
        var now = DateTimeOffset.Now;

        AddFolder(new FolderDto(
            "work", "工作文档", @"C:\Users\Administrator\Documents\Work", "peer", "syncing",
            1240, 12, 1228, 2, 2_600_000_000, 1_920_000_000, 1_250_000, now.AddSeconds(-30)));

        AddFolder(new FolderDto(
            "photos", "照片备份", @"D:\Photos", "backup", "idle",
            8462, 0, 8462, 0, 40_000_000_000, 40_000_000_000, 0, now.AddMinutes(-5)));

        AddFolder(new FolderDto(
            "project", "项目代码", @"C:\Dev\Project", "mirror", "error",
            3200, 3, 3197, 3, 800_000_000, 790_000_000, 0, now.AddMinutes(-2)));

        _failures["work"] =
        [
            new FailureDto("财务/2025-报销.xlsx", "read", "FS-2003", "权限不足或文件被独占", 3, "retrying"),
            new FailureDto("合同/签署页.pdf", "read", "FS-2004", "文件正被其他程序写入", 1, "retrying"),
        ];
        _failures["photos"] = [];
        _failures["project"] =
        [
            new FailureDto("obj/Debug/large.pdb", "write", "FS-2004", "写入时目标被占用", 5, "quarantined"),
            new FailureDto("node_modules/.cache/x", "scan", "FS-3001", "路径过长，已跳过", 0, "skipped"),
            new FailureDto("dist/app.bin", "verify", "FS-5001", "校验不一致", 2, "retrying"),
        ];

        _conflicts["c1"] = new ConflictDto(
            "c1", "工作文档/季度报告.xlsx", now.AddMinutes(-10),
            new ConflictSideDto("DESKTOP-7F3A", now.AddMinutes(-10), 2_100_000,
                "9f2c41b8a7d34e6f9a0c1b2d3e4f5061728394a5b6c7d8e9f0a1b2c3d4e5f607", null),
            new ConflictSideDto("LAPTOP-2B9C", now.AddMinutes(-8), 2_250_000,
                "3a7e19c2b4d66f80a1b2c3d4e5f60718293a4b5c6d7e8f901a2b3c4d5e6f70819", null),
            "两端在离线期间都修改了同一文件", "保留较新版本，另一个版本自动改名保留", "v1:c1:abc");

        _conflicts["c2"] = new ConflictDto(
            "c2", "照片备份/2026/团建合影.jpg", now.AddHours(-3),
            new ConflictSideDto("DESKTOP-7F3A", now.AddHours(-3), 8_400_000,
                "b1c2d3e4f5061728394a5b6c7d8e9f0a1b2c3d4e5f60718293a4b5c6d7e8f9012", null),
            new ConflictSideDto("NAS-01", now.AddHours(-3).AddMinutes(-20), 8_450_000,
                "c2d3e4f5061728394a5b6c7d8e9f0a1b2c3d4e5f60718293a4b5c6d7e8f90123a", null),
            "同名文件内容不同（拍摄角度不同）", "两张都保留，同名文件加设备后缀", "v1:c2:def");

        _peers["NAS-01"] = new PeerDto("NAS-01", "NAS-01", "online", "192.168.1.20:8443",
            4, 3_200_000, "tcp/1", now.AddSeconds(-20));
        _peers["LAPTOP-2B9C"] = new PeerDto("LAPTOP-2B9C", "LAPTOP-2B9C", "offline", "—",
            0, 0, "tcp/1", now.AddHours(-2));
        _peers["PHONE-LIN"] = new PeerDto("PHONE-LIN", "PHONE-LIN", "online", "192.168.1.33:8443",
            22, 800_000, "quic/1", now.AddMinutes(-1));

        _settings = new SettingsDto(
            true, true, "zh-CN", "system", "blue", "auto",
            8443, 0, 0, @"C:\ProgramData\FSync\index.db", "info", 32, "0.1.0-demo");

        AddEvent("info", "work", "增量扫描完成，发现 12 个变更");
        AddEvent("info", "project", "开始同步 3 个变更");
        AddEvent("warning", "project", "3 个文件写入失败，已进入重试队列", "FS-2004");
        AddEvent("info", "photos", "照片备份完成，共 8462 个文件");
        AddEvent("info", "work", "与 NAS-01 完成一次增量交换");
        AddEvent("error", "project", "校验不一致：dist/app.bin", "FS-5001");
        AddEvent("info", "work", "季度报告.xlsx 产生冲突，等待裁决");
    }

    /// <summary>全局单调序号。事件与推送都从这里取，客户端才能统一去重。</summary>
    public long NextSeq() => Interlocked.Increment(ref _seq);

    /// <summary>当前全局状态。</summary>
    public StatusDto Status()
    {
        lock (_gate)
        {
            var syncingRate = _folders.Values.Where(f => f.State == "syncing").Sum(f => f.BytesPerSec);
            return new StatusDto(
                _settings.Version,
                3600 + _tick,
                "running",
                _folders.Count,
                _folders.Values.Sum(f => f.Pending),
                syncingRate,
                _conflicts.Count,
                _folders.Values.Sum(f => f.Failures),
                _transferredToday);
        }
    }

    public FolderDto[] Folders()
    {
        lock (_gate)
        {
            return _folders.Values.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
        }
    }

    public FolderDetailDto Folder(string id)
    {
        lock (_gate)
        {
            var folder = _folders.TryGetValue(id, out var found) ? found : throw new DemoException("FS-5001", "文件夹不存在");
            var failures = _failures.TryGetValue(id, out var list) ? list : [];
            return new FolderDetailDto(
                folder,
                failures.Count(f => f.Code == "FS-2003"),
                failures.Count(f => f.Status == "quarantined"),
                failures.Count(f => f.Status == "skipped"));
        }
    }

    public PageDto<FailureDto> Failures(string id)
    {
        lock (_gate)
        {
            var list = _failures.TryGetValue(id, out var found) ? found.ToArray() : [];
            return new PageDto<FailureDto>(list, null);
        }
    }

    public ConflictDto[] Conflicts()
    {
        lock (_gate)
        {
            return _conflicts.Values.OrderByDescending(c => c.DetectedAt).ToArray();
        }
    }

    public ConflictExplainDto Explain(string id)
    {
        lock (_gate)
        {
            var c = FindConflict(id);
            return new ConflictExplainDto(c.Local, c.Remote, c.Reason, c.Suggestion);
        }
    }

    public PeerDto[] Peers()
    {
        lock (_gate)
        {
            return _peers.Values.OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
        }
    }

    public PageDto<EventDto> Events(EventQueryDto query)
    {
        lock (_gate)
        {
            var items = _events
                .Where(e => query.Since is null || e.Seq > query.Since)
                .Where(e => string.IsNullOrEmpty(query.Level) || e.Level == query.Level)
                .Where(e => string.IsNullOrEmpty(query.FolderId) || e.Folder == query.FolderId)
                .Take(Math.Clamp(query.Limit, 1, 500))
                .ToArray();
            return new PageDto<EventDto>(items, null);
        }
    }

    public SettingsDto Settings() => _settings;

    public CommandResultDto Pause(string id)
    {
        lock (_gate)
        {
            var folder = FindFolder(id);
            _folders[id] = folder with { State = "paused", BytesPerSec = 0 };
            AddEvent("info", folder.Name, "已暂停同步");
            return new CommandResultDto(true, "已暂停");
        }
    }

    public CommandResultDto Resume(string id)
    {
        lock (_gate)
        {
            var folder = FindFolder(id);
            _folders[id] = folder with { State = "syncing", BytesPerSec = Math.Max(1_000_000, folder.BytesPerSec) };
            AddEvent("info", folder.Name, "已恢复同步");
            return new CommandResultDto(true, "已恢复");
        }
    }

    public CommandResultDto Rescan(string id)
    {
        lock (_gate)
        {
            var folder = FindFolder(id);
            _folders[id] = folder with
            {
                State = "syncing",
                Done = 0,
                Pending = folder.Files,
                DoneBytes = 0,
                BytesPerSec = 2_000_000,
            };
            AddEvent("info", folder.Name, "已开始重新扫描");
            return new CommandResultDto(true, "已开始重新扫描");
        }
    }

    public CommandResultDto ResolveConflict(ConflictResolveDto request)
    {
        lock (_gate)
        {
            var conflict = FindConflict(request.Id);
            if (!string.Equals(conflict.IfUnchanged, request.IfUnchanged, StringComparison.Ordinal))
            {
                return new CommandResultDto(false, "冲突状态已变化，请刷新后重试");
            }

            var keep = request.Keep switch
            {
                "local" => "保留本地版本",
                "remote" => "保留远端版本",
                "both" => "两份都保留",
                _ => null,
            };
            if (keep is null)
            {
                return new CommandResultDto(false, "未知的裁决选项");
            }

            _conflicts.Remove(request.Id);
            // 标记脏：下一次 tick 才会把新的冲突列表推给 UI，
            // 否则界面依据本地快照重建列表，会把已裁决的卡片又画回来。
            _conflictsDirty = true;
            AddEvent("info", "work", $"冲突已裁决：{Path.GetFileName(conflict.Path)}（{keep}）");
            return new CommandResultDto(true, "已提交裁决");
        }
    }

    public CommandResultDto AddPeer(PeerAddDto request)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(request.DeviceId) || string.IsNullOrWhiteSpace(request.Fingerprint))
            {
                return new CommandResultDto(false, "设备 ID 与指纹不能为空");
            }

            _peers[request.DeviceId] = new PeerDto(
                request.DeviceId, request.DeviceId, "offline",
                string.IsNullOrWhiteSpace(request.Address) ? "—" : request.Address,
                0, 0, "tcp/1", DateTimeOffset.Now);
            AddEvent("info", "peers", $"已添加设备 {request.DeviceId}，等待首次握手");
            return new CommandResultDto(true, "设备已添加");
        }
    }

    public CommandResultDto RemovePeer(PeerRemoveDto request)
    {
        lock (_gate)
        {
            if (!_peers.Remove(request.DeviceId))
            {
                return new CommandResultDto(false, "设备不存在");
            }

            AddEvent("warning", "peers", $"已移除设备 {request.DeviceId}");
            return new CommandResultDto(true, "设备已移除");
        }
    }

    public SettingsUpdateResultDto UpdateSettings(SettingsPatchDto patch)
    {
        lock (_gate)
        {
            var old = _settings;
            var updated = old with
            {
                AutoStart = patch.AutoStart ?? old.AutoStart,
                CloseToTray = patch.CloseToTray ?? old.CloseToTray,
                Language = patch.Language ?? old.Language,
                Theme = patch.Theme ?? old.Theme,
                Accent = patch.Accent ?? old.Accent,
                Motion = patch.Motion ?? old.Motion,
                ListenPort = patch.ListenPort ?? old.ListenPort,
                LimitUpKbps = patch.LimitUpKbps ?? old.LimitUpKbps,
                LimitDownKbps = patch.LimitDownKbps ?? old.LimitDownKbps,
                IndexPath = patch.IndexPath ?? old.IndexPath,
                LogLevel = patch.LogLevel ?? old.LogLevel,
                ConcurrentConnections = patch.ConcurrentConnections ?? old.ConcurrentConnections,
            };

            var restart = updated.ListenPort != old.ListenPort || updated.IndexPath != old.IndexPath;
            _settings = updated;
            AddEvent("info", "settings", "设置已更新");
            return new SettingsUpdateResultDto(true, restart, restart ? "已保存，部分设置需要重启服务" : "已保存");
        }
    }

    /// <summary>生成一份真实的诊断文本文件，让 UI 的"已导出"不是假动作。</summary>
    public DiagnosticsResultDto ExportDiagnostics()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fsync-diagnostics");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"fsync-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

        var lines = new List<string>
        {
            $"导出时间：{DateTimeOffset.Now:O}",
            $"服务版本：{_settings.Version}",
            $"文件夹：{_folders.Count}，冲突：{_conflicts.Count}，设备：{_peers.Count}",
            string.Empty,
            "— 最近事件 —",
        };
        lock (_gate)
        {
            lines.AddRange(_events.Select(e => $"{e.At:HH:mm:ss} [{e.Level}] {e.Folder} {e.Message}"));
        }

        File.WriteAllLines(path, lines);
        var info = new FileInfo(path);
        AddEvent("info", "diagnostics", $"诊断包已导出：{path}");
        return new DiagnosticsResultDto(path, info.Length);
    }

    /// <summary>
    /// 每秒推进一次模拟状态。返回本 tick 新产生的事件与冲突是否变化，
    /// 由推送循环决定怎么发给客户端。
    /// </summary>
    public TickResult Tick()
    {
        var produced = new List<EventDto>();
        var conflictsChanged = false;

        lock (_gate)
        {
            _tick++;
            conflictsChanged = _conflictsDirty;
            _conflictsDirty = false;

            foreach (var (id, folder) in _folders.ToArray())
            {
                if (folder.State != "syncing")
                {
                    continue;
                }

                var rate = Math.Max(folder.BytesPerSec, 800_000);
                var done = Math.Min(folder.TotalBytes, folder.DoneBytes + rate);
                var pending = Math.Max(0, folder.Pending - 1);
                var finished = done >= folder.TotalBytes && pending == 0;

                _folders[id] = folder with
                {
                    DoneBytes = done,
                    Done = Math.Min(folder.Files, folder.Done + 1),
                    Pending = pending,
                    BytesPerSec = finished ? 0 : rate,
                    State = finished ? "idle" : "syncing",
                    LastSyncedAt = DateTimeOffset.Now,
                };

                _transferredToday += rate;

                if (finished)
                {
                    produced.Add(AddEvent("info", folder.Name, "文件夹已完成同步"));
                }
            }

            // 每 4 秒补一条扫描事件，让活动页有持续但不刷屏的内容。
            if (_tick % 4 == 0)
            {
                var target = _folders.Values.ElementAt(_tick % Math.Max(1, _folders.Count));
                produced.Add(AddEvent("info", target.Name, $"增量扫描完成，发现 {_tick % 7 + 1} 个变更"));
            }
        }

        return new TickResult(produced, conflictsChanged, Conflicts());
    }

    private void AddFolder(FolderDto folder)
    {
        _folders[folder.Id] = folder;
        _failures.TryAdd(folder.Id, []);
    }

    private EventDto AddEvent(string level, string folder, string message, string? code = null)
    {
        var dto = new EventDto(NextSeq(), DateTimeOffset.Now, level, folder, message, code);
        _events.Insert(0, dto);
        if (_events.Count > 500)
        {
            _events.RemoveRange(500, _events.Count - 500);
        }

        return dto;
    }

    private FolderDto FindFolder(string id) =>
        _folders.TryGetValue(id, out var folder) ? folder : throw new DemoException("FS-5001", "文件夹不存在");

    private ConflictDto FindConflict(string id) =>
        _conflicts.TryGetValue(id, out var conflict) ? conflict : throw new DemoException("FS-5001", "冲突不存在或已被处理");

    /// <summary>一次 tick 的推送素材。</summary>
    public sealed record TickResult(IReadOnlyList<EventDto> NewEvents, bool ConflictsChanged, ConflictDto[] Conflicts);
}

/// <summary>演示服务的业务异常，带错误码。</summary>
public sealed class DemoException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
