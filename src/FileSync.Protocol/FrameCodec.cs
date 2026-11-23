using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using FileSync.Core;

namespace FileSync.Protocol;

/// <summary>
/// 帧写入（PROTO-M01）。头固定 16B：magic(2) + version(2) + type(2) + flags(2)
/// + length(4) + crc32c(4)，全部小端。
/// </summary>
public sealed class FrameWriter
{
    public const ushort Magic = 0x4653;

    public const ushort Version = 1;

    public const int HeaderSize = 16;

    /// <summary>
    /// 块载荷之外的包装余量：protobuf 的 <c>request_id/status/current_version</c> 加起来不到 64 B，
    /// 这里给 64 KiB，是为了让"块上限"成为唯一需要人判断的数字。
    /// </summary>
    public const int BlockEnvelopeBytes = 64 << 10;

    /// <summary>
    /// payload 上限 = 单块上限 + 包装余量。**由 <see cref="BlockPayload.MaxBlockBytes"/> 派生**，
    /// 不另写一个字面量：块上限与帧上限曾经一个 16 MiB、一个 8 MiB，各自都"合理"，
    /// 结果 >256 MiB 的文件必然产生发不出去的块。
    ///
    /// 改动这条会同时改变收发两侧的读缓冲大小（<c>PeerConnection</c> 按它 rent），
    /// 所以只应在"块上限变了"时跟着变，不要为了装下别的东西（比如整批索引）调大它 ——
    /// 那类问题该在发送侧按字节切批（见 <c>PeerCommand.SendIndexAsync</c>）。
    /// </summary>
    public const int MaxFrameBytes = BlockPayload.MaxBlockBytes + BlockEnvelopeBytes;

    /// <summary>
    /// 写一帧并 flush。<paramref name="payload"/> 超过 <see cref="MaxFrameBytes"/>
    /// 或 flags 含未知位属于编程错误，抛 <see cref="InvalidOperationException"/>。
    /// </summary>
    public async ValueTask WriteAsync(
        PipeWriter dst,
        FrameType type,
        ReadOnlyMemory<byte> payload,
        FrameFlags flags,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dst);

        if (payload.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"payload {payload.Length} B 超过帧上限 {MaxFrameBytes} B");
        }

        if ((flags & ~(FrameFlags.Compressed | FrameFlags.LastOfStream)) != 0)
        {
            throw new InvalidOperationException($"未知帧标志：{flags}");
        }

        var header = dst.GetSpan(HeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)type);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)flags);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], Crc32C.Compute(payload.Span));
        dst.Advance(HeaderSize);

        dst.Write(payload.Span);
        await dst.FlushAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// 帧读取（PROTO-M01）。调用方提供 ≥ <see cref="MaxFrameBytes"/> 的缓冲；
/// 读完 payload 后从 <see cref="LastHeader"/> 取长度与类型。
///
/// 失败一律返回 <see cref="FrameReadResult"/>，不抛（对端断开/坏帧都是预期事件）；
/// 只有"缓冲比声明的 payload 还小"属于编程错误，会抛。
/// </summary>
public sealed class FrameReader
{
    public const int MaxFrameBytes = FrameWriter.MaxFrameBytes;

    /// <summary>最近一次成功读取的帧头（含 payload 长度）。</summary>
    public FrameHeader LastHeader { get; private set; }

