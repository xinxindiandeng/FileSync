using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Text;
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
};

var allKnown = true;
foreach (var type in knownTypes)
{
    allKnown &= MessageCatalog.TryGetParser(type, out _);
}

Check("9 种帧类型都有 parser", allKnown);
Check("未知帧类型没有 parser", !MessageCatalog.TryGetParser((FrameType)99, out _));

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
