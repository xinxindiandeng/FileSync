using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Text;
using FileSync.Core;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
using Google.Protobuf;

// 协议自检：失败即非零退出码。
var failures = 0;
var checks = 0;

void Check(string name, bool condition)
{
    checks++;
    if (condition)
    {
        Console.WriteLine($"  PASS  {name}");
        return;
    }

    failures++;
    Console.WriteLine($"  FAIL  {name}");
}

void Throws<T>(string name, Action action) where T : Exception
{
    checks++;
    try
    {
        action();
    }
    catch (T)
    {
        Console.WriteLine($"  PASS  {name}");
        return;
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"  FAIL  {name}（抛了 {ex.GetType().Name}）");
        return;
    }

    failures++;
    Console.WriteLine($"  FAIL  {name}（没有抛异常）");
}

// 手工构造帧字节，用于喂"坏帧"场景。
static byte[] BuildFrame(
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
    BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), crcOverride ?? Crc32C.Compute(payload));
    payload.CopyTo(frame.AsSpan(FrameWriter.HeaderSize));
    return frame;
}

static async Task<byte[]> WriteFrameAsync(
    FrameType type,
    byte[] payload,
    FrameFlags flags = FrameFlags.None)
{
    var pipe = new Pipe();
    var writer = new FrameWriter();
    await writer.WriteAsync(pipe.Writer, type, payload, flags, default);
    pipe.Writer.Complete();

    var read = await pipe.Reader.ReadAsync();
    var bytes = read.Buffer.ToArray();
    pipe.Reader.AdvanceTo(read.Buffer.End);
    return bytes;
}

static async Task<(FrameReadResult Result, FrameHeader Header, byte[] Payload)> ReadFrameAsync(byte[] bytes)
{
    var pipe = new Pipe();
    await pipe.Writer.WriteAsync(bytes);
    pipe.Writer.Complete();

    using var buffer = MemoryPool<byte>.Shared.Rent(FrameReader.MaxFrameBytes);
    var reader = new FrameReader();
    var result = await reader.ReadAsync(pipe.Reader, buffer, default);
    var length = result == FrameReadResult.Ok ? reader.LastHeader.Length : 0;
    return (result, reader.LastHeader, buffer.Memory[..length].ToArray());
}

// 序列化 → 按目录取类型 → 反序列化，验证"两处改动"闭合。
static IMessage Roundtrip(IMessage message)
{
    var buffer = new ArrayBufferWriter<byte>();
    MessageCatalog.Serialize(message, buffer);
    return MessageCatalog.Deserialize(MessageCatalog.GetFrameType(message), buffer.WrittenSpan);
}

Console.WriteLine("== CRC-32C ==");
Check("CRC-32C 标准向量 123456789",
    Crc32C.Compute(Encoding.ASCII.GetBytes("123456789")) == 0xE3069283u);
Check("CRC-32C 空输入为 0", Crc32C.Compute([]) == 0u);
Check("CRC-32C \"abc\" = 0x364B3FB7",
    Crc32C.Compute(Encoding.ASCII.GetBytes("abc")) == 0x364B3FB7u);

// 硬件路径（Sse4.2 crc32q / ARM CRC）与查表路径**必须逐位一致**。
// 只测已知向量是不够的：那些向量（9 B / 3 B）刚好覆盖"8 字节主体 + 尾巴"，
// 却漏掉"6.5 KiB 跨多轮 8 字节 + 尾巴落在奇数字节"这种真实帧尺寸的组合。
// 参考实现写在测试里，不复用被测代码 —— 否则"两边一起错"会被判成通过。
uint ReferenceCrc32C(ReadOnlySpan<byte> data)
{
    var table = new uint[256];
    for (uint i = 0; i < 256; i++)
    {
        var c = i;
        for (var bit = 0; bit < 8; bit++)
        {
            c = (c & 1) != 0 ? (c >> 1) ^ 0x82F63B78u : c >> 1;
        }

        table[i] = c;
    }

    var crc = 0xFFFFFFFFu;
    foreach (var b in data)
    {
        crc = table[(crc ^ b) & 0xFF] ^ (crc >> 8);
    }

    return ~crc;
}

