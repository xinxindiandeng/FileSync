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
    public string Version { get => _version; private set => SetProperty(ref _version, value); }

    // ── 外观 ──
    // 协议值保留英文（system/light…），界面显示中文标题，二者靠 FilterOption 分离。
    private FilterOption _language = LanguageOptions[0];
    private FilterOption _theme = ThemeOptions[0];
    private FilterOption _accent = AccentOptions[0];
    private FilterOption _motion = MotionOptions[0];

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
    private FilterOption _logLevel = LogLevelOptions[2];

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
    public IReadOnlyList<FilterOption> Languages { get; } = LanguageOptions;
    public IReadOnlyList<FilterOption> Themes { get; } = ThemeOptions;
    public IReadOnlyList<FilterOption> Accents { get; } = AccentOptions;
    public IReadOnlyList<FilterOption> Motions { get; } = MotionOptions;
    public IReadOnlyList<FilterOption> LogLevels { get; } = LogLevelOptions;

    // 静态单例：Refresh 每秒可能被调用，复用同一批实例可避免 ComboBox 选中项抖动。
    private static readonly FilterOption[] LanguageOptions =
        [new("zh-CN", "简体中文"), new("en-US", "English")];
    private static readonly FilterOption[] ThemeOptions =
        [new("system", "跟随系统"), new("light", "浅色"), new("dark", "深色")];
    private static readonly FilterOption[] AccentOptions =
        [new("blue", "蓝色"), new("green", "绿色"), new("violet", "紫色")];
    private static readonly FilterOption[] MotionOptions =
        [new("auto", "跟随系统"), new("reduced", "减弱"), new("off", "关闭")];
    private static readonly FilterOption[] LogLevelOptions =
        [new("error", "错误"), new("warning", "警告"), new("info", "信息"), new("debug", "调试")];

    private static FilterOption Pick(IReadOnlyList<FilterOption> options, string key) =>
        options.FirstOrDefault(o => o.Key == key) ?? options[0];

    public override void Refresh()
    {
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
            Language = Pick(LanguageOptions, settings.Language);
            // 本地保存过的主题优先：daemon 每次握手都回"跟随系统"，不能把用户选择覆盖掉。
            Theme = Pick(ThemeOptions, AppearanceStore.Theme ?? settings.Theme);
            Accent = Pick(AccentOptions, settings.Accent);
            Motion = Pick(MotionOptions, settings.Motion);
            AutoStart = settings.AutoStart;
            CloseToTray = settings.CloseToTray;
            ListenPort = settings.ListenPort;
            LimitUpKbps = settings.LimitUpKbps;
            LimitDownKbps = settings.LimitDownKbps;
            ConcurrentConnections = settings.ConcurrentConnections;
            IndexPath = settings.IndexPath;
            LogLevel = Pick(LogLevelOptions, settings.LogLevel);
            Version = settings.Version;
        }
        finally
        {
            _suppress = false;
        }
    }

    /// <summary>把当前所有值作为补丁提交。字段少，整包提交比逐字段 diff 更短。</summary>
    private void QueueApply()
    {
        if (_suppress)
        {
            return;
        }

        _ = ApplyAsync();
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
