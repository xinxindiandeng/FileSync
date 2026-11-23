namespace FileSync.Ui.Core.Connection;

/// <summary>
/// 启动 daemon。真实产品里这一步由安装器/Windows 服务管理器完成；
/// 当前仓库为了让 UI 单独跑起来，提供一个"找不到就启动"的小工具。
/// 注意：它只负责拉起进程，不等待就绪——连接由 IpcClient 的退避重连兜底。
///
/// 查找顺序（第一个存在的就用）：
///   1. <c>FSYNC_DAEMON</c> 环境变量（测试/便携版）；
///   2. UI 同目录（Debug 构建会把 demo daemon 复制过来）；
///   3. <c>%ProgramFiles%\FSync\FileSync.Host.exe</c>（安装器布局）。
/// Release 的 UI 产物**不再内嵌 daemon**：它是独立 AOT 单文件，
/// 否则 UI 的单文件承诺会被一个框架依赖 exe 破坏（审计 P0-3）。
/// </summary>
public static class DaemonLauncher
{
    /// <summary>daemon 可执行文件名。</summary>
    public const string FileName = "FileSync.Host.exe";

    /// <summary>按约定顺序找 daemon 路径；都找不到返回 null。</summary>
    public static string? ResolvePath()
    {
        var fromEnv = Environment.GetEnvironmentVariable("FSYNC_DAEMON");
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv))
        {
            return fromEnv;
        }

        var beside = Path.Combine(AppContext.BaseDirectory, FileName);
        if (File.Exists(beside))
        {
            return beside;
        }

        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "FSync",
            FileName);
        return File.Exists(installed) ? installed : null;
    }

    /// <summary>尝试启动 daemon。</summary>
    public static bool TryStart(out string message)
    {
        var path = ResolvePath();
        if (path is null)
        {
            message = "未找到服务程序 FileSync.Host.exe（可设置 FSYNC_DAEMON 指定路径）";
            return false;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
            {
                // Host 是控制台程序：UseShellExecute=true 会弹出黑窗口盖住 UI，
                // 这里直接无窗口启动，它本来也只通过 IPC 跟 UI 通信。
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(path)!,
                // 孤儿守护：UI 崩溃后 daemon 自动退出，不留无主进程。
                Arguments = $"--parent-pid {Environment.ProcessId}",
            });
            message = "正在启动同步服务…";
            return true;
        }
        catch (Exception ex)
        {
            message = $"启动服务失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>已配置的 daemon 路径（诊断用）。</summary>
    public static string Describe()
    {
        var path = ResolvePath();
        return path ?? "（未找到）";
    }
}