var mismatched = 0;
var random = new Random(20261125);
foreach (var length in new[] { 0, 1, 7, 8, 9, 15, 16, 17, 31, 63, 64, 65, 1000, 4096, 65536, 100_003 })
{
    var probe = new byte[length];
    random.NextBytes(probe);
    if (Crc32C.Compute(probe) != ReferenceCrc32C(probe))
    {
        mismatched++;
        Console.WriteLine($"        长度 {length}：硬件实现与查表实现不一致");
    }
}

Check("CRC-32C 硬件路径与查表路径逐位一致（16 种长度）", mismatched == 0);

Console.WriteLine("== 帧往返 ==");
var payload = Encoding.UTF8.GetBytes("{\"hello\":\"world\"}");
var bytes = await WriteFrameAsync(FrameType.Hello, payload, FrameFlags.LastOfStream);
Check("帧长 = 16 + payload", bytes.Length == FrameWriter.HeaderSize + payload.Length);

var roundtrip = await ReadFrameAsync(bytes);
Check("往返成功", roundtrip.Result == FrameReadResult.Ok);
Check("类型/标志/长度正确",
    roundtrip.Header.Type == FrameType.Hello
    && roundtrip.Header.Flags == FrameFlags.LastOfStream
    && roundtrip.Header.Length == payload.Length);
Check("payload 字节一致", roundtrip.Payload.AsSpan().SequenceEqual(payload));

var empty = await ReadFrameAsync(await WriteFrameAsync(FrameType.Ping, []));
Check("零长度 payload 可读", empty.Result == FrameReadResult.Ok && empty.Header.Length == 0);

Console.WriteLine("== golden 帧头 ==");
var golden = await WriteFrameAsync(FrameType.Hello, Encoding.ASCII.GetBytes("abc"));
Check("golden 16B 完全一致",
    golden.AsSpan(0, 16).SequenceEqual(new byte[]
    {
        0x53, 0x46,             // magic 'FS' 小端
        0x01, 0x00,             // version 1
        0x01, 0x00,             // type Hello
        0x00, 0x00,             // flags
        0x03, 0x00, 0x00, 0x00, // length 3
        0xB7, 0x3F, 0x4B, 0x36, // crc32c("abc")
    }));

Console.WriteLine("== 坏帧分类 ==");
Check("空流 → Eof", (await ReadFrameAsync([])).Result == FrameReadResult.Eof);

var shortHeader = new byte[8];
Check("半截头 → Malformed", (await ReadFrameAsync(shortHeader)).Result == FrameReadResult.Malformed);

var badMagic = BuildFrame("x"u8, magic: 0x1234);
Check("magic 错 → BadMagic", (await ReadFrameAsync(badMagic)).Result == FrameReadResult.BadMagic);

var badVersion = BuildFrame("x"u8, version: 2);
Check("版本不支持 → UnsupportedVersion",
    (await ReadFrameAsync(badVersion)).Result == FrameReadResult.UnsupportedVersion);

var tooLarge = BuildFrame([], lengthOverride: FrameReader.MaxFrameBytes + 1);
Check("长度超上限 → TooLarge", (await ReadFrameAsync(tooLarge)).Result == FrameReadResult.TooLarge);

var badCrc = BuildFrame("x"u8, crcOverride: 0);
Check("CRC 不符 → BadChecksum", (await ReadFrameAsync(badCrc)).Result == FrameReadResult.BadChecksum);

var unknownType = BuildFrame("x"u8);
BinaryPrimitives.WriteUInt16LittleEndian(unknownType.AsSpan(4), 99);
Check("未知类型 → Malformed", (await ReadFrameAsync(unknownType)).Result == FrameReadResult.Malformed);

var truncated = BuildFrame("hello"u8);
Check("payload 半截 → Malformed",
    (await ReadFrameAsync(truncated.AsSpan(0, truncated.Length - 2).ToArray())).Result
    == FrameReadResult.Malformed);

Console.WriteLine("== 头预览与写入校验 ==");
var headerBytes = golden.AsSpan(0, 16).ToArray();
Check("TryReadHeader 接受合法头", FrameReader.TryReadHeader(headerBytes, out var preview));
Check("TryReadHeader 给出长度", preview.Length == 3);
Check("TryReadHeader 拒绝半截", !FrameReader.TryReadHeader(headerBytes.AsSpan(0, 15), out _));
Check("TryReadHeader 拒绝坏 magic", !FrameReader.TryReadHeader(badMagic, out _));

