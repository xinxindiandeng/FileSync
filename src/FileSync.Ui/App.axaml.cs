using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using FileSync.Ui.Appearance;
using FileSync.Ui.Core.State;
using FileSync.Ui.Core.ViewModels;
using FileSync.Ui.Views;

namespace FileSync.Ui;

public partial class App : Application
{
    private ShellViewModel? _shell;
    private TrayIcon? _tray;
    private bool _exitRequested;

    /// <summary>托盘"退出界面"发起退出时为 true，窗口不再拦截关闭。</summary>
    public bool IsExiting => _exitRequested;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _shell = new ShellViewModel();
            var shell = _shell;
            var window = new ShellWindow { DataContext = shell };
            desktop.MainWindow = window;

            // 托盘常驻：关窗口只是隐藏，同步继续（§13.2 不变量 3）。
            SetupTray(desktop, window);

            // 先启动连接循环，再尝试拉起演示 daemon。
            // 如果 daemon 已经在运行，Host 的单实例互斥会让新进程立即退出。
            shell.Start();
            shell.TryStartDaemon();

            // 主题与强调色都由设置驱动：设置页改一次，Changed 回调立刻换肤。
            shell.Client.Changed += ApplyAppearance;

            // 主题选"跟随系统"时，操作系统切换深/浅不会走设置变更，
            // 但强调色要为另一套底色重新取值，所以这里也要重算一次。
            ActualThemeVariantChanged += (_, _) => ApplyAccent();

            ApplyAppearance();

            desktop.Exit += async (_, _) =>
            {
                shell.Client.Changed -= ApplyAppearance;
                _tray?.Dispose();
                await shell.DisposeAsync();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// 外观总入口（Changed 已切回 UI 线程）。
    /// 顺序不能换：先定主题变体，强调色才能按当前底色取到对应的那一套。
    /// </summary>
    private void ApplyAppearance()
    {
        ApplyTheme();
        ApplyAccent();
    }

    /// <summary>把设置里的主题应用到整个应用。</summary>
    private void ApplyTheme()
    {
        // 本地文件优先：daemon 不持久化外观设置，每次握手都会把这些字段回成默认值。
        var theme = AppearanceStore.Theme ?? _shell?.Client.Snapshot().Settings?.Theme;
        RequestedThemeVariant = theme switch
        {
            "dark" => ThemeVariant.Dark,
            "light" => ThemeVariant.Light,
            _ => ThemeVariant.Default,
        };
    }

    /// <summary>
    /// 强调色只改语义槽的值，视图里的 DynamicResource 自动重绘。
    /// 调色板缺失时保持默认蓝（见 AccentApplicator）。
    /// </summary>
    private void ApplyAccent()
    {
        var accent = AppearanceStore.Accent ?? _shell?.Client.Snapshot().Settings?.Accent;
        AccentApplicator.Apply(accent, ActualThemeVariant);
    }

    private void SetupTray(IClassicDesktopStyleApplicationLifetime desktop, Window window)
    {
        var open = new NativeMenuItem("打开主界面");
        open.Click += (_, _) => ShowMainWindow(window);

        // "停止服务"和"退出界面"必须是两个不同项：前者停 daemon，后者只关 UI。
        var stopService = new NativeMenuItem("停止服务");
        stopService.Click += async (_, _) =>
        {
            if (_shell is not null)
            {
                await _shell.StopDaemonAsync();
            }
        };

        var exitUi = new NativeMenuItem("退出界面");
        exitUi.Click += (_, _) =>
        {
            _exitRequested = true;
            desktop.Shutdown();
        };

        var menu = new NativeMenu();
        menu.Items.Add(open);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(stopService);
        menu.Items.Add(exitUi);

        _tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://FSync.Desktop/Assets/app.png"))),
            ToolTipText = "FSync 文件同步",
            Menu = menu,
        };
        _tray.Clicked += (_, _) => ShowMainWindow(window);
        TrayIcon.SetIcons(this, new TrayIcons { _tray });
    }

    private static void ShowMainWindow(Window window)
    {
        window.Show();
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
    }
}
