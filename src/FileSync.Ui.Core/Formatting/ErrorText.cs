namespace FileSync.Ui.Core.Formatting;

/// <summary>
/// 错误码 → 人话。集中映射是硬规则（docs/开发文档.md §20.7）：
/// 各页面各写一句的结果是同一个错误出现四种说法。
/// 未知错误码原样显示，方便用户报工单。
/// </summary>
public static class ErrorText
{
    /// <summary>返回标题与可展开的详情。</summary>
    public static (string Title, string Detail) Explain(string? code)
    {
        var text = code switch
        {
            "FS-2003" => ("无法读取文件", "权限不足，或文件被其他程序独占。"),
            "FS-2004" => ("文件已被占用", "另一个程序正在写入该文件，稍后会自动重试。"),
            "FS-3001" => ("连接中断", "网络暂时不可用，正在自动重连。"),
            "FS-4003" => ("界面与服务版本不兼容", "请把界面和服务升级到同一主版本。"),
            "FS-4004" => ("服务不支持该功能", "当前服务版本较旧，界面已隐藏相关操作。"),
            "FS-5001" => ("操作没有完成", "服务返回了临时错误，可以重试。"),
            _ => (string.Empty, string.Empty),
        };

        if (!string.IsNullOrEmpty(text.Item1))
        {
            return text;
        }

        return string.IsNullOrWhiteSpace(code)
            ? ("未知错误", "服务没有提供错误码。")
            : (code, "未知错误，请把错误码提供给支持人员。");
    }

    /// <summary>是否值得显示"重试"按钮。Permanent 类错误重试没有意义。</summary>
    public static bool IsRetryable(string? kind) =>
        !string.Equals(kind, "Permanent", StringComparison.Ordinal);
}