Throws<InvalidOperationException>(
    "写入超上限 payload 抛异常",
    () => new FrameWriter().WriteAsync(
        new Pipe().Writer,
        FrameType.Request,
        new byte[FrameWriter.MaxFrameBytes + 1],
        FrameFlags.None,
        default).AsTask().GetAwaiter().GetResult());

Throws<InvalidOperationException>(
    "写入未知标志抛异常",
    () => new FrameWriter().WriteAsync(
        new Pipe().Writer,
        FrameType.Ping,
        ReadOnlyMemory<byte>.Empty,
        (FrameFlags)0x8000,
        default).AsTask().GetAwaiter().GetResult());

// ── 结构性不变量：满块必须装得进一帧 ──
// 这不是"再测一遍常数"，而是钉住那条曾经被漏掉的关系：块上限 16 MiB vs 帧上限 8 MiB
// 让 >256 MiB 的文件必然传不完（P1-1）。序列化一个真实满块并真的写一帧，
// 任何一侧再改动都会在这里立刻变红。
Console.WriteLine("== 满块装帧 ==");
var fullBlock = new BlockData
{
    Id = 1,
    Data = ByteString.CopyFrom(new byte[FileSync.Core.BlockPayload.MaxBlockBytes]),
    Status = 0,
    LastOfFile = true,
    CurrentVersion = ByteString.CopyFrom(new byte[24]),
};
var fullBlockBytes = fullBlock.ToByteArray();
Check("满块序列化不超帧上限", fullBlockBytes.Length <= FrameWriter.MaxFrameBytes);

// 管道必须给足暂停阈值：默认 64 KiB 时写 8 MiB 会等读者消费，测试自己把自己挂住。
var fitPipe = new Pipe(new PipeOptions(
    pauseWriterThreshold: 32 << 20,
    resumeWriterThreshold: 16 << 20,
    useSynchronizationContext: false));
var fitWriteFailed = false;
try
{
    await new FrameWriter().WriteAsync(fitPipe.Writer, FrameType.Response, fullBlockBytes, FrameFlags.None, default);
}
catch (InvalidOperationException)
{
    fitWriteFailed = true;
}

Check("满块能真的写进写泵（这正是 P1-1 断连的那一步）", !fitWriteFailed);

Console.WriteLine("== 裸块帧 ==");

static byte[] WithUInt16(byte[] src, int offset, ushort value)
{
    var copy = (byte[])src.Clone();
    BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(offset), value);
    return copy;
}

static byte[] WithUInt32(byte[] src, int offset, uint value)
{
    var copy = (byte[])src.Clone();
    BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(offset), value);
    return copy;
}

static byte[] WithByte(byte[] src, int offset, byte value)
{
    var copy = (byte[])src.Clone();
    copy[offset] = value;
    return copy;
}

var blockBytes = Encoding.ASCII.GetBytes("abcd");
var blockHash = BlockHasher.Compute(blockBytes);
var okHeader = new BlockFrameHeader
{
    RequestId = 7,
    Size = blockBytes.Length,
    Status = BlockFrameStatus.Ok,
    Hash = blockHash,
    LastOfFile = true,
};

var frameBytes = new byte[okHeader.HeadLength + blockBytes.Length];
okHeader.WriteHead(frameBytes);
blockBytes.CopyTo(frameBytes, BlockFrameHeader.SizeBytes);

var parsedOk = BlockFrameCodec.TryParse(frameBytes, out var parsedHeader, out var parsedData);
Check("裸块帧：往返成功", parsedOk == BlockFrameParseResult.Ok);
Check("裸块帧：id/size/status 一致",
    parsedHeader.RequestId == 7 && parsedHeader.Size == 4 && parsedHeader.Status == BlockFrameStatus.Ok);
Check("裸块帧：hash 一致", parsedHeader.Hash == blockHash);
Check("裸块帧：data 起点恒为 44", BlockFrameHeader.DataOffset == 44 && parsedData.Span.SequenceEqual(blockBytes));
Check("裸块帧：last_of_file 位一致", parsedHeader.LastOfFile);

