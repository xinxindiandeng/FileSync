using System.Buffers;
using FileSync.Protocol.Wire;
using Google.Protobuf;

namespace FileSync.Protocol;

/// <summary>对端 payload 无法按约定解析。属于不变量违反，不是可预期失败。</summary>
public sealed class ProtocolException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// FrameType ↔ protobuf 消息的双向映射（PROTO-M02）。刻意用 <c>switch</c> 而不是反射/注册表：
/// AOT 下反射会失效，新增消息就是这里加一个 case + proto 加一个 message（A2-01 的两处改动）。
/// </summary>
internal static class MessageCatalog
{
    public static bool TryGetParser(FrameType type, out MessageParser parser) => type switch
    {
        FrameType.Hello => Ok(Hello.Parser, out parser),
        FrameType.ClusterConfig => Ok(ClusterConfig.Parser, out parser),
        FrameType.Index => Ok(IndexMessage.Parser, out parser),
        FrameType.IndexUpdate => Ok(IndexUpdateMessage.Parser, out parser),
        FrameType.Request => Ok(BlockRequest.Parser, out parser),
        FrameType.Response => Ok(BlockData.Parser, out parser),
        FrameType.Progress => Ok(Progress.Parser, out parser),
        FrameType.Ping => Ok(Ping.Parser, out parser),
        FrameType.Close => Ok(Close.Parser, out parser),
        FrameType.IndexWatch => Ok(IndexWatch.Parser, out parser),
        FrameType.IndexChanged => Ok(IndexChanged.Parser, out parser),
        _ => Miss(out parser),
    };

    /// <summary>消息 → 帧类型。目录外的消息类型是编程错误（返回帧时无法标注类型）。</summary>
    public static FrameType GetFrameType(IMessage message) => message switch
    {
        Hello => FrameType.Hello,
        ClusterConfig => FrameType.ClusterConfig,
        IndexMessage => FrameType.Index,
        IndexUpdateMessage => FrameType.IndexUpdate,
        BlockRequest => FrameType.Request,
        BlockData => FrameType.Response,
        Progress => FrameType.Progress,
        Ping => FrameType.Ping,
        Close => FrameType.Close,
        IndexWatch => FrameType.IndexWatch,
        IndexChanged => FrameType.IndexChanged,
        _ => throw new InvalidOperationException($"消息 {message.GetType().Name} 不在协议目录内"),
    };

    /// <summary>写 payload。生成类自带 <c>WriteTo</c>，不经过反射，也不产生中间 byte[]。</summary>
    public static void Serialize(IMessage message, IBufferWriter<byte> dst)
    {
        _ = GetFrameType(message);
        message.WriteTo(dst);
    }

    /// <summary>解析 payload。坏字节 → <see cref="ProtocolException"/>（对端数据损坏）。</summary>
    public static IMessage Deserialize(FrameType type, ReadOnlySpan<byte> payload)
    {
        if (!TryGetParser(type, out var parser))
        {
            throw new ProtocolException($"未知帧类型 {(ushort)type}");
        }

        try
        {
            return parser.ParseFrom(payload);
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new ProtocolException($"帧 {type} 的 payload 解析失败", ex);
        }
    }

    private static bool Ok(MessageParser parser, out MessageParser result)
    {
        result = parser;
        return true;
    }

    private static bool Miss(out MessageParser parser)
    {
        parser = null!;
        return false;
    }
}
