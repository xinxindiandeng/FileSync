using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FileSync.Ipc;
using FileSync.Ui;
using FileSync.Ui.Appearance;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.State;
using FileSync.Ui.Core.ViewModels;
using FileSync.Ui.Views;

// ─────────────────────────────────────────────────────────────────────────────
// 渲染门禁：把真实窗口渲成 PNG，供人眼评审 + 自动化冒烟。
//
// 用法：dotnet run --project tests/FileSync.Ui.Render -- out/ui-render
// 退出码：0 = 全部断言通过；1 = 有失败（门禁据此变红）。
// ─────────────────────────────────────────────────────────────────────────────

var outDir = args.Length > 0 ? args[0] : Path.Combine("out", "ui-render");
Directory.CreateDirectory(outDir);

AppBuilder.Configure<App>()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions
    {
        UseHeadlessDrawing = false, // 关掉"假绘制"，走 Skia 真渲染
        ShouldRenderOnUIThread = true,
    })
    .UseSkia()
    .WithInterFont()
    .SetupWithoutStarting();

var app = Application.Current!;
var failures = 0;

// 本机历史设置（ui-theme.txt / ui-accent.txt）不能影响门禁产物，否则同一份代码截出两种图。
AppearanceStore.OverrideForTests("light", "blue");

// 阈值：空白走廊 4 KB，最"空"的真实页（连接中）17 KB。取 12 KB 留出余量，
// 又不至于让整块没画出来的页面蒙混过关（control-blank 那条断言就是在证明这一点）。
const long MinBytes = 12_000;

void Check(string name, bool ok, string detail = "")
{
    if (!ok)
    {
        failures++;
    }

    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? $"（{detail}）" : string.Empty)}");
}

static void Pump()
{
    for (var i = 0; i < 8; i++)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }
}

void Theme(ThemeVariant variant)
{
    app.RequestedThemeVariant = variant;
    Pump();
}

// 强调色走的是产品自己的入口：改的是语义槽，视图一行不动。
void Accent(string key, ThemeVariant variant)
{
    var ok = AccentApplicator.Apply(key, variant);
    var prefix = "Accent" + char.ToUpperInvariant(key[0]) + key[1..];
    Check($"强调色 {key}/{variant} 应用成功", ok,
        ok ? $"{AccentApplicator.Slots.Length} 个槽全部就位" : $"{prefix}*Brush 解析失败");
}