var staleVersion = FileVersion.Encode(new FileVersion(VersionVector.Empty.Increment(3), 0));
var failHeader = new BlockFrameHeader
{
    RequestId = 9,
    Status = BlockFrameStatus.Unavailable,
    CurrentVersion = staleVersion,
};
var failBytes = new byte[failHeader.HeadLength];
failHeader.WriteHead(failBytes);
var parsedFail = BlockFrameCodec.TryParse(failBytes, out var failedHeader, out var failedData);
Check("裸块帧：Unavailable 带版本往返",
    parsedFail == BlockFrameParseResult.Ok
    && failedHeader.Status == BlockFrameStatus.Unavailable
    && failedData.Length == 0
    && failedHeader.CurrentVersion.Span.SequenceEqual(staleVersion));

Throws<InvalidOperationException>(
    "裸块帧：Ok 帧不得带版本（否则 head/body 分段与线上布局错位）",
    () => new BlockFrameHeader
    {
        RequestId = 1,
        Size = 4,
        Status = BlockFrameStatus.Ok,
        Hash = blockHash,
        CurrentVersion = staleVersion,
    }.WriteHead(new byte[64]));

// 八条拒绝规则。少一条就等于把"某种坏帧"放进解析器，而坏帧的表现通常是"写出短文件/错块"，
// 不会在功能用例里显形。
Check("裸块帧：不足 44 B → TooShort",
    BlockFrameCodec.TryParse(new byte[43], out _, out _) == BlockFrameParseResult.TooShort);
Check("裸块帧：size 超上限 → SizeTooLarge",
    BlockFrameCodec.TryParse(
        WithUInt32(frameBytes, 4, (uint)BlockPayload.MaxBlockBytes + 1), out _, out _)
        == BlockFrameParseResult.SizeTooLarge);
Check("裸块帧：status 越界 → BadStatus",
    BlockFrameCodec.TryParse(WithByte(frameBytes, 8, 3), out _, out _) == BlockFrameParseResult.BadStatus);
Check("裸块帧：flags 有未定义位 → BadFlags",
    BlockFrameCodec.TryParse(WithByte(frameBytes, 9, 0x80), out _, out _) == BlockFrameParseResult.BadFlags);
Check("裸块帧：版本超长 → VersionTooLong",
    BlockFrameCodec.TryParse(
        WithUInt16(frameBytes, 10, BlockFrameHeader.MaxVersionBytes + 1), out _, out _)
        == BlockFrameParseResult.VersionTooLong);
Check("裸块帧：截断 → LengthMismatch",
    BlockFrameCodec.TryParse(frameBytes[..^1], out _, out _) == BlockFrameParseResult.LengthMismatch);

var withTrailingByte = new byte[frameBytes.Length + 1];
frameBytes.CopyTo(withTrailingByte, 0);
Check("裸块帧：尾部多出字节 → LengthMismatch（不静默忽略）",
    BlockFrameCodec.TryParse(withTrailingByte, out _, out _) == BlockFrameParseResult.LengthMismatch);
Check("裸块帧：Ok 却 0 字节 → EmptyOkBlock",
    BlockFrameCodec.TryParse(new byte[BlockFrameHeader.SizeBytes], out _, out _)
        == BlockFrameParseResult.EmptyOkBlock);

var failureWithData = WithUInt32(new byte[BlockFrameHeader.SizeBytes + 4], 4, 4);
failureWithData[8] = (byte)BlockFrameStatus.Unavailable;
Check("裸块帧：非 Ok 却带数据 → DataOnFailure",
    BlockFrameCodec.TryParse(failureWithData, out _, out _) == BlockFrameParseResult.DataOnFailure);

// 分段写：块帧的 payload 是"前缀 + 版本"与"裸块数据"两段，CRC 必须跨两段累计。
// 这条用例证明"分段"不改变线上字节 —— 否则接收侧会看到与整块写不同的帧。
var splitPipe = new Pipe(new PipeOptions(
    pauseWriterThreshold: 32 << 20, resumeWriterThreshold: 16 << 20, useSynchronizationContext: false));
