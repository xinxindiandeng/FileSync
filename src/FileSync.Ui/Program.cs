using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using TKCode.Arc;

namespace FileSync.Ui;

internal static partial class Program
{
    /// <summary>UI 单实例名（UI 设计文档 §5.1）。</summary>
    private const string InstanceMutex = @"Local\FSync.Ui.Desktop";

    // Avalonia 要求在 AppMain 之前不要碰任何 Avalonia 类型；
    // 这里保持最薄，配置全部交给 AppBuilder。
    [STAThread]
    public static void Main(string[] args)
    {
        // 第二个进程不建窗口，只把已有窗口叫到前台。
        using var mutex = new Mutex(true, InstanceMutex, out var isFirst);
        if (!isFirst)
        {
            ActivateExistingWindow();
            return;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>构建 Avalonia 应用；设计器也会调用此方法。</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // 这个 UI 只有文本和表格，GPU 换不来体感；固定软件渲染后可以把 ANGLE 的
            // av_libglesv2.dll（5.1 MB）从发布产物里删掉（审计 §54）。
            .With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] })
            .UseArc(arc => arc.UseArcControls().UseArcCodeEditor())
            .LogToTrace();

    // 隐藏到托盘的窗口没有 MainWindowHandle，按标题兜底查找。
    // LibraryImport 是**精确名**绑定：它不做平台调用的 A/W 后缀探测，
    // 而 user32.dll 只导出 FindWindowW/A、没有 FindWindow。
    // 不写 EntryPoint 时，AOT 下第二个实例一启动就 EntryPointNotFoundException（实测见事件日志）。
    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr FindWindow(string? className, string? windowName);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int cmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    private static void ActivateExistingWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var handle = FindWindow(null, "FSync · 文件同步");
        if (handle == IntPtr.Zero)
        {
            handle = Process.GetProcessesByName("FSync.Desktop")
                .Select(p => p.MainWindowHandle)
                .FirstOrDefault(h => h != IntPtr.Zero);
        }

        if (handle == IntPtr.Zero)
        {
            return;
        }

        ShowWindow(handle, 9); // SW_RESTORE
        SetForegroundWindow(handle);
    }
}
