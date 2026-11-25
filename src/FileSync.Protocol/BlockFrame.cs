using System.Buffers.Binary;
using FileSync.Core;

namespace FileSync.Protocol;

/// <summary>
/// 块响应的状态。数值是**线上格式**，与 ADR-018 的 <c>BlockData.status</c> 一致，不得重排。
/// </summary>
public enum BlockFrameStatus : byte
{
    Ok = 0,
    Unavailable = 1,
    Error = 2,
}

/// <summary>
/// 裸块响应的解析结果。比 <c>bool</c> 多出来的信息是给用例用的：
/// "被拒绝了"和"因为哪一条被拒绝"在排查线格式问题时完全是两件事。
/// </summary>
public enum BlockFrameParseResult
{
    Ok,

    /// <summary>连 44 B 前缀都不够。</summary>
    TooShort,

    /// <summary>声明的 data 超过 <see cref="BlockPayload.MaxBlockBytes"/>。</summary>
    SizeTooLarge,

    /// <summary>status 不在 0/1/2 里。</summary>
    BadStatus,

    /// <summary>flags 有未定义位。</summary>
    BadFlags,

    /// <summary>版本向量超过 <see cref="BlockFrameHeader.MaxVersionBytes"/>。</summary>
    VersionTooLong,

    /// <summary>
    /// 总长与 44 + size + version_len 不相等。**这一条最要紧**：
    /// 帧被截断时，宽松的解析器会读出"一个更短的块"，而调用方会把它当成完整的块写进文件。
    /// </summary>
    LengthMismatch,

    /// <summary>Ok 却声称 0 字节 —— 空块不是合法的块。</summary>
    EmptyOkBlock,

    /// <summary>非 Ok 却带了数据 —— 异常响应不该携带正文。</summary>
    DataOnFailure,
}

/// <summary>
/// 裸块响应的前缀（44 B 定长）。线上布局（小端）：
/// <code>
/// 偏移  宽度  字段
/// 0     4     request_id
/// 4     4     size          data 字节数；非 Ok 时为 0
/// 8     1     status        0=Ok 1=Unavailable 2=Error
/// 9     1     flags         bit0 = last_of_file
/// 10    2     version_len   ≤ MaxVersionBytes
/// 12    32    hash          块 SHA-256；非 Ok 时全 0
/// 44    size  data          裸块字节（起点是常量）
/// 44+size  version_len      current_version（仅非 Ok 时非空）
/// </code>
///
/// **为什么 version 在尾部而不是 data 前面**：这样 <c>data</c> 的偏移恒为 44。
/// 解码时不需要"先读一个变长字段才能定位正文"，发送时也才能把 data 作为独立一段直接交给管道
/// 而不合并缓冲。version 只出现在异常路径（Ok 帧恒为空），放尾部不影响热路径。
/// </summary>
public readonly struct BlockFrameHeader
{
    /// <summary>前缀固定 44 B。它同时是 data 的固定起始偏移。</summary>
    public const int SizeBytes = 44;

    public const int HashOffset = 12;

    public const int DataOffset = SizeBytes;

    /// <summary>
    /// 版本向量上限。<see cref="VersionVector.MaxDevices"/> 是 64、每条 16 B，实测编码远小于 2 KiB；
    /// 留这个上限是为了让"版本字段被当成数据长度解释"这类坏帧尽早被拒，而不是靠总长校验兜住。
    /// </summary>
    public const int MaxVersionBytes = 2048;

    /// <summary>flags 里表示"这是文件最后一块"的位。</summary>
    public const byte LastOfFileBit = 1 << 0;

    public uint RequestId { get; init; }

    /// <summary>data 的字节数。非 Ok 时必须是 0。</summary>
    public int Size { get; init; }

    public BlockFrameStatus Status { get; init; }

    /// <summary>
    /// 目前发送端只填、接收端不消费 —— 保留它是为了让"流结束提示"以后能走这一位，
    /// 而不是再加一个字段。
    /// </summary>
    public bool LastOfFile { get; init; }

    /// <summary>块 SHA-256。非 Ok 时为零值（全 0），表示"没有内容可校验"。</summary>
    public BlockHash Hash { get; init; }

    /// <summary>对端当前版本。仅非 Ok 时有意义，Ok 时必须为空。</summary>
    public ReadOnlyMemory<byte> CurrentVersion { get; init; }

    /// <summary>前缀 + 版本向量的字节数。<see cref="Size"/> 不算在内 —— 那是独立的一段。</summary>
    public int HeadLength => SizeBytes + CurrentVersion.Length;

    /// <summary>
    /// 写"前缀 + 版本"。**不含 data**：data 由调用方作为独立一段写，避免为拼一帧而复制块。
    ///
    /// <see cref="BlockFrameStatus.Ok"/> 时版本必须为空 —— 这是硬约束，不是建议：
    /// 发送侧把 <c>[前缀 + 版本]</c> 当作一帧的 head 段、把 data 当作 body 段，
    /// 一旦 Ok 帧带了版本，线上顺序就会变成 <c>[前缀][版本][data]</c>，
    /// 而解析侧按 <c>[前缀][data][版本]</c> 解读 —— 两边的块内容会整体错位。
    /// </summary>
    public void WriteHead(Span<byte> dst)
    {
        if (Status == BlockFrameStatus.Ok && CurrentVersion.Length != 0)
        {
            throw new InvalidOperationException("Ok 块帧不得携带版本向量（会让 head/body 分段与线上布局错位）");
        }

        if ((uint)Size > (uint)BlockPayload.MaxBlockBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(dst), $"块大小 {Size} 超过上限 {BlockPayload.MaxBlockBytes}");
        }

        if (CurrentVersion.Length > MaxVersionBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(dst), $"版本向量 {CurrentVersion.Length} B 超过上限 {MaxVersionBytes}");
        }

        if (dst.Length < HeadLength)
        {
            throw new ArgumentException($"目标缓冲至少需要 {HeadLength} 字节", nameof(dst));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(dst, RequestId);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[4..], (uint)Size);
        dst[8] = (byte)Status;
        dst[9] = LastOfFile ? LastOfFileBit : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[10..], (ushort)CurrentVersion.Length);
        Hash.WriteTo(dst.Slice(HashOffset, BlockHash.SizeBytes));
        CurrentVersion.Span.CopyTo(dst[SizeBytes..]);
    }
}