await new FrameWriter().WriteSegmentedAsync(
    splitPipe.Writer,
    FrameType.Response,
    frameBytes.AsMemory(0, BlockFrameHeader.SizeBytes),
    blockBytes,
    FrameFlags.RawBlock,
    default);
var splitRead = await splitPipe.Reader.ReadAsync();
var splitBytes = splitRead.Buffer.ToArray();

var joinedPipe = new Pipe(new PipeOptions(
    pauseWriterThreshold: 32 << 20, resumeWriterThreshold: 16 << 20, useSynchronizationContext: false));
await new FrameWriter().WriteAsync(
    joinedPipe.Writer, FrameType.Response, frameBytes, FrameFlags.RawBlock, default);
var joinedRead = await joinedPipe.Reader.ReadAsync();
var joinedBytes = joinedRead.Buffer.ToArray();

Check("分段写与整块写产生完全相同的字节", splitBytes.AsSpan().SequenceEqual(joinedBytes));

var rereadPipe = new Pipe(new PipeOptions(
    pauseWriterThreshold: 32 << 20, resumeWriterThreshold: 16 << 20, useSynchronizationContext: false));
rereadPipe.Writer.Write(splitBytes);
await rereadPipe.Writer.FlushAsync();
using var frameBuffer = MemoryPool<byte>.Shared.Rent(FrameWriter.MaxFrameBytes);
var reread = new FrameReader();
var rereadResult = await reread.ReadAsync(rereadPipe.Reader, frameBuffer, default);
Check("分段写：CRC 跨两段计算，读回校验通过",
    rereadResult == FrameReadResult.Ok && reread.LastHeader.Flags == FrameFlags.RawBlock);

Check("RawBlock 只允许出现在 Response 帧上（读侧拒绝）",
    !FrameReader.TryReadHeader(WithByte(splitBytes, 4, (byte)FrameType.Index), out _));

Console.WriteLine("== 消息目录 ==");
var knownTypes = new[]
{
    FrameType.Hello,
    FrameType.ClusterConfig,
    FrameType.Index,
    FrameType.IndexUpdate,
    FrameType.Request,
    FrameType.Response,
    FrameType.Progress,
    FrameType.Ping,
    FrameType.Close,
    FrameType.IndexWatch,
    FrameType.IndexChanged,
};

var allKnown = true;
foreach (var type in knownTypes)
{
    allKnown &= MessageCatalog.TryGetParser(type, out _);
}

Check("11 种帧类型都有 parser", allKnown);
Check("未知帧类型没有 parser", !MessageCatalog.TryGetParser((FrameType)99, out _));

// 索引变化通知（推送语义）：序号必须原样往返，否则客户端拿着错的 known_seq 会一直"已变化"。
var watch = new IndexWatch { Folder = "docs", KnownSeq = 42, WaitMs = 5000 };
Check("IndexWatch 往返一致", Roundtrip(watch) is IndexWatch w && w.Equals(watch));
var changed = new IndexChanged { Seq = 43, Changed = true };
Check("IndexChanged 往返一致", Roundtrip(changed) is IndexChanged c && c.Equals(changed));
Check("IndexWatch/IndexChanged 各有自己的帧类型",
    MessageCatalog.GetFrameType(watch) == FrameType.IndexWatch
    && MessageCatalog.GetFrameType(changed) == FrameType.IndexChanged);

var hello = new Hello
{
    DeviceName = "pc",
    ClientName = "fsync",
    ClientVersion = "0.1.0",
    ProtoVersion = 1,
};
hello.Capabilities.Add("cdc-v1");
Check("Hello 往返一致", Roundtrip(hello) is Hello h && h.Equals(hello));

var index = new IndexMessage
{
    Folder = "docs",
    IndexId = ByteString.CopyFrom(1, 2, 3),
    FromSeq = 10,
    ToSeq = 12,
    Full = true,
};
index.Entries.Add(new FileEntry
{
    Path = "a/b.txt",
    Type = 0,
    Size = 123,
    MtimeUtc = 1_700_000_000,
    Version = ByteString.CopyFrom(9, 9),
    Blocks = { new Block { Offset = 0, Size = 123, Hash = ByteString.CopyFrom(new byte[32]) } },
});
Check("Index 嵌套区块往返一致",
    Roundtrip(index) is IndexMessage i && i.Equals(index));

