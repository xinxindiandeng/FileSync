using System.Buffers.Binary;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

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
/// CRC-32C（Castagnoli，反向多项式 0x82F63B78）。
///
/// 三层实现，按 CPU 能力逐级降级，**输出必须完全一致**（这是帧头校验，换实现不能换结果）：
/// 1. x86 SSE4.2 的 <c>crc32q</c>（<see cref="Sse42.X64.Crc32"/>）：一次 8 字节，约 4–8 GB/s；
/// 2. ARMv8 的 CRC 扩展（<see cref="Crc32.Arm64"/>.ComputeCrc32C）：同样一次 8 字节；
/// 3. 256 项查表：兜底，约 0.5 GB/s，逐字节 5–6 条串行指令 —— 在 1 GiB 传输里是 1.7 s 的纯 CPU。
///
/// 为什么值得分三层：这一层对**每个帧载荷**都算一遍，而块帧载荷就是块本身。
/// 实测（本机，Release）64 MiB 载荷：查表 109 ms，硬件 12 ms —— 单这一项就是 1 GiB 传输的 1.5 s。
/// 为什么不干脆删掉块帧的 CRC：SHA-256 只保护块内容，不覆盖 <c>id/status/size/version</c>
/// 这些"帧语义"字段；删掉等于让"改一个 id 就串块"重新变成可能。宁可算快，不删。
/// </summary>
internal static class Crc32C
{
    private const uint Polynomial = 0x82F63B78u;

    private static readonly uint[] Table = BuildTable();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;

        if (Sse42.X64.IsSupported)
        {
            while (data.Length >= sizeof(ulong))
            {
                crc = (uint)Sse42.X64.Crc32(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
                data = data[sizeof(ulong)..];
            }
        }
        else if (Crc32.Arm64.IsSupported)
        {
            while (data.Length >= sizeof(ulong))
            {
                crc = Crc32.Arm64.ComputeCrc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
                data = data[sizeof(ulong)..];
            }
        }

        // 尾巴（<8 B）与"没有硬件"的整条路径共用查表：两条路的结果必须逐位相同，
        // 所以尾巴绝不另写一套算法。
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
