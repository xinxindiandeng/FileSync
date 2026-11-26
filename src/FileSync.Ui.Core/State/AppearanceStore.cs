using System.Text;
using FileSync.Ui.Core.ViewModels;

namespace FileSync.Ui.Core.State;

/// <summary>
/// UI 自有的外观设置（主题 + 强调色）。
/// daemon 按设计不持久化外观字段（HOST-M03），每次握手都会回默认值，
/// 所以跨启动的"用户选择"由这两个本地文件兜底；IPC 协议不动。
/// 纯文本单值 + AOT 安全：不需要 JSON 序列化上下文。
///
/// 为什么不是一个 `key=value` 文件：单值文件的读写路径只有"整份读 / 整份写"，
/// 没有解析器，也就没有"文件被手改坏了一半"的中间态。
/// </summary>
public static class AppearanceStore
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FSync");

    private static readonly string ThemePath = Path.Combine(DirectoryPath, "ui-theme.txt");
    private static readonly string AccentPath = Path.Combine(DirectoryPath, "ui-accent.txt");

    private static bool _loaded;
    private static string? _theme;
    private static string? _accent;

    /// <summary>已保存的主题；没有本地文件返回 null（调用方回退到服务端设置）。</summary>
    public static string? Theme
    {
        get
        {
            EnsureLoaded();
            return _theme;
        }
    }

    /// <summary>已保存的强调色；没有本地文件返回 null（调用方回退到服务端设置）。</summary>
    public static string? Accent
    {
        get
        {
            EnsureLoaded();
            return _accent;
        }
    }

    /// <summary>记住用户在设置页选的主题，并落盘。</summary>
    public static void SaveTheme(string theme) => Save(ThemePath, NormalizeTheme(theme), ref _theme);

    /// <summary>记住用户在设置页选的强调色，并落盘。</summary>
    public static void SaveAccent(string accent) => Save(AccentPath, AppearanceOptions.NormalizeAccent(accent), ref _accent);

    /// <summary>
    /// 渲染/自检接缝：把缓存定成给定值，既不读盘也不写盘。
    /// 截图必须可复现——本机历史上选过的主题不该改变门禁产物。
    /// </summary>
    internal static void OverrideForTests(string? theme, string? accent)
    {
        _loaded = true;
        _theme = NormalizeTheme(theme);
        _accent = accent is null ? null : AppearanceOptions.NormalizeAccent(accent);
    }

    /// <summary>一次启动只碰盘一次：两个值一起读，缺文件只是"没设置"。</summary>
    private static void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        _theme = ReadFile(ThemePath, NormalizeTheme);
        _accent = ReadFile(AccentPath, AppearanceOptions.NormalizeAccent);
    }

    private static string? ReadFile(string path, Func<string?, string?> normalize)
    {
        try
        {
            return File.Exists(path) ? normalize(File.ReadAllText(path)) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Save(string path, string? value, ref string? cache)
    {
        if (value is null)
        {
            return;
        }

        cache = value;

        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllText(path, value, Encoding.UTF8);
        }
        catch (IOException)
        {
            // 写不进去只影响下次启动的默认外观，不能拖垮设置保存。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>只接受协议里定义的三档，文件被手改坏了就当没设置。</summary>
    private static string? NormalizeTheme(string? theme) => theme?.Trim().ToLowerInvariant() switch
    {
        "light" => "light",
        "dark" => "dark",
        "system" => "system",
        _ => null,
    };
}