    /// <summary>
    /// 读一帧到 <paramref name="buffer"/>，payload 从 <c>buffer.Memory[..LastHeader.Length]</c> 取。
    /// 零字节即 EOF；半截头/半截 payload 都是 <see cref="FrameReadResult.Malformed"/>。
    /// </summary>
    public async ValueTask<FrameReadResult> ReadAsync(
        PipeReader src,
        IMemoryOwner<byte> buffer,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(src);
        ArgumentNullException.ThrowIfNull(buffer);

        var headerBuffer = await ReadAtLeastAsync(src, FrameWriter.HeaderSize, ct)
            .ConfigureAwait(false);

        if (headerBuffer.Buffer.Length == 0)
        {
            src.AdvanceTo(headerBuffer.Buffer.Start, headerBuffer.Buffer.End);
            return FrameReadResult.Eof;
        }

        // 对端在头中途关闭：缓冲区里只有半个头。
        if (headerBuffer.Buffer.Length < FrameWriter.HeaderSize)
        {
            src.AdvanceTo(headerBuffer.Buffer.End);
            return FrameReadResult.Malformed;
        }

        Span<byte> headerBytes = stackalloc byte[FrameWriter.HeaderSize];
        headerBuffer.Buffer.Slice(0, FrameWriter.HeaderSize).CopyTo(headerBytes);
        var status = TryParseHeader(headerBytes, out var header);
        // 只消费头；同一次 Read 里可能已经带来了 payload。
        src.AdvanceTo(headerBuffer.Buffer.GetPosition(FrameWriter.HeaderSize));
        if (status != FrameReadResult.Ok)
        {
            return status;
        }

        if (header.Length > buffer.Memory.Length)
        {
            throw new InvalidOperationException(
                $"缓冲 {buffer.Memory.Length} B 小于帧声明的 {header.Length} B");
        }

        var payloadBuffer = await ReadAtLeastAsync(src, header.Length, ct)
            .ConfigureAwait(false);

        if (payloadBuffer.Buffer.Length < header.Length)
        {
            // 对端在 payload 中途关闭：不算 EOF，而是坏帧。
            src.AdvanceTo(payloadBuffer.Buffer.End);
            return FrameReadResult.Malformed;
        }

        var payload = buffer.Memory.Span[..header.Length];
        payloadBuffer.Buffer.Slice(0, header.Length).CopyTo(payload);
        src.AdvanceTo(payloadBuffer.Buffer.GetPosition(header.Length));

        if (Crc32C.Compute(payload) != header.Crc32C)
        {
            return FrameReadResult.BadChecksum;
        }

        LastHeader = header;
        return FrameReadResult.Ok;
    }

    /// <summary>只校验魔数/版本/长度/类型；不足 16B 或未知类型 → false。</summary>
    public static bool TryReadHeader(ReadOnlySpan<byte> src, out FrameHeader header) =>
        TryParseHeader(src, out header) == FrameReadResult.Ok;

    /// <summary>
    /// 等到至少 <paramref name="minimum"/> 字节或流结束。不用 <c>PipeReader.ReadAtLeastAsync</c>：
    /// 当前 BCL 的重载在"不足即结束"时抛异常，这里需要拿到半截数据以便区分 Malformed 与 Eof。
    /// </summary>
    private static async ValueTask<ReadResult> ReadAtLeastAsync(
        PipeReader src,
        int minimum,
        CancellationToken ct)
    {
        while (true)
        {
            var result = await src.ReadAsync(ct).ConfigureAwait(false);
            if (result.Buffer.Length >= minimum || result.IsCompleted)
            {
                return result;
            }

            // 数据不够且对端还没关：只标记已检查，不消费，等下一轮。
            src.AdvanceTo(result.Buffer.Start, result.Buffer.End);
        }
    }

    private static FrameReadResult TryParseHeader(ReadOnlySpan<byte> src, out FrameHeader header)
    {
        header = default;

        if (src.Length < FrameWriter.HeaderSize)
        {
            return FrameReadResult.Malformed;
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(src) != FrameWriter.Magic)
        {
            return FrameReadResult.BadMagic;
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(src[2..]) != FrameWriter.Version)
        {
            return FrameReadResult.UnsupportedVersion;
        }

        var type = (FrameType)BinaryPrimitives.ReadUInt16LittleEndian(src[4..]);
        var flags = (FrameFlags)BinaryPrimitives.ReadUInt16LittleEndian(src[6..]);
        var length = BinaryPrimitives.ReadInt32LittleEndian(src[8..]);
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(src[12..]);

        if (length < 0 || length > MaxFrameBytes)
        {
            return FrameReadResult.TooLarge;
        }

        if (!Enum.IsDefined(type)
            || (flags & ~(FrameFlags.Compressed | FrameFlags.LastOfStream)) != 0)
        {
            return FrameReadResult.Malformed;
        }

        header = new FrameHeader(type, flags, length, crc);
        return FrameReadResult.Ok;
    }
}
