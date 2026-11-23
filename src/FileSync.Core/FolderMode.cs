namespace FileSync.Core;

/// <summary>
/// 同步根的方向模式（配置里 <c>mode</c> 的取值）。
///
/// 它与 <see cref="AuthorityPolicy"/> 是**两条不同的轴**：
/// 方向模式回答"这个目录能不能向外提供数据、能不能接收对端数据"，
/// 权威策略回答"两边同时改了同一路径时谁赢"。把它们合成一个枚举会让
/// "mirror 的主端"还要再说一遍主端是谁，配置会立刻出现自相矛盾的组合。
/// </summary>
public enum FolderMode
{
    /// <summary>默认：既收也发。</summary>
    SendReceive = 0,

    /// <summary>只发不收：本目录是"发布源"，对端可以拉，本地不接收对端变更。</summary>
    SendOnly = 1,

    /// <summary>只收不发：本目录是"镜像副本"，接收对端变更，本地变更（含删除）不外传。</summary>
    ReceiveOnly = 2,
}

/// <summary>
/// CORE-M08 的姊妹：方向模式的解析与判定。纯函数、无 I/O、大小写不敏感。
///
/// 配置文本与枚举刻意分开：配置值是用户手写的契约（<c>sendReceive</c>），
/// 枚举是代码里的分支；<see cref="ToConfigString"/> 负责把任何写法收敛回契约文本，
/// 否则配置文件里会同时出现 <c>SendOnly</c> 与 <c>sendOnly</c>，diff 变成噪音。
/// </summary>
public static class FolderModes
{
    /// <summary>解析配置文本。空白失败、未知值失败 —— 调用方（ConfigLoader）负责把失败变成可读错误。</summary>
    public static bool TryParse(ReadOnlySpan<char> text, out FolderMode mode)
    {
        var trimmed = text.Trim();

        if (trimmed.Equals("sendReceive", StringComparison.OrdinalIgnoreCase))
        {
            mode = FolderMode.SendReceive;
            return true;
        }

        if (trimmed.Equals("sendOnly", StringComparison.OrdinalIgnoreCase))
        {
            mode = FolderMode.SendOnly;
            return true;
        }

        if (trimmed.Equals("receiveOnly", StringComparison.OrdinalIgnoreCase))
        {
            mode = FolderMode.ReceiveOnly;
            return true;
        }

        mode = FolderMode.SendReceive;
        return false;
    }

    /// <summary>写回配置时用的规范文本。</summary>
    public static string ToConfigString(this FolderMode mode) => mode switch
    {
        FolderMode.SendOnly => "sendOnly",
        FolderMode.ReceiveOnly => "receiveOnly",
        _ => "sendReceive",
    };

    /// <summary>
    /// 是否允许向外提供数据（<c>--serve</c>）或传播本地删除意图（<c>--delete</c>）。
    /// 越界的枚举值保守返回 false：未知模式宁可少发，不可把镜像源写脏。
    /// </summary>
    public static bool AllowsSend(this FolderMode mode) => mode switch
    {
        FolderMode.SendReceive or FolderMode.SendOnly => true,
        FolderMode.ReceiveOnly => false,
        _ => false,
    };

    /// <summary>
    /// 是否允许接收对端数据（<c>--pull</c>）。删除在"收"方向与普通变更同权：
    /// 镜像副本必须跟着源消失，否则对端的删除永远落不了地。
    /// </summary>
    public static bool AllowsReceive(this FolderMode mode) => mode switch
    {
        FolderMode.SendReceive or FolderMode.ReceiveOnly => true,
        FolderMode.SendOnly => false,
        _ => false,
    };
}