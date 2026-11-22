namespace FileSync.Protocol;

/// <summary>
/// 帧类型。数值是线上格式，来自架构 §7.2 的 Type 列，**不得重排**（P1-06）。
/// </summary>
public enum FrameType : ushort
{
    Hello = 1,
    ClusterConfig = 2,
    Index = 3,
    IndexUpdate = 4,
    Request = 5,
    Response = 6,
    Progress = 7,
    Ping = 8,
    Close = 9,
}

/// <summary>帧标志。只定义当前协议用到的两位，其余位视为损坏。</summary>
[Flags]
public enum FrameFlags : ushort
{
    None = 0,
    Compressed = 1 << 0,
    LastOfStream = 1 << 1,
}

/// <summary>帧头（16B）。<see cref="Length"/> 是 payload 字节数，不含头。</summary>
public readonly record struct FrameHeader(FrameType Type, FrameFlags Flags, int Length, uint Crc32C);

/// <summary>读帧的预期失败。除 <c>Ok</c> 外都不是异常（E1-01）。</summary>
public enum FrameReadResult
{
    Ok,
    Eof,
    TooLarge,
    BadMagic,
    BadChecksum,
    UnsupportedVersion,
    Malformed,
}

/// <summary>
/// CRC-32C（Castagnoli，反向多项式 0x82F63B78）。BCL 没有内置实现，
/// <c>System.IO.Hashing</c> 又是外部包，所以这里用 256 项查表 —— 20 行换零依赖。
/// </summary>
internal static class Crc32C
{
    private const uint Polynomial = 0x82F63B78u;

    private static readonly uint[] Table = BuildTable();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var crc = i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ Polynomial : crc >> 1;
            }

            table[i] = crc;
        }

        return table;
    }
}
