using System.Buffers.Binary;

namespace FileSync.Core;

/// <summary>
/// 文件版本 = 版本向量 + mtime。mtime 只用于并发冲突的平局，不参与"谁更新"判断。
/// </summary>
public readonly record struct FileVersion(VersionVector Vector, long MtimeUtcTicks)
{
    /// <summary>
    /// 编码为索引 blob：版本向量 + 8 字节 mtime（LE，UTC ticks）。
    /// 手写而非第三方序列化：索引格式要能被静态审查（D1-09）。
    /// </summary>
    public static byte[] Encode(in FileVersion version)
    {
        ArgumentNullException.ThrowIfNull(version.Vector);

        var buffer = new byte[1 + version.Vector.Count * 16 + 8];
        var written = version.Vector.WriteTo(buffer);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(written, 8), version.MtimeUtcTicks);
        return buffer;
    }

    /// <summary>
    /// 解码索引 blob。损坏/截断/多余字节都返回 false，调用方据此把 entry 标记为需重扫。
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> src, out FileVersion version)
    {
        version = default;
        if (!VersionVector.TryReadFrom(src, out var vector, out var consumed))
        {
            return false;
        }

        // 格式是定长的：读完后必须恰好耗尽，多一个字节也视为损坏。
        if (src.Length != consumed + 8)
        {
            return false;
        }

        var ticks = BinaryPrimitives.ReadInt64LittleEndian(src[consumed..]);
        version = new FileVersion(vector, ticks);
        return true;
    }
}
