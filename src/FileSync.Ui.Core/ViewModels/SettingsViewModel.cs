using FileSync.Ipc;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Mvvm;
using FileSync.Ui.Core.State;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 设置页。交互约定（§9）：没有"保存"按钮，改动即提交；
/// 服务端返回 RestartRequired 时，页面顶部提示需要重启。
/// </summary>
public sealed class SettingsViewModel : PageViewModel
{
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private bool _suppress;
    private string _statusText = string.Empty;
    private bool _restartRequired;
    private string _version = "—";
    private string _capabilityWarning = string.Empty;
    private IReadOnlyList<CapabilityChip> _missingCapabilities = [];

    /// <summary>上一次灌进控件的设置。值没变就不重灌，否则每拍推送都会打断正在编辑的输入框。</summary>
    private SettingsDto? _appliedSettings;

    public SettingsViewModel(SyncClient client) : base(client)
    {
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        RestartCommand = new AsyncRelayCommand(RestartAsync);
    }

    public override string Key => "settings";
    public override string Title => "设置";

    public AsyncRelayCommand ExportCommand { get; }
    public AsyncRelayCommand RestartCommand { get; }

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public bool RestartRequired { get => _restartRequired; private set => SetProperty(ref _restartRequired, value); }

    /// <summary>
    /// 服务能力位缺失时的提示（空 = 无缺口）。界面按位降级是设计，但**不能静默**：
    /// 从旧发布目录启动 UI 时会拉起旧 daemon，用户至少要知道"功能少是因为服务旧"。
    /// </summary>
    public string CapabilityWarning
    {
        get => _capabilityWarning;
        private set
        {
            if (SetProperty(ref _capabilityWarning, value))
            {
                OnPropertyChanged(nameof(HasCapabilityWarning));
            }
        }
    }

    public bool HasCapabilityWarning => _capabilityWarning.Length > 0;

    /// <summary>缺失的能力位（中文标题 + 原始位名作提示）。逐项成标签，避免把一长串位名糊成一段。</summary>
    public IReadOnlyList<CapabilityChip> MissingCapabilities
    {
        get => _missingCapabilities;
        private set
        {
            _missingCapabilities = value;
            OnPropertyChanged(nameof(MissingCapabilities));
            OnPropertyChanged(nameof(MissingCapabilityCountText));
        }
    }

    public string MissingCapabilityCountText => $"缺少 {_missingCapabilities.Count} 项能力";

    private static readonly IReadOnlyDictionary<string, string> CapabilityLabels = new Dictionary<string, string>
    {
        [IpcProtocol.Caps.FoldersFailures] = "失败项列表",
        [IpcProtocol.Caps.FoldersManage] = "文件夹管理",
        [IpcProtocol.Caps.FoldersShare] = "共享权限",
        [IpcProtocol.Caps.FilesRead] = "文件读取",
        [IpcProtocol.Caps.FilesPreviewPage] = "预览分页",
        [IpcProtocol.Caps.FilesPreviewLocate] = "预览定位",
        [IpcProtocol.Caps.FilesCompareHunks] = "差异块对比",
        [IpcProtocol.Caps.FilesRemote] = "远端浏览",
        [IpcProtocol.Caps.FilesRemoteClose] = "关闭远端会话",
        [IpcProtocol.Caps.SyncPlan] = "同步计划",
        [IpcProtocol.Caps.ConflictsResolve] = "冲突裁决",
        [IpcProtocol.Caps.PeersManage] = "设备管理",
        [IpcProtocol.Caps.SettingsUpdate] = "设置保存",
        [IpcProtocol.Caps.Diagnostics] = "诊断包导出",
        [IpcProtocol.Caps.DaemonShutdown] = "服务重启",
    };

    public string Version
    {
        get => _version;
        private set
        {
            if (SetProperty(ref _version, value))
            {
                OnPropertyChanged(nameof(VersionText));
            }
        }
    }

    /// <summary>
    /// 带文案的版本号。放在 VM 而不是 XAML 的 StringFormat：
    /// 文案与格式化属于"呈现前的准备"，视图里只该有一个 Text="{Binding}"。
    /// </summary>
    public string VersionText => $"服务版本：{Version}";

    // ── 外观 ──
    // 协议值保留英文（system/light…），界面显示中文标题，二者靠 FilterOption 分离。
    private FilterOption _language = AppearanceOptions.Languages[0];
    private FilterOption _theme = AppearanceOptions.Themes[0];
    private FilterOption _accent = AppearanceOptions.Accents[0];
    private FilterOption _motion = AppearanceOptions.Motions[0];

