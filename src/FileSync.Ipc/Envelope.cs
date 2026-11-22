using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileSync.Ipc;

/// <summary>
/// IPC 的通用信封。请求、响应、事件共用同一个形状，
/// 这样读循环只需要一套解析逻辑（docs/开发文档.md §19.3）。
///
/// 字段含义：
///   V/Id/Method/Params   —— 请求
///   Ok/Result/Error      —— 响应
///   Event/Seq/Payload    —— 服务端推送事件
/// 未使用的字段会被序列化器忽略，NDJSON 一行仍然紧凑。
/// </summary>
public sealed record Envelope
{
    /// <summary>协议主版本。当前固定为 1。</summary>
    public int V { get; init; } = IpcProtocol.Version;

    /// <summary>请求序号。响应必须原样带回，客户端据此配对。</summary>
    public int? Id { get; init; }

    /// <summary>方法名，如 status.get。</summary>
    public string? Method { get; init; }

    /// <summary>请求参数。</summary>
    public JsonElement? Params { get; init; }

    /// <summary>响应是否成功。失败时看 Error。</summary>
    public bool? Ok { get; init; }

    /// <summary>成功响应的载荷。</summary>
    public JsonElement? Result { get; init; }

    /// <summary>失败响应的错误信息。</summary>
    public ErrorDto? Error { get; init; }

    /// <summary>事件名，如 folder.progress。</summary>
    public string? Event { get; init; }

    /// <summary>事件序号，单调递增。客户端用它去重与断线补发。</summary>
    public long? Seq { get; init; }

    /// <summary>事件载荷。</summary>
    public JsonElement? Payload { get; init; }

    /// <summary>便捷构造：成功响应。</summary>
    public static Envelope Reply(int id, JsonElement result) => new()
    {
        Id = id,
        Ok = true,
        Result = result,
    };

    /// <summary>便捷构造：失败响应。</summary>
    public static Envelope Fail(int id, ErrorDto error) => new()
    {
        Id = id,
        Ok = false,
        Error = error,
    };

    /// <summary>便捷构造：事件推送。</summary>
    public static Envelope Push(string name, long seq, JsonElement payload) => new()
    {
        Event = name,
        Seq = seq,
        Payload = payload,
    };
}

/// <summary>
/// 错误信封。Kind 直接来自四类失败（Transient/Permanent/Degraded/Fatal），
/// UI 据此决定要不要显示"重试"按钮（docs/UI设计文档.md §12.2）。
/// </summary>
public sealed record ErrorDto(string Code, string Kind, string Message);

/// <summary>握手请求参数。</summary>
public sealed record HelloRequestDto(int[] V, string Client);

/// <summary>握手响应。Caps 是能力位，老 daemon 没有的能力 UI 应隐藏而非报错。</summary>
public sealed record HelloResultDto(int V, string Daemon, string[] Caps);
