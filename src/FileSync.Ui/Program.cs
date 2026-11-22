using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using TKCode.Arc;

namespace FileSync.Ui;

internal static class Program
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
            .WithInterFont()
            .UseArc(arc => arc.UseArcControls())
            .LogToTrace();

    // 隐藏到托盘的窗口没有 MainWindowHandle，按标题兜底查找。
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string windowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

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