    // ── 行为 ──
    private bool _autoStart;
    private bool _closeToTray;

    // ── 网络 ──
    private decimal _listenPort = 8443m;
    private decimal _limitUpKbps;
    private decimal _limitDownKbps;
    private decimal _concurrentConnections = 32m;

    // ── 存储与日志 ──
    private string _indexPath = string.Empty;
    private FilterOption _logLevel = AppearanceOptions.LogLevels[2];

    /// <summary>防抖句柄（见 <see cref="QueueApply"/>）；只取消，不并发提交。</summary>
    private CancellationTokenSource? _applyDebounce;

    public FilterOption Language { get => _language; set { if (SetProperty(ref _language, value)) QueueApply(); } }
    public FilterOption Theme { get => _theme; set { if (SetProperty(ref _theme, value)) QueueApply(); } }
    public FilterOption Accent { get => _accent; set { if (SetProperty(ref _accent, value)) QueueApply(); } }
    public FilterOption Motion { get => _motion; set { if (SetProperty(ref _motion, value)) QueueApply(); } }
    public bool AutoStart { get => _autoStart; set { if (SetProperty(ref _autoStart, value)) QueueApply(); } }
    public bool CloseToTray { get => _closeToTray; set { if (SetProperty(ref _closeToTray, value)) QueueApply(); } }
    public decimal ListenPort { get => _listenPort; set { if (SetProperty(ref _listenPort, value)) QueueApply(); } }
    public decimal LimitUpKbps { get => _limitUpKbps; set { if (SetProperty(ref _limitUpKbps, value)) QueueApply(); } }
    public decimal LimitDownKbps { get => _limitDownKbps; set { if (SetProperty(ref _limitDownKbps, value)) QueueApply(); } }
    public decimal ConcurrentConnections { get => _concurrentConnections; set { if (SetProperty(ref _concurrentConnections, value)) QueueApply(); } }
    public string IndexPath { get => _indexPath; set { if (SetProperty(ref _indexPath, value)) QueueApply(); } }
    public FilterOption LogLevel { get => _logLevel; set { if (SetProperty(ref _logLevel, value)) QueueApply(); } }

    /// <summary>下拉选项。放 VM 里，XAML 不硬编码业务枚举。</summary>
    public IReadOnlyList<FilterOption> Languages { get; } = AppearanceOptions.Languages;
    public IReadOnlyList<FilterOption> Themes { get; } = AppearanceOptions.Themes;
    public IReadOnlyList<FilterOption> Accents { get; } = AppearanceOptions.Accents;
    public IReadOnlyList<FilterOption> Motions { get; } = AppearanceOptions.Motions;
    public IReadOnlyList<FilterOption> LogLevels { get; } = AppearanceOptions.LogLevels;

    private static FilterOption Pick(IReadOnlyList<FilterOption> options, string? key) =>
        AppearanceOptions.Pick(options, key);

    public override void Refresh()
    {
        // 能力位与设置内容无关：老 daemon 可能连 settings.get 都没有，不能因为下面提前返回就漏掉提示。
        var missing = Client.MissingCaps;
        CapabilityWarning = missing.Count == 0
            ? string.Empty
            : $"当前同步服务版本较旧，有 {missing.Count} 项新功能已自动隐藏或降级。请更新或重新安装同步服务。";
        MissingCapabilities = missing
            .Select(cap => new CapabilityChip(cap, CapabilityLabels.GetValueOrDefault(cap, cap)))
            .ToArray();

        var settings = Client.Snapshot().Settings;
        if (settings is null || settings == _appliedSettings)
        {
            return;
        }

        _appliedSettings = settings;

        // 抑制回写：加载设置不能触发一轮新的"保存"。
        _suppress = true;
        try
        {
            Language = Pick(AppearanceOptions.Languages, settings.Language);
            // 本地保存过的主题优先：daemon 每次握手都回"跟随系统"，不能把用户选择覆盖掉。
            Theme = Pick(AppearanceOptions.Themes, AppearanceStore.Theme ?? settings.Theme);
            Accent = Pick(AppearanceOptions.Accents, AppearanceStore.Accent ?? settings.Accent);
            Motion = Pick(AppearanceOptions.Motions, settings.Motion);
            AutoStart = settings.AutoStart;
            CloseToTray = settings.CloseToTray;
            ListenPort = settings.ListenPort;
            LimitUpKbps = settings.LimitUpKbps;
            LimitDownKbps = settings.LimitDownKbps;
            ConcurrentConnections = settings.ConcurrentConnections;
            IndexPath = settings.IndexPath;
            LogLevel = Pick(AppearanceOptions.LogLevels, settings.LogLevel);
            Version = settings.Version;
        }
        finally
        {
            _suppress = false;
        }
    }

