using System.Text;

namespace FileSync.Ui.Core.State;

/// <summary>
/// UI 自有的外观设置（目前只有主题）。
/// daemon 按设计不持久化外观字段（HOST-M03），每次握手都会回默认值，
/// 所以跨启动的"用户选择"由这个本地文件兜底；IPC 协议不动。
/// 纯文本单值 + AOT 安全：不需要 JSON 序列化上下文。
/// </summary>
public static class AppearanceStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FSync",
        "ui-theme.txt");

    private static bool _loaded;
    private static string? _theme;

    /// <summary>已保存的主题；没有本地文件返回 null（调用方回退到服务端设置）。</summary>
    public static string? Theme
    {
        get
        {
            EnsureLoaded();
            return _theme;
        }
    }

    /// <summary>记住用户在设置页选的主题，并落盘。</summary>
    public static void SaveTheme(string theme)
    {
        var normalized = Normalize(theme);
        if (normalized is null)
        {
            return;
        }

        _theme = normalized;
        _loaded = true;

        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(FilePath, normalized, Encoding.UTF8);
        }
        catch (IOException)
        {
            // 写不进去只影响下次启动的默认外观，不能拖垮设置保存。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        try
        {
            _theme = File.Exists(FilePath) ? Normalize(File.ReadAllText(FilePath)) : null;
        }
        catch (IOException)
        {
            _theme = null;
        }
        catch (UnauthorizedAccessException)
        {
            _theme = null;
        }
    }

    /// <summary>只接受协议里定义的三档，文件被手改坏了就当没设置。</summary>
    private static string? Normalize(string? theme) => theme?.Trim().ToLowerInvariant() switch
    {
        "light" => "light",
        "dark" => "dark",
        "system" => "system",
        _ => null,
    };
}
