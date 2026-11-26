namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 外观类设置的可选值。集中在这里的原因：设置页的下拉框、应用启动时的强调色校验、
/// 以及"未知值回默认"的规则必须是同一份清单——三处各写一份，迟早漂移。
/// 只放 key（协议值），显示标题走 <see cref="FilterOption"/>。
/// </summary>
public static class AppearanceOptions
{
    public static readonly IReadOnlyList<FilterOption> Languages =
        [new("zh-CN", "简体中文"), new("en-US", "English")];

    public static readonly IReadOnlyList<FilterOption> Themes =
        [new("system", "跟随系统"), new("light", "浅色"), new("dark", "深色")];

    /// <summary>key 必须与 Styles.axaml 里的 Accent{Pascal}*Brush 前缀对得上（check-ui-tokens 会比对）。</summary>
    public static readonly IReadOnlyList<FilterOption> Accents =
        [new("blue", "蓝色"), new("green", "绿色"), new("violet", "紫色")];

    public static readonly IReadOnlyList<FilterOption> Motions =
        [new("auto", "跟随系统"), new("reduced", "减弱"), new("off", "关闭")];

    public static readonly IReadOnlyList<FilterOption> LogLevels =
        [new("error", "错误"), new("warning", "警告"), new("info", "信息"), new("debug", "调试")];

    public static FilterOption Pick(IReadOnlyList<FilterOption> options, string? key) =>
        options.FirstOrDefault(o => o.Key == key) ?? options[0];

    /// <summary>强调色未知（配置被手改坏 / 老版本值）时回落到默认色，不抛异常。</summary>
    public static string NormalizeAccent(string? key) => Pick(Accents, key?.Trim().ToLowerInvariant()).Key;
}
