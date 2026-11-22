namespace FileSync.Ui.Core.State;

/// <summary>
/// 页面五态。每页都必须能表达这五种状态（docs/UI设计文档.md §11.2）；
/// 另加 Incompatible，对应"版本无交集"的专用页。
/// </summary>
public enum PageState
{
    /// <summary>首次握手未完成。骨架屏，不显示 0。</summary>
    Connecting,

    /// <summary>已有数据，正常渲染。</summary>
    Ready,

    /// <summary>数据为空且无错误。</summary>
    Empty,

    /// <summary>方法返回错误，保留旧数据并在顶部提示。</summary>
    Error,

    /// <summary>连接失败或断开。必须全屏降级页。</summary>
    DaemonDown,

    /// <summary>版本无交集。不猜测、不降级。</summary>
    Incompatible,
}

/// <summary>驱动状态机的信号。来自连接层与数据层。</summary>
public enum UiSignal
{
    ConnectStarted,
    Connected,
    DataReady,
    DataEmpty,
    Failed,
    Disconnected,
    IncompatibleVersion,
}

/// <summary>
/// 纯函数状态机。放在 Ui.Core 而不是视图里，
/// 这样"断线 5 秒内进入 DaemonDown"可以被单元测试而不是靠手点。
/// </summary>
public static class PageStateMachine
{
    /// <summary>根据当前状态与信号计算下一个状态。非法转换保持原态。</summary>
    public static PageState Transition(PageState current, UiSignal signal) => signal switch
    {
        UiSignal.ConnectStarted => PageState.Connecting,
        UiSignal.Connected => current == PageState.Connecting || current == PageState.DaemonDown
            ? PageState.Ready
            : current,
        UiSignal.DataReady => current is PageState.Connecting or PageState.Ready or PageState.Empty
            ? PageState.Ready
            : current,
        UiSignal.DataEmpty => current is PageState.Connecting or PageState.Ready or PageState.Empty
            ? PageState.Empty
            : current,
        UiSignal.Failed => current is PageState.DaemonDown or PageState.Incompatible
            ? current
            : PageState.Error,
        UiSignal.Disconnected => PageState.DaemonDown,
        UiSignal.IncompatibleVersion => PageState.Incompatible,
        _ => current,
    };

    /// <summary>给 UI 的短句，集中一处，避免各页面各写一句。</summary>
    public static string Explain(PageState state) => state switch
    {
        PageState.Connecting => "正在连接同步服务…",
        PageState.Ready => string.Empty,
        PageState.Empty => string.Empty,
        PageState.Error => "加载失败，下方数据可能不是最新",
        PageState.DaemonDown => "同步服务未运行",
        PageState.Incompatible => "界面与服务版本不兼容",
        _ => string.Empty,
    };
}
