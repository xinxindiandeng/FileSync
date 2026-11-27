using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace FileSync.Ipc;

/// <summary>
/// 单行超限。出现即断开连接：继续读下去只会把内存耗尽。
/// </summary>
public sealed class IpcFrameTooLargeException(int maxBytes)
    : Exception($"IPC 帧超过 {maxBytes} 字节上限")
{
    public int MaxBytes { get; } = maxBytes;
}

/// <summary>
/// NDJSON 读行器。以流为单位持有一块缓冲，
/// 解决"一次 Read 读到下一行的一部分"导致丢字节的经典问题。
/// </summary>
public sealed class NdjsonReader(Stream stream)
{
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _start;
    private int _end;

    /// <summary>
    /// 读到换行为止；对端正常关闭返回 null。
    /// 单行超过 maxBytes 抛 IpcFrameTooLargeException。
    /// </summary>
    public async ValueTask<byte[]?> ReadLineAsync(int maxBytes, CancellationToken ct)
    {
        using var collected = new MemoryStream();

        while (true)
        {
            // 先在已读入的缓冲里找换行，找到了就不必再碰底层流。
            var span = _buffer.AsSpan(_start, _end - _start);
            var newline = span.IndexOf((byte)'\n');
            if (newline >= 0)
            {
                collected.Write(span[..newline]);
                _start += newline + 1;

                // 找到换行也要查上限：超限帧可能刚好落在同一次 Read 里，
                // 漏掉这一步就等于让对端用"合法换行"绕过 1 MiB 保护。
                if (collected.Length > maxBytes)
                {
                    throw new IpcFrameTooLargeException(maxBytes);
                }

                return TrimCarriageReturn(collected);
            }

            // 没有换行：把缓冲剩余部分收下，继续读。
            if (_end > _start)
            {
                collected.Write(span);
                _start = _end;
            }

            if (collected.Length > maxBytes)
            {
                throw new IpcFrameTooLargeException(maxBytes);
            }

            _start = 0;
            _end = await stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
            if (_end == 0)
            {
                // 对端关闭。若还有半行内容，按完整行返回；否则 null。
                if (collected.Length > maxBytes)
                {
                    throw new IpcFrameTooLargeException(maxBytes);
                }

                return collected.Length == 0 ? null : TrimCarriageReturn(collected);
            }
        }
    }

    /// <summary>去掉 Windows 风格的 \r，只保留内容。</summary>
    private static byte[] TrimCarriageReturn(MemoryStream collected)
    {
        var bytes = collected.ToArray();
        return bytes.Length > 0 && bytes[^1] == (byte)'\r' ? bytes[..^1] : bytes;
    }
}

/// <summary>
/// 帧编解码。写入与解析都集中在这里，
/// 保证客户端与服务端使用完全相同的命名策略与错误语义。
/// </summary>
public static class NdjsonCodec
{
    private static readonly byte[] Newline = "\n"u8.ToArray();

    /// <summary>把一个信封序列化成 UTF-8 字节（不含换行）。</summary>
    public static byte[] Serialize(Envelope envelope) =>
        JsonSerializer.SerializeToUtf8Bytes(envelope, IpcJsonContext.Relaxed.Envelope);

    /// <summary>
    /// 解析一行。坏行返回 false 但不抛，调用方可以把这一行丢掉继续读下一行。
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> line, out Envelope? envelope)
    {
        try
        {
            envelope = JsonSerializer.Deserialize(line, IpcJsonContext.Relaxed.Envelope);
            return envelope is not null;
        }
        catch (JsonException)
        {
            envelope = null;
            return false;
        }
    }

    /// <summary>
    /// 线程安全地写一行。gate 由连接持有，
    /// 因为推送循环与响应循环可能同时写同一根管道。
    /// </summary>
    public static async ValueTask WriteAsync(
        Stream stream,
        Envelope envelope,
        SemaphoreSlim gate,
        CancellationToken ct)
    {
        var bytes = Serialize(envelope);

        // 写侧与读侧同一条 1 MiB 红线：读侧拒收是防内存，写侧拒收是不让装不下的帧流到对端
        // —— 对端读到一半抛 FrameTooLarge 会把整条连接当成坏连接断开。
        // 超限的典型来源是大文件的预览/比较响应；调用方（IpcServer）会把它降级成一条错误响应。
        if (bytes.Length > IpcProtocol.MaxFrameBytes)
        {
            throw new IpcFrameTooLargeException(IpcProtocol.MaxFrameBytes);
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.WriteAsync(Newline, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>强类型序列化为 JsonElement，供信封 Result/Params 使用。</summary>
    public static JsonElement ToElement<T>(T value, JsonTypeInfo<T> info) =>
        JsonSerializer.SerializeToElement(value, info);

    /// <summary>强类型反序列化。失败返回 default。</summary>
    public static T? FromElement<T>(JsonElement element, JsonTypeInfo<T> info) =>
        element.Deserialize(info);
}
