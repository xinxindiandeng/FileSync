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
    public ValueTask WriteAsync(
        PipeWriter dst,
        FrameType type,
        ReadOnlyMemory<byte> payload,
        FrameFlags flags,
        CancellationToken ct) =>
        WriteSegmentedAsync(dst, type, default, payload, flags, ct);

    /// <summary>
    /// 写一帧，payload 由 <paramref name="head"/> + <paramref name="body"/> 两段拼成，**不合并成一块缓冲**。
    ///
    /// 存在的理由：块帧的 payload 是"44 B 前缀 + 裸块数据"，而数据那一半的所有权可能属于
    /// 磁盘读缓冲。若为了写一帧先把它拼进一块新缓冲，等于把 P2-15 要省的那次复制又加回来。
    /// CRC 用 <see cref="Crc32C.Append"/> 跨两段累计，与一次性算完的结果逐位相同。
    /// </summary>
    public async ValueTask WriteSegmentedAsync(
        PipeWriter dst,
        FrameType type,
        ReadOnlyMemory<byte> head,
        ReadOnlyMemory<byte> body,
        FrameFlags flags,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dst);

        if (!IsLegalFlags(type, flags))
        {
            throw new InvalidOperationException($"帧 {type} 不接受标志 {flags}");
        }

        var length = checked(head.Length + body.Length);
        if (length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"payload {length} B 超过帧上限 {MaxFrameBytes} B");
        }

        var header = dst.GetSpan(HeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)type);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)flags);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], length);

        // 两段一起算：CRC 覆盖的是 payload 整体，不是"每一段各算一次"。
        var crc = Crc32C.Append(Crc32C.Begin(), head.Span);
        crc = Crc32C.Append(crc, body.Span);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], Crc32C.Finish(crc));
        dst.Advance(HeaderSize);

        if (!head.IsEmpty)
        {
            dst.Write(head.Span);
        }

        if (!body.IsEmpty)
        {
            dst.Write(body.Span);
        }

        await dst.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 标志与帧类型的组合是否合法。**组合校验不是多余**：<see cref="FrameFlags.RawBlock"/>
    /// 只对 <see cref="FrameType.Response"/> 有意义，若允许它出现在 Index 帧上，
    /// 接收侧就会拿裸块解析器去解一个 protobuf 索引 —— 那种错很难从日志上看出来。
    /// </summary>
    internal static bool IsLegalFlags(FrameType type, FrameFlags flags)
    {
        const FrameFlags known = FrameFlags.Compressed | FrameFlags.LastOfStream | FrameFlags.RawBlock;
        if ((flags & ~known) != 0)
        {
            return false;
        }

        return type == FrameType.Response || (flags & FrameFlags.RawBlock) == 0;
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

        // 零长度 payload 是合法帧（如空载荷的 Ping/Close）：它不产生任何可读字节，
        // 必须在这一步直接收尾，不能落到下面的 ReadAtLeastAsync(…, 0)。
        // ⚠ 后者第一步是 await src.ReadAsync()，没有后续帧时会一直等（或等 EOF）：
        // 对端"发空帧 → 等回应"就是双方互等 —— 这是实测挂死过的一条路径。
        if (header.Length == 0)
        {
            if (Crc32C.Compute(ReadOnlySpan<byte>.Empty) != header.Crc32C)
            {
                return FrameReadResult.BadChecksum;
            }

            LastHeader = header;
            return FrameReadResult.Ok;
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
        // 兜底：minimum <= 0 时"已够"是立即成立的，不能先 await 一段数据（见 ReadAsync 的零长度分支）。
        if (minimum <= 0)
        {
            return new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: false);
        }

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

        if (!Enum.IsDefined(type) || !FrameWriter.IsLegalFlags(type, flags))
        {
            return FrameReadResult.Malformed;
        }

        header = new FrameHeader(type, flags, length, crc);
        return FrameReadResult.Ok;
    }
}