/// <summary>
/// 裸块响应的编解码（P2-15）。**手工编码而不是 protobuf**，理由是块数据是唯一的大载荷：
/// protobuf 的 <c>bytes</c> 字段要求不可变 <c>ByteString</c>，发送时复制一次、
/// 序列化进 <c>byte[]</c> 再复制一次、接收端解析又复制一次 —— 一条链路上 3 GiB/GiB 的纯 memcpy，
/// 而且每次都产生一次不可池化的大对象分配。
///
/// 这里的解析刻意**比 protobuf 严格**：protobuf 会跳过未知字段、缺字段取默认值；
/// 本类遇到任何"说不上来"的字节都返回具体原因。宽进宽出的解析器会把"帧被截断"
/// 翻译成"块就是短一点"，那正是数据丢失类缺陷的形状。
/// </summary>
public static class BlockFrameCodec
{
    /// <summary>
    /// 解析一帧块响应。<paramref name="data"/> 指向 <paramref name="payload"/> 内部，**不复制**；
    /// 它的有效性跟着 <paramref name="payload"/> 走（帧缓冲被复用后即失效）。
    /// </summary>
    public static BlockFrameParseResult TryParse(
        ReadOnlyMemory<byte> payload,
        out BlockFrameHeader header,
        out ReadOnlyMemory<byte> data)
    {
        header = default;
        data = default;

        var span = payload.Span;

        if (span.Length < BlockFrameHeader.SizeBytes)
        {
            return BlockFrameParseResult.TooShort;
        }

        var id = BinaryPrimitives.ReadUInt32LittleEndian(span);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(span[4..]);
        var status = (BlockFrameStatus)span[8];
        var flags = span[9];
        var versionLength = BinaryPrimitives.ReadUInt16LittleEndian(span[10..]);

        if (size > (uint)BlockPayload.MaxBlockBytes)
        {
            return BlockFrameParseResult.SizeTooLarge;
        }

        if (status > BlockFrameStatus.Error)
        {
            return BlockFrameParseResult.BadStatus;
        }

        if ((flags & ~BlockFrameHeader.LastOfFileBit) != 0)
        {
            return BlockFrameParseResult.BadFlags;
        }

        if (versionLength > BlockFrameHeader.MaxVersionBytes)
        {
            return BlockFrameParseResult.VersionTooLong;
        }

        // 用 long 比：size 是 uint，versionLength 是 ushort，两者相加不会溢出 int，
        // 但显式写 long 让"这里在比较总长"这件事不必靠读者心算。
        if (payload.Length != (long)BlockFrameHeader.SizeBytes + size + versionLength)
        {
            return BlockFrameParseResult.LengthMismatch;
        }

        if (status == BlockFrameStatus.Ok && size == 0)
        {
            return BlockFrameParseResult.EmptyOkBlock;
        }

        if (status != BlockFrameStatus.Ok && size != 0)
        {
            return BlockFrameParseResult.DataOnFailure;
        }

        header = new BlockFrameHeader
        {
            RequestId = id,
            Size = (int)size,
            Status = status,
            LastOfFile = (flags & BlockFrameHeader.LastOfFileBit) != 0,
            Hash = BlockHash.From(span.Slice(BlockFrameHeader.HashOffset, BlockHash.SizeBytes)),
            CurrentVersion = payload.Slice(BlockFrameHeader.DataOffset + (int)size, versionLength),
        };
        data = payload.Slice(BlockFrameHeader.DataOffset, (int)size);
        return BlockFrameParseResult.Ok;
    }
}
