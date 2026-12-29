using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using FileSync.Protocol;

namespace FileSync.FullChain.Tests;

internal sealed class BufferOwner(int size) : IMemoryOwner<byte>
{
    private readonly byte[] _buffer = new byte[size];

    public Memory<byte> Memory => _buffer;

    public void Dispose()
    {
    }
}

/// <summary>
/// 测试侧的线格式工具：手工拼帧（独立 CRC-32C 实现，作为协议层 Crc32C 的对照）
/// 与 Pipe → FrameReader 的读取助手。
/// </summary>
internal static class TestWire
{
    /// <summary>与 Protocol 层独立实现的 CRC-32C（Castagnoli，反向多项式 0x82F63B78）。</summary>
    public static uint Crc32C(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x82F63B78u : crc >> 1;
            }
        }

        return ~crc;
    }

    public static byte[] BuildFrame(
        ReadOnlySpan<byte> payload,
        FrameType type = FrameType.Hello,
        FrameFlags flags = FrameFlags.None,
        ushort magic = FrameWriter.Magic,
        ushort version = FrameWriter.Version,
        int? lengthOverride = null,
        uint? crcOverride = null)
    {
        var frame = new byte[FrameWriter.HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, magic);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), version);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), (ushort)type);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), (ushort)flags);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), lengthOverride ?? payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), crcOverride ?? Crc32C(payload));
        payload.CopyTo(frame.AsSpan(FrameWriter.HeaderSize));
        return frame;
    }

    /// <summary>把原始字节喂给 FrameReader。仅用于小输入（≤ 64 KiB，管道缓冲不会阻塞写）。</summary>
    public static async Task<(FrameReadResult Result, FrameHeader Header, byte[] Payload)> ReadRawAsync(
        ReadOnlyMemory<byte> raw,
        int bufferSize = 0)
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(raw);
        pipe.Writer.Complete();

        var reader = new FrameReader();
        using var owner = new BufferOwner(bufferSize > 0 ? bufferSize : FrameReader.MaxFrameBytes);
        var result = await reader.ReadAsync(pipe.Reader, owner, CancellationToken.None);
        var header = result == FrameReadResult.Ok ? reader.LastHeader : default;
        var payload = result == FrameReadResult.Ok ? owner.Memory[..reader.LastHeader.Length].ToArray() : [];
        return (result, header, payload);
    }

    /// <summary>走 FrameWriter 写一帧，再用 FrameReader 读回（大载荷时写与读并发，避免管道阻塞）。</summary>
    public static async Task<(FrameReadResult Result, FrameHeader Header, byte[] Payload)> RoundTripAsync(
        FrameType type,
        ReadOnlyMemory<byte> payload,
        FrameFlags flags = FrameFlags.None)
    {
        var pipe = new Pipe();
        var writer = new FrameWriter();
        var pending = writer.WriteAsync(pipe.Writer, type, payload, flags, CancellationToken.None).AsTask();

        var reader = new FrameReader();
        using var owner = new BufferOwner(FrameReader.MaxFrameBytes);
        var result = await reader.ReadAsync(pipe.Reader, owner, CancellationToken.None);
        await pending;
        pipe.Writer.Complete();

        var header = result == FrameReadResult.Ok ? reader.LastHeader : default;
        var payloadBytes = result == FrameReadResult.Ok ? owner.Memory[..header.Length].ToArray() : [];
        return (result, header, payloadBytes);
    }

    public static async Task<Exception?> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}
