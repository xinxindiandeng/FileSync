using System.Buffers.Binary;

namespace FileSync.Core;

/// <summary>
/// 块内容摘要（32 字节）。与 <see cref="DeviceId"/> 同构：
/// 手写编解码而不是用 protobuf/第三方序列化，索引 blob 的字节格式才能被静态审查（D1-09）。
/// </summary>
public readonly record struct BlockHash(ulong W0, ulong W1, ulong W2, ulong W3)
{
    /// <summary>摘要固定 32 字节。</summary>
    public const int SizeBytes = 32;

    /// <summary>
    /// 前 8 字节的大端解释。用于 SQLite 索引前缀与本地去重<b>预筛</b>；
    /// 命中后仍必须复核完整 32 字节，前缀只是缩小候选集。
    /// </summary>
    public ulong Prefix64 => W0;

    /// <summary>从 32 字节摘要构造；长度不对是编程错误。</summary>
    public static BlockHash From(ReadOnlySpan<byte> b32)
    {
        if (b32.Length != SizeBytes)
        {
            throw new ArgumentException($"块摘要必须是 {SizeBytes} 字节", nameof(b32));
        }

        return new BlockHash(
            BinaryPrimitives.ReadUInt64BigEndian(b32),
            BinaryPrimitives.ReadUInt64BigEndian(b32[8..]),
            BinaryPrimitives.ReadUInt64BigEndian(b32[16..]),
            BinaryPrimitives.ReadUInt64BigEndian(b32[24..]));
    }

    /// <summary>写出原始 32 字节。</summary>
    public void WriteTo(Span<byte> dst)
    {
        if (dst.Length < SizeBytes)
        {
            throw new ArgumentException($"目标缓冲区至少需要 {SizeBytes} 字节", nameof(dst));
        }

        BinaryPrimitives.WriteUInt64BigEndian(dst, W0);
        BinaryPrimitives.WriteUInt64BigEndian(dst[8..], W1);
        BinaryPrimitives.WriteUInt64BigEndian(dst[16..], W2);
        BinaryPrimitives.WriteUInt64BigEndian(dst[24..], W3);
    }
}

/// <summary>块在文件中的位置：偏移 + 长度 + 内容摘要。</summary>
public readonly record struct BlockRef(long Offset, int Size, BlockHash Hash);
