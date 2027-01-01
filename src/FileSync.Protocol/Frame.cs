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

    /// <summary>索引变化通知的"等"请求（客户端挂起，见 proto 里 <c>IndexWatch</c> 的注释）。</summary>
    IndexWatch = 10,

    /// <summary>索引变化通知的应答。与 <see cref="IndexWatch"/> 分两个帧类型，因为
    /// <see cref="MessageCatalog"/> 是"帧类型 → 消息"一对一，同类型两消息会分不清。</summary>
    IndexChanged = 11,
}

/// <summary>帧标志。只定义当前协议用到的三位，其余位视为损坏。</summary>
[Flags]
public enum FrameFlags : ushort
{
    None = 0,
    Compressed = 1 << 0,
    LastOfStream = 1 << 1,

    /// <summary>
    /// payload 不是 protobuf，而是 <see cref="BlockFrameCodec"/> 的裸块布局（44 B 前缀 + 裸块数据）。
    /// 只对 <see cref="FrameType.Response"/> 合法。
    ///
    /// **为什么用 flag 而不是升 <see cref="FrameWriter.Version"/>**：升版本会让旧端在握手阶段就被拒，
    /// 于是"客户端同时认得两种格式"这件事就没有意义了（它根本连不上新服务端）。
    /// 用 flag 才做得到"只换发送侧、读侧两种都认"，出问题把发送侧改回一行即可回滚。
    ///
    /// 代价说清楚：**老客户端读到这一位会判 <see cref="FrameReadResult.Malformed"/> 并断连**。
    /// 这是刻意的 —— 让裸字节被当 protobuf 解析出"某个看起来合理的块"远比断连糟糕。
    /// </summary>
    RawBlock = 1 << 2,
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

    /// <summary>
    /// CRC 的初始状态。拆成 <see cref="Begin"/>/<see cref="Append"/>/<see cref="Finish"/> 是为了**分段写**：
    /// 块帧的 payload 由"44 B 前缀 + 裸块数据"两段组成，而 CRC 必须覆盖两段之和。
    /// 硬件指令（<c>crc32q</c>/<c>crc32cd</c>）本身就是增量式的，所以拆开不产生额外成本。
    /// </summary>
    public static uint Begin() => 0xFFFFFFFFu;

    /// <summary>把一段字节接进已有的 CRC 状态。可以调用任意多次，结果与一次性算完等价。</summary>
    public static uint Append(uint crc, ReadOnlySpan<byte> data)
    {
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

        return crc;
    }

    /// <summary>收尾（取反）。</summary>
    public static uint Finish(uint crc) => ~crc;

    public static uint Compute(ReadOnlySpan<byte> data) => Finish(Append(Begin(), data));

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