(string Path, long Bytes) Shot(Window window, string name, bool expectContent = true, Action<Window>? inspect = null)
{
    window.Show();
    Pump();

    // 检查放在截图之前：窗口此时已经完成样式应用与排版，读到的是"用户真正看到的"取值。
    inspect?.Invoke(window);

    var frame = window.CaptureRenderedFrame();
    var path = Path.Combine(outDir, name + ".png");
    if (frame is null)
    {
        Check($"渲染 {name}", false, "没有拿到帧");
        window.Close();
        Pump();
        return (path, 0);
    }

    frame.Save(path, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    var bytes = new FileInfo(path).Length;
    if (expectContent)
    {
        Check($"渲染 {name}", bytes > MinBytes, $"{frame.PixelSize.Width}×{frame.PixelSize.Height}，{bytes / 1024} KB");
    }
    else
    {
        Console.WriteLine($"INFO  渲染 {name}（对照，不断言阈值）：{bytes / 1024} KB");
    }

    window.Close();
    Pump();
    return (path, bytes);
}

// 侧栏所有可见文字与其**最近一层实色底**的对比度都必须 ≥ WCAG AA（4.5:1）。
//
// 为什么需要它：2026-11-26 侧栏「冲突」在浅色主题下整段消失 —— 它是**元素内容**，不再吃
// 按钮模板塞的局部 Foreground，落到隐式 TextBlock 样式上（浅色主题 = 深色字），
// 而侧栏底色本身是深的。同一份 XAML 在深色主题下完全正常，所以"看一张截图"发现不了。
// 体积阈值只证明"画出了东西"，不证明"看得见" —— 这类缺陷只能量对比度。
void CheckSidebarContrast(Window window, string label)
{
    var sidebar = window.GetVisualDescendants().OfType<Border>()
        .FirstOrDefault(b => b.Classes.Contains("sidebar"));
    if (sidebar is null)
    {
        Check($"{label}：侧栏文字对比度", false, "找不到 Classes=sidebar 的容器");
        return;
    }

    var worst = double.MaxValue;
    var worstText = "";
    var count = 0;

    foreach (var text in sidebar.GetVisualDescendants().OfType<TextBlock>())
    {
        if (!text.IsVisible || string.IsNullOrWhiteSpace(text.Text) || text.Bounds.Width <= 0)
        {
            continue;
        }

        var fg = (text.Foreground as ISolidColorBrush)?.Color;
        var bg = NearestSolidBackground(text) ?? (sidebar.Background as ISolidColorBrush)?.Color;
        if (fg is null || bg is null)
        {
            continue;
        }

        count++;
        var ratio = Contrast(fg.Value, bg.Value);
        if (ratio < worst)
        {
            worst = ratio;
            worstText = text.Text!;
        }
    }

    Check($"{label}：侧栏 {count} 段文字对比度 ≥ 4.5", count > 0 && worst >= 4.5,
        $"最低 {worst:F2}:1（{worstText}）");
}

// 最近的实色底：Button 自身多为 Transparent，真正被看见的是 ContentPresenter / 卡片 / 侧栏。
static Color? NearestSolidBackground(Visual v)
{
    for (var p = v.GetVisualParent(); p is not null; p = p.GetVisualParent())
    {
        var brush = p switch
        {
            Border b => b.Background,
            Panel panel => panel.Background,
            ContentPresenter cp => cp.Background,
            TemplatedControl tc => tc.Background,
            _ => null,
        };

        if (brush is ISolidColorBrush { Color.A: > 0 } solid)
        {
            return solid.Color;
        }
    }

    return null;
}

// WCAG 相对亮度：sRGB 先反伽马，再按 0.2126/0.7152/0.0722 加权。
static double Contrast(Color a, Color b)
{
    var la = Luminance(a);
    var lb = Luminance(b);
    var (hi, lo) = la >= lb ? (la, lb) : (lb, la);
    return (hi + 0.05) / (lo + 0.05);
}

static double Luminance(Color c) =>
    0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

static double Channel(byte v)
{
    var s = v / 255.0;
    return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
}

// ── 空白窗口：证明"体积阈值"确实能区分出没画出东西 ──────────────────────────
Theme(ThemeVariant.Light);
var blankBytes = Shot(new Window { Width = 1180, Height = 760 }, "control-blank", expectContent: false).Bytes;
Check("空白窗口低于阈值（阈值有分辨力）", blankBytes is > 0 and < MinBytes, $"{blankBytes / 1024} KB");

// ── 预置快照：不连 daemon，只灌 StateStore ───────────────────────────────────
var store = Seed();
var client = new SyncClient(store);
var shell = new ShellViewModel(client);
client.MarkSnapshotReady();
Pump();

Check("快照进入 Ready 态", shell.State == PageState.Ready, shell.State.ToString());
Check("侧栏导航可用", shell.CurrentPageKey == "overview");

// ── 概览：浅色 / 深色 / 三套强调色 ───────────────────────────────────────────
Theme(ThemeVariant.Light);
Accent("blue", ThemeVariant.Light);
Shot(new ShellWindow { DataContext = shell }, "shell-overview-light-blue",
    inspect: w => CheckSidebarContrast(w, "浅色"));

var bluePrimary = app.TryFindResource("PrimaryBrush", out var blueValue) ? blueValue : null;
Accent("green", ThemeVariant.Light);
var greenPrimary = app.TryFindResource("PrimaryBrush", out var greenValue) ? greenValue : null;
Check("换强调色后 PrimaryBrush 真的变了", !ReferenceEquals(bluePrimary, greenPrimary), $"{bluePrimary} → {greenPrimary}");
Shot(new ShellWindow { DataContext = shell }, "shell-overview-light-green");

Accent("violet", ThemeVariant.Dark);
Theme(ThemeVariant.Dark);
Shot(new ShellWindow { DataContext = shell }, "shell-overview-dark-violet",
    inspect: w => CheckSidebarContrast(w, "深色"));

// ── 逐页（浅色 + 蓝，回到默认外观）───────────────────────────────────────────
Theme(ThemeVariant.Light);
Accent("blue", ThemeVariant.Light);

foreach (var key in new[] { "folders", "conflicts", "peers", "activity", "settings" })
{
    shell.NavigateCommand.Execute(key);
    Pump();

    // 文件夹页不选中就只剩空态，等于"详情 + 失败项表格"这整块没被审到。
    // 选一个有失败项的：那是详情里最复杂的一屏。
    if (key == "folders" && shell.Folders.Folders.Count > 0)
    {
        shell.Folders.Selected = shell.Folders.Folders[^1];
        Pump();
    }

    Check($"页面切换 {key}", shell.CurrentPageKey == key);
    Shot(new ShellWindow { DataContext = shell }, $"shell-{key}-light-blue");
}

// ── 文件页：树要靠 IPC 拉，这里预置节点后单独渲染（见 README 的诚实边界）──────
// 位置列表与目录树都直接灌：走 Refresh/LoadTreeAsync 会发 IPC 并清空树，
// 截出来是一屏"读取失败"，那不是布局问题，是没服务——对评审没价值。
var filesVm = new FilesViewModel(new SyncClient(Seed()));
filesVm.Locations.Add(new LocationItemViewModel("work", "工作文档", @"G:\工作\文档", isRemote: false));
filesVm.Locations.Add(new LocationItemViewModel("design", "设计素材", @"G:\设计\素材", isRemote: false));
filesVm.Locations.Add(new LocationItemViewModel("nas", "客厅 NAS", "192.168.1.9:8443", isRemote: true));
SeedTree(filesVm);
Shot(new Window { Width = 1000, Height = 680, Content = new FilesView { DataContext = filesVm } },
    "page-files-light-blue");

// ── 连接中：不是"空数据"，而是"还没拿到首个快照" ─────────────────────────────
var connecting = new ShellViewModel(new SyncClient(new StateStore()));
Check("空存储停在连接中", connecting.State == PageState.Connecting, connecting.State.ToString());
Shot(new ShellWindow { DataContext = connecting }, "shell-connecting-light");

Console.WriteLine();
Console.WriteLine(failures == 0
    ? $"渲染门禁通过：输出目录 {outDir}"
    : $"渲染门禁失败 {failures} 项");

return failures == 0 ? 0 : 1;

// ─────────────────────────────────────────────────────────────────────────────

static StateStore Seed()
{
    var store = new StateStore();
    var now = DateTimeOffset.Now;

    var status = new StatusDto(
        DaemonVersion: "0.1.0-demo",
        UptimeSeconds: 7456,
        State: "running",
        Folders: 3,
        PendingFiles: 42,
        BytesPerSec: 2_411_724,
        Conflicts: 1,
        FailedItems: 3,
        TransferredToday: 1_288_490_188);

    var folders = new[]
    {
        new FolderDto("work", "工作文档", @"G:\工作\文档", "primary", "syncing",
            1280, 42, 1238, 0, 12_884_901_888, 8_589_934_592, 2_411_724, now.AddMinutes(-1)),
        new FolderDto("design", "设计素材", @"G:\设计\素材", "mirror", "paused",
            8642, 0, 8642, 3, 48_318_382_080, 48_318_382_080, 0, now.AddHours(-5)),
        new FolderDto("notes", "笔记", @"G:\资料\笔记", "backup", "idle",
            412, 0, 412, 0, 96_468_992, 96_468_992, 0, now.AddSeconds(-30)),
    };

    var conflicts = new[]
    {
        new ConflictDto(
            "conflict-1", @"docs\季度报告.docx", now.AddMinutes(-12),
            new ConflictSideDto("本机 · LAPTOP-2B9C", now.AddMinutes(-40), 2_516_582,
                "3f9a1c4e2b7d5a8f6c0e9b3d1a7f5c2e", null),
            new ConflictSideDto("工作站-02", now.AddMinutes(-39), 2_621_440,
                "7b1e9d4f2a6c8b0e3d5f7a9c1e2b4d6f", null),
            "两端在 13:58 之后各自修改，互不知情",
            "建议保留远端：更新 61 秒，且字节数更大",
            "if-unchanged-1"),
    };

    var peers = new[]
    {
        new PeerDto("LAPTOP-2B9C", "家用笔记本", "online", "192.168.1.30:8443",
            12, 8_388_608, "v1", now.AddSeconds(-8)),
        new PeerDto("NAS-01", "客厅 NAS", "offline", "192.168.1.9:8443",
            0, 0, "v1", now.AddHours(-3)),
    };

    var events = new[]
    {
        new EventDto(1, now.AddSeconds(-20), "info", "work", "已同步 28 个文件（6.4 MB）", null),
        new EventDto(2, now.AddSeconds(-65), "warning", "design", "连续 3 次写入失败：目标磁盘空间不足", "FS-3005"),
        new EventDto(3, now.AddMinutes(-3), "info", "notes", "建立索引完成，共 412 个文件", null),
        new EventDto(4, now.AddMinutes(-9), "error", "work", "与设备 工作站-02 的连接中断", "FS-4002"),
        new EventDto(5, now.AddMinutes(-14), "info", "work", "已连接同步服务", null),
        new EventDto(6, now.AddMinutes(-21), "info", "design", "文件夹已暂停", null),
    };

    var settings = new SettingsDto(
        AutoStart: false,
        CloseToTray: true,
        Language: "zh-CN",
        Theme: "light",
        Accent: "blue",
        Motion: "auto",
        ListenPort: 8443,
        LimitUpKbps: 0,
        LimitDownKbps: 0,
        IndexPath: @"C:\Users\demo\AppData\Local\FSync\index.db",
        LogLevel: "info",
        ConcurrentConnections: 32,
        Version: "0.1.0-demo");

    store.Resync(status, folders, conflicts, peers, events, settings);
    store.MarkConnected();
    return store;
}

// 目录树的节点是公开集合，直接灌即可；不触发 LoadTreeAsync（那会走 IPC 并清空树）。
static void SeedTree(FilesViewModel files)
{
    var nodes = FileTree.Build(
    [
        new FileTreeEntry("docs/季度报告.docx", false, 2_516_582, DateTimeOffset.Now.AddMinutes(-40)),
        new FileTreeEntry("docs/预算表.xlsx", false, 184_320, DateTimeOffset.Now.AddDays(-2)),
        new FileTreeEntry("docs/会议纪要/0903.md", false, 8_192, DateTimeOffset.Now.AddDays(-1)),
        new FileTreeEntry("src/FileSync/Program.cs", false, 4_096, DateTimeOffset.Now.AddHours(-3)),
        new FileTreeEntry("src/FileSync/Styles.axaml", false, 22_528, DateTimeOffset.Now.AddMinutes(-12)),
        new FileTreeEntry("README.md", false, 1_024, DateTimeOffset.Now.AddDays(-6)),
    ]).Roots;

    foreach (var node in nodes)
    {
        files.Roots.Add(node);
    }
}