Check("消息 → 帧类型映射",
    MessageCatalog.GetFrameType(hello) == FrameType.Hello
    && MessageCatalog.GetFrameType(index) == FrameType.Index);

Throws<InvalidOperationException>(
    "目录外消息序列化抛异常",
    () => MessageCatalog.Serialize(
        new Google.Protobuf.WellKnownTypes.Any(),
        new ArrayBufferWriter<byte>()));

Throws<ProtocolException>(
    "坏 payload 抛 ProtocolException",
    () => MessageCatalog.Deserialize(FrameType.Hello, new byte[] { 0xFF, 0xFF, 0xFF }));

Throws<ProtocolException>(
    "未知帧类型反序列化抛 ProtocolException",
    () => MessageCatalog.Deserialize((FrameType)99, ReadOnlySpan<byte>.Empty));

Console.WriteLine("== 能力协商 ==");
var parsed = CapabilitySet.Parse(["cdc-v1", "zstd", "unknown", "relay"]);
Check("解析已知 token",
    parsed.Count == 3
    && parsed.Contains(Capability.CdcV1)
    && parsed.Contains(Capability.ZstdBlocks)
    && parsed.Contains(Capability.Relay));
Check("未知 token 被忽略", !parsed.Contains(Capability.VersionStore));
Check("大小写敏感", CapabilitySet.Parse(["CDC-V1"]).Count == 0);

var both = CapabilitySet.Parse(["cdc-v1", "zstd", "versions", "relay", "e2e-relay"]);
var shared = parsed.Intersect(both);
Check("交集只保留双方共有",
    shared.Count == 3 && !shared.Contains(Capability.VersionStore));
Check("与空集交集为空", both.Intersect(CapabilitySet.Empty).Count == 0);
Check("token 往返一致", CapabilitySet.Parse(both.ToTokens()).Count == both.Count);

// index-watch 必须能被解析、也必须被生成：只加枚举不加 token 的话，Hello 里发出去的是别人的名字，
// 对端会以为我们声明了别的能力（ToTokens 的 switch 以前有个 `_ =>` 兜底，正好会犯这个错）。
var watchCap = CapabilitySet.Parse(["index-watch"]);
Check("index-watch 能被解析", watchCap.Contains(Capability.IndexWatch) && watchCap.Count == 1);
Check("index-watch 能生成 token", watchCap.ToTokens() is ["index-watch"]);

Check("CdcV1 单方 → 固定块",
    CapabilityPolicy.Decide(Capability.CdcV1, true, false) == CapabilityDecision.DegradeToFixedBlock);
Check("CdcV1 双方 → 启用",
    CapabilityPolicy.Decide(Capability.CdcV1, true, true) == CapabilityDecision.Enable);
Check("CdcV1 都不支持 → 固定块",
    CapabilityPolicy.Decide(Capability.CdcV1, false, false) == CapabilityDecision.DegradeToFixedBlock);
Check("Zstd 单方 → 不压缩",
    CapabilityPolicy.Decide(Capability.ZstdBlocks, false, true) == CapabilityDecision.DegradeToFixedBlock);
Check("E2eRelay 本方要求 → 拒绝",
    CapabilityPolicy.Decide(Capability.E2eRelay, true, false) == CapabilityDecision.RejectConnection);
Check("E2eRelay 对端要求 → 拒绝",
    CapabilityPolicy.Decide(Capability.E2eRelay, false, true) == CapabilityDecision.RejectConnection);
Check("E2eRelay 双方支持 → 启用",
    CapabilityPolicy.Decide(Capability.E2eRelay, true, true) == CapabilityDecision.Enable);
Check("E2eRelay 都不需要 → 直连",
    CapabilityPolicy.Decide(Capability.E2eRelay, false, false) == CapabilityDecision.DegradeToFixedBlock);

Console.WriteLine(failures == 0 ? $"\n全部通过：{checks} 项检查" : $"\n失败：{failures} / {checks}");
return failures == 0 ? 0 : 1;