    /// <summary>
    /// 250ms 防抖。输入框每敲一个键都会提交一次整包补丁 + daemon 原子写配置，
    /// 打一串路径就是几十次磁盘写入（审计 #6）。合并成"停手后再发"。
    /// </summary>
    private void QueueApply()
    {
        if (_suppress)
        {
            return;
        }

        // 防抖句柄的所有权约定：**创建者不释放自己，由下一个创建者 Cancel + Dispose**。
        // 自己 Dispose 自己会留下"字段指向一个已释放的 CTS"，下一次 Cancel() 直接抛
        // ObjectDisposedException —— 而这是从属性 setter 里抛出去的，用户看到的是
        // "第一次改设置没事，第二次改就崩"。只留下最后一个未被取代的句柄不释放，
        // 它没有定时器也没有登记项，随 VM 一起被回收。
        var cts = new CancellationTokenSource();
        var previous = _applyDebounce;
        _applyDebounce = cts;
        previous?.Cancel();
        previous?.Dispose();

        _ = ApplyDebouncedAsync(cts);
    }

    private async Task ApplyDebouncedAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(250, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 被下一次改动取代：正常退出，不是失败（E2-05 同理，不记错误）。
            return;
        }

        await ApplyAsync();
    }

    private async Task ApplyAsync()
    {
        await _applyGate.WaitAsync();
        try
        {
            var patch = new SettingsPatchDto(
                AutoStart, CloseToTray, Language.Key, Theme.Key, Accent.Key, Motion.Key,
                (int)ListenPort, (int)LimitUpKbps, (int)LimitDownKbps, IndexPath, LogLevel.Key,
                (int)ConcurrentConnections);

            var result = await Client.UpdateSettingsAsync(patch, CancellationToken.None);
            RestartRequired = result.RestartRequired;
            StatusText = result.Message ?? (result.Ok ? "已保存" : "保存失败");

            if (result.Ok)
            {
                // daemon 不回显 UI 自有设置，本地合并一次，开关才不会下一秒弹回去。
                Client.ApplySettingsPatch(patch);
                AppearanceStore.SaveTheme(patch.Theme ?? Theme.Key);
                AppearanceStore.SaveAccent(patch.Accent ?? Accent.Key);
                _appliedSettings = Client.Snapshot().Settings;
            }
            else
            {
                // 失败按设计回滚控件到服务端值（§6.6 验收 3：不允许 UI 与 daemon 不一致）。
                _appliedSettings = null;
                Refresh();
            }
        }
        catch (Exception ex)
        {
            StatusText = $"保存失败：{ex.Message}";
        }
        finally
        {
            _applyGate.Release();
        }
    }

    private async Task ExportAsync()
    {
        try
        {
            var result = await Client.ExportDiagnosticsAsync(CancellationToken.None);
            StatusText = $"诊断包已导出：{result.Path}";
        }
        catch (Exception ex)
        {
            StatusText = $"导出失败：{ex.Message}";
        }
    }

    private async Task RestartAsync()
    {
        StatusText = "正在重启同步服务…";
        try
        {
            await Client.ShutdownDaemonAsync(CancellationToken.None);

            // 等旧进程真正退出：单实例互斥体没释放就拉起新进程，新进程会以"已在运行"直接退出。
            for (var i = 0; i < 30 && Client.IsConnected; i++)
            {
                await Task.Delay(100);
            }

            await Task.Delay(200);

            if (DaemonLauncher.TryStart(out var message))
            {
                RestartRequired = false;
                StatusText = "服务正在重启，界面会自动重连…";
            }
            else
            {
                StatusText = message;
            }
        }
        catch (Exception ex)
        {
            StatusText = $"重启失败：{ex.Message}";
        }
    }
}

/// <summary>设置页上的一枚缺失能力标签。<see cref="Key"/> 是协议位名，放在悬停提示里。</summary>
public sealed record CapabilityChip(string Key, string Label);
