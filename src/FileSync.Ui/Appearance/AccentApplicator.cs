using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using FileSync.Ui.Core.ViewModels;

namespace FileSync.Ui.Appearance;

/// <summary>
/// 把设置里的强调色落到语义色槽上。
///
/// 为什么不是"在视图里挑颜色"：视图只认 <c>PrimaryBrush</c> 这类语义槽，
/// 三套调色板（Styles.axaml 的 Accent{Blue|Green|Violet}*）才是颜色本身。
/// 这里做的唯一一件事，是按当前主题把选中的那一套**搬**到槽上；
/// 搬完之后所有 DynamicResource 引用自动重绘，视图一行都不用改。
///
/// 失败（调色板缺键、资源被裁掉）时返回 false 且**不覆盖**任何槽：
/// 宁可保持默认蓝，也不要把一半槽换成半套颜色。
/// </summary>
public static class AccentApplicator
{
    /// <summary>
    /// 语义槽 → 调色板键后缀。两边命名必须一一对应：
    /// 槽叫 PrimaryBrush，调色板叫 AccentBluePrimaryBrush；槽叫 FocusRingBrush，就叫 AccentBlueFocusRingBrush。
    /// 不做"给槽名加前缀"的字符串拼接——`PrimaryBorderBrush` 拼出来会和 `AccentBlueBorderBrush` 对不上。
    /// </summary>
    public static readonly (string Slot, string Suffix)[] Slots =
    [
        ("PrimaryBrush", "PrimaryBrush"),
        ("PrimaryHoverBrush", "HoverBrush"),
        ("PrimarySoftBrush", "SoftBrush"),
        ("PrimaryBorderBrush", "BorderBrush"),
        ("FocusRingBrush", "FocusRingBrush"),
        ("OnPrimaryBrush", "OnPrimaryBrush"),
    ];

    /// <summary>把 <paramref name="accent"/> 对应的调色板应用到应用资源。true = 全部槽就位。</summary>
    public static bool Apply(string? accent, ThemeVariant? variant)
    {
        if (Application.Current is not { } app)
        {
            return false;
        }

        var name = AppearanceOptions.NormalizeAccent(accent);
        var prefix = "Accent" + char.ToUpperInvariant(name[0]) + name[1..];
        var theme = EffectiveVariant(variant, app);

        // 先全部找齐再写：中途失败会留下"蓝底绿边"这种半套外观。
        var resolved = new IBrush?[Slots.Length];
        for (var i = 0; i < Slots.Length; i++)
        {
            if (TryResolve(app, prefix + Slots[i].Suffix, theme, out var value) && value is IBrush brush)
            {
                resolved[i] = brush;
            }
            else
            {
                return false;
            }
        }

        for (var i = 0; i < Slots.Length; i++)
        {
            app.Resources[Slots[i].Slot] = resolved[i];
        }

        return true;
    }

    /// <summary>
    /// 主题字典只在给定具体变体时才命中（传 Default / null 一律查不到），
    /// 所以 "跟随系统" 要自己问平台当前是深还是浅。平台也答不上来时按浅色处理：
    /// 浅色是 FluentTheme 的默认，猜错顶多一帧偏亮，不会出现浅底浅字。
    /// </summary>
    private static ThemeVariant EffectiveVariant(ThemeVariant? variant, Application app)
    {
        if (variant is not null && variant != ThemeVariant.Default)
        {
            return variant;
        }

        return app.PlatformSettings?.GetColorValues().ThemeVariant switch
        {
            PlatformThemeVariant.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Light,
        };
    }

    /// <summary>
    /// 调色板定义在 Styles.axaml 的 &lt;Styles.Resources&gt; 里，所以先查应用自身资源、
    /// 再查它的样式层——两处都查不到才算缺失。
    /// </summary>
    private static bool TryResolve(Application app, object key, ThemeVariant variant, out object? value)
    {
        if (app.TryFindResource(key, variant, out value))
        {
            return true;
        }

        // Styles 是 IResourceNode，不是 IResourceHost：它没有"往上找"的能力，只有查自己。
        return ((IResourceNode)app.Styles).TryGetResource(key, variant, out value);
    }
}
