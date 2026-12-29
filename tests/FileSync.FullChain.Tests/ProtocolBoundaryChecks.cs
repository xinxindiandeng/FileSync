using System.Buffers.Binary;
using System.Text;
using FileSync.Core;
using FileSync.Protocol;

namespace FileSync.FullChain.Tests;

/// <summary>
/// 协议层边界矩阵：不只测「成功/失败」，还测每种失败的具体分类、截断长度、
/// 头与载荷各自的上/下界，以及标志位组合的合法性。
/// </summary>
internal static class ProtocolBoundaryChecks
{
    public static async Task RunAsync()
    {
        await FrameMatrixAsync();
        await BlockFrameMatrixAsync();
        CapabilityMatrix();
        HashAndVersionMatrix();
    }

    private static async Task FrameMatrixAsync()
    {
        Suite.Section("协议·帧编解码边界矩阵");

        // 1) 尺寸矩阵：空载荷 → 零头边界 → 常见页 → 上限
        var sizes = new (string Label, int Size)[]
        {
            ("0 B", 0),
            ("1 B", 1),
            ("15 B", 15),
            ("16 B（头等长）", 16),
            ("4 KiB", 4 << 10),
            ("64 KiB（BlockEnvelopeBytes 边界）", 64 << 10),
            ("1 MiB", 1 << 20),
            ("MaxFrameBytes", FrameWriter.MaxFrameBytes),
        };

        foreach (var (label, size) in sizes)
        {
            var payload = new byte[size];
            for (var i = 0; i < size; i++)
            {
                payload[i] = (byte)((i * 131 + 17) & 0xFF);
            }

            var (result, header, got) = await TestWire.RoundTripAsync(FrameType.Ping, payload);
            Suite.Check($"帧往返 {label}：Result=Ok 且长度一致", result == FrameReadResult.Ok && header.Length == size, $"result={result} len={header.Length}");
            Suite.Check($"帧往返 {label}：载荷逐字节一致", got.Length == payload.Length && got.AsSpan().SequenceEqual(payload));
        }

        // 2) 写侧不变量
        var oversizeWrite = await TestWire.CaptureAsync(async () =>
        {
            var pipe = new System.IO.Pipelines.Pipe();
            var writer = new FrameWriter();
            await writer.WriteAsync(pipe.Writer, FrameType.Ping, new byte[FrameWriter.MaxFrameBytes + 1], FrameFlags.None, CancellationToken.None);
        });
        Suite.Check("写入 MaxFrameBytes + 1 → InvalidOperationException", oversizeWrite is InvalidOperationException, oversizeWrite?.GetType().Name);

        var illegalRawFlag = await TestWire.CaptureAsync(async () =>
        {
            var pipe = new System.IO.Pipelines.Pipe();
            var writer = new FrameWriter();
            await writer.WriteAsync(pipe.Writer, FrameType.Ping, new byte[4], FrameFlags.RawBlock, CancellationToken.None);
        });
        Suite.Check("非 Response 帧带 RawBlock → 写入拒绝", illegalRawFlag is InvalidOperationException, illegalRawFlag?.GetType().Name);

        var unknownFlag = await TestWire.CaptureAsync(async () =>
        {
            var pipe = new System.IO.Pipelines.Pipe();
            var writer = new FrameWriter();
            await writer.WriteAsync(pipe.Writer, FrameType.Ping, new byte[4], (FrameFlags)0x8000, CancellationToken.None);
        });
        Suite.Check("未定义 flags 位 → 写入拒绝", unknownFlag is InvalidOperationException, unknownFlag?.GetType().Name);

        var (rawResult, rawHeader, _) = await TestWire.RoundTripAsync(FrameType.Response, new byte[8], FrameFlags.RawBlock);
        Suite.Check("Response + RawBlock 合法且标志原样保留",
            rawResult == FrameReadResult.Ok && rawHeader.Type == FrameType.Response && rawHeader.Flags == FrameFlags.RawBlock);

        var compositeFlags = FrameFlags.Compressed | FrameFlags.LastOfStream;
        var (flagResult, flagHeader, _) = await TestWire.RoundTripAsync(FrameType.Progress, new byte[8], compositeFlags);
        Suite.Check("Compressed|LastOfStream 标志原样保留", flagResult == FrameReadResult.Ok && flagHeader.Flags == compositeFlags);

        // 3) 读侧坏帧分类（每一种返回码都有对照）
        var payloadBytes = "payload"u8.ToArray();

        Suite.Check("魔数错 → BadMagic",
            (await TestWire.ReadRawAsync(TestWire.BuildFrame(payloadBytes, magic: 0x1234))).Result == FrameReadResult.BadMagic);

        Suite.Check("版本号未知 → UnsupportedVersion",
            (await TestWire.ReadRawAsync(TestWire.BuildFrame(payloadBytes, version: 2))).Result == FrameReadResult.UnsupportedVersion);

        Suite.Check("声明长度 -1 → TooLarge",
            (await TestWire.ReadRawAsync(TestWire.BuildFrame([], lengthOverride: -1))).Result == FrameReadResult.TooLarge);

        Suite.Check("声明长度 MaxFrameBytes + 1 → TooLarge",
            (await TestWire.ReadRawAsync(TestWire.BuildFrame([], lengthOverride: FrameWriter.MaxFrameBytes + 1))).Result == FrameReadResult.TooLarge);

        Suite.Check("未知帧类型 → Malformed",
            (await TestWire.ReadRawAsync(TestWire.BuildFrame(payloadBytes, type: (FrameType)999))).Result == FrameReadResult.Malformed);

        Suite.Check("读侧：非 Response 带 RawBlock → Malformed",
            (await TestWire.ReadRawAsync(TestWire.BuildFrame(payloadBytes, type: FrameType.Ping, flags: FrameFlags.RawBlock))).Result == FrameReadResult.Malformed);

        Suite.Check("读侧：未定义 flags 位 → Malformed",
            (await TestWire.ReadRawAsync(TestWire.BuildFrame(payloadBytes, type: FrameType.Ping, flags: (FrameFlags)0x8000))).Result == FrameReadResult.Malformed);

        var validFrame = TestWire.BuildFrame(payloadBytes, type: FrameType.Ping);
        Suite.Check("CRC 不符 → BadChecksum",
            (await TestWire.ReadRawAsync(TestWire.BuildFrame(payloadBytes, crcOverride: 0xDEADBEEF))).Result == FrameReadResult.BadChecksum);
        Suite.Check("同字节但 CRC 正确 → Ok（对照）",
            (await TestWire.ReadRawAsync(validFrame)).Result == FrameReadResult.Ok);

        // 4) 截断矩阵：空流 / 头截断（1、5、15 B）/ 载荷截断
        Suite.Check("空流 → Eof", (await TestWire.ReadRawAsync(ReadOnlyMemory<byte>.Empty)).Result == FrameReadResult.Eof);

        foreach (var cut in new[] { 1, 5, 15 })
        {
            var truncatedHeader = validFrame.AsSpan(0, cut).ToArray();
            Suite.Check($"头截断 {cut} B → Malformed", (await TestWire.ReadRawAsync(truncatedHeader)).Result == FrameReadResult.Malformed);
        }

        var truncatedPayload = validFrame.AsSpan(0, FrameWriter.HeaderSize + payloadBytes.Length - 1).ToArray();
        Suite.Check("载荷截断 1 B → Malformed", (await TestWire.ReadRawAsync(truncatedPayload)).Result == FrameReadResult.Malformed);
        Suite.Check("恰好头 + 全载荷 → Ok（对照）", (await TestWire.ReadRawAsync(validFrame)).Result == FrameReadResult.Ok);

        // 5) 多帧串联：同一 Pipe 写 3 帧，按序读出
        var multi = new System.IO.Pipelines.Pipe();
        var multiWriter = new FrameWriter();
        await multiWriter.WriteAsync(multi.Writer, FrameType.Ping, "one"u8.ToArray(), FrameFlags.None, CancellationToken.None);
        await multiWriter.WriteAsync(multi.Writer, FrameType.Ping, "two"u8.ToArray(), FrameFlags.LastOfStream, CancellationToken.None);
        await multiWriter.WriteAsync(multi.Writer, FrameType.Close, "three"u8.ToArray(), FrameFlags.None, CancellationToken.None);
        multi.Writer.Complete();

        var multiReader = new FrameReader();
        using var multiOwner = new BufferOwner(FrameReader.MaxFrameBytes);
        var multiOk = true;
        var texts = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var r = await multiReader.ReadAsync(multi.Reader, multiOwner, CancellationToken.None);
            multiOk &= r == FrameReadResult.Ok;
            texts.Add(Encoding.UTF8.GetString(multiOwner.Memory.Span[..multiReader.LastHeader.Length]));
        }

        Suite.Check("多帧串联 → 顺序与边界正确", multiOk && texts.Count == 3 && texts[0] == "one" && texts[1] == "two" && texts[2] == "three");

        // 6) 缓冲比声明的小属于编程错误（不返回枚举，直接抛）
        var smallBuffer = await TestWire.CaptureAsync(async () => { await TestWire.ReadRawAsync(validFrame, bufferSize: 4); });
        Suite.Check("读缓冲小于声明载荷 → InvalidOperationException", smallBuffer is InvalidOperationException, smallBuffer?.GetType().Name);
    }

    private static async Task BlockFrameMatrixAsync()
    {
        Suite.Section("协议·裸块帧（BlockFrame）边界矩阵");

        var data = "abcd"u8.ToArray();
        var hash = BlockHasher.Compute(data);

        var okBytes = BuildBlockFrame(7, data.Length, BlockFrameStatus.Ok, lastOfFile: true, hash, data, []);
        var parseOk = BlockFrameCodec.TryParse(okBytes, out var okHeader, out var okData);
        Suite.Check("裸块往返 Ok：id/size/status 一致",
            parseOk == BlockFrameParseResult.Ok && okHeader.RequestId == 7 && okHeader.Size == 4 && okHeader.Status == BlockFrameStatus.Ok);
        Suite.Check("裸块往返 Ok：hash / last_of_file / data 一致",
            okHeader.Hash == hash && okHeader.LastOfFile && okData.Span.SequenceEqual(data));
        Suite.Check("裸块：data 偏移恒为 44", BlockFrameHeader.DataOffset == 44 && okHeader.HeadLength == 44);

        var emptyOk = BuildBlockFrame(1, 0, BlockFrameStatus.Ok, lastOfFile: false, default, [], []);
        Suite.Check("Ok + 0 字节 → EmptyOkBlock",
            BlockFrameCodec.TryParse(emptyOk, out _, out _) == BlockFrameParseResult.EmptyOkBlock);

        var maxData = new byte[BlockPayload.MaxBlockBytes];
        maxData.AsSpan().Fill(0x5A);
        var maxHash = BlockHasher.Compute(maxData);
        var maxFrame = BuildBlockFrame(2, maxData.Length, BlockFrameStatus.Ok, lastOfFile: true, maxHash, maxData, []);
        var parseMax = BlockFrameCodec.TryParse(maxFrame, out var maxHeader, out var maxGot);
        Suite.Check("size == MaxBlockBytes（8 MiB）合法",
            parseMax == BlockFrameParseResult.Ok && maxHeader.Size == BlockPayload.MaxBlockBytes && maxGot.Length == maxData.Length,
            $"parse={parseMax}");

        var tooBig = new byte[BlockFrameHeader.SizeBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(tooBig, 9);
        BinaryPrimitives.WriteUInt32LittleEndian(tooBig.AsSpan(4), (uint)(BlockPayload.MaxBlockBytes + 1));
        tooBig[8] = (byte)BlockFrameStatus.Ok;
        Suite.Check("size == MaxBlockBytes + 1 → SizeTooLarge",
            BlockFrameCodec.TryParse(tooBig, out _, out _) == BlockFrameParseResult.SizeTooLarge);

        var badStatus = (byte[])okBytes.Clone();
        badStatus[8] = 3;
        Suite.Check("status=3（未定义）→ BadStatus", BlockFrameCodec.TryParse(badStatus, out _, out _) == BlockFrameParseResult.BadStatus);

        var badFlags = (byte[])okBytes.Clone();
        badFlags[9] = 0x80;
        Suite.Check("flags 未定义位 → BadFlags", BlockFrameCodec.TryParse(badFlags, out _, out _) == BlockFrameParseResult.BadFlags);

        var version = FileVersion.Encode(new FileVersion(VersionVector.Empty.Increment(9), 12345));
        var unavailable = BuildBlockFrame(8, 0, BlockFrameStatus.Unavailable, lastOfFile: false, default, [], version);
        var parseUnavailable = BlockFrameCodec.TryParse(unavailable, out var failHeader, out var failData);
        Suite.Check("Unavailable 带版本往返一致",
            parseUnavailable == BlockFrameParseResult.Ok
            && failHeader.Status == BlockFrameStatus.Unavailable
            && failHeader.CurrentVersion.Span.SequenceEqual(version)
            && failData.Length == 0);

        var maxVersion = new byte[BlockFrameHeader.MaxVersionBytes];
        var maxVersionFrame = BuildBlockFrame(3, 0, BlockFrameStatus.Error, lastOfFile: false, default, [], maxVersion);
        var parseMaxVersion = BlockFrameCodec.TryParse(maxVersionFrame, out var maxVersionHeader, out _);
        Suite.Check("version_len == 2048 合法",
            parseMaxVersion == BlockFrameParseResult.Ok && maxVersionHeader.CurrentVersion.Length == BlockFrameHeader.MaxVersionBytes);

        var longVersion = new byte[BlockFrameHeader.SizeBytes + BlockFrameHeader.MaxVersionBytes + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(longVersion, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(longVersion.AsSpan(10), (ushort)(BlockFrameHeader.MaxVersionBytes + 1));
        longVersion[8] = (byte)BlockFrameStatus.Unavailable;
        Suite.Check("version_len == 2049 → VersionTooLong",
            BlockFrameCodec.TryParse(longVersion, out _, out _) == BlockFrameParseResult.VersionTooLong);

        Suite.Check("总长少 1 字节 → LengthMismatch",
            BlockFrameCodec.TryParse(okBytes.AsMemory(0, okBytes.Length - 1), out _, out _) == BlockFrameParseResult.LengthMismatch);

        var withTrailingByte = new byte[okBytes.Length + 1];
        okBytes.CopyTo(withTrailingByte, 0);
        Suite.Check("尾部多 1 字节 → LengthMismatch",
            BlockFrameCodec.TryParse(withTrailingByte, out _, out _) == BlockFrameParseResult.LengthMismatch);

        var failureWithData = BuildBlockFrame(4, 1, BlockFrameStatus.Unavailable, lastOfFile: false, default, [0x01], []);
        Suite.Check("非 Ok 却带正文 → DataOnFailure",
            BlockFrameCodec.TryParse(failureWithData, out _, out _) == BlockFrameParseResult.DataOnFailure);

        Suite.Check("短于 44 B → TooShort",
            BlockFrameCodec.TryParse(new byte[43], out _, out _) == BlockFrameParseResult.TooShort);
    }

    private static void CapabilityMatrix()
    {
        Suite.Section("协议·能力协商矩阵");

        Suite.Check("空集合不含任何能力", CapabilitySet.Empty.Count == 0 && !CapabilitySet.Empty.Contains(Capability.CdcV1));

        var all = CapabilitySet.Parse(["cdc-v1", "zstd", "versions", "relay", "e2e-relay", "session-revalidate"]);
        Suite.Check("6 个已知 token 全部解析", all.Count == 6 && all.Contains(Capability.SessionRevalidate));

        var unknown = CapabilitySet.Parse(["cdc-v1", "unknown-feature", "", "CDC-V1"]);
        Suite.Check("未知 / 大小写不符的 token 静默忽略", unknown.Count == 1 && unknown.Contains(Capability.CdcV1));

        Suite.Check("ToTokens 与 Parse 互逆", CapabilitySet.Parse(all.ToTokens()).Count == all.Count);

        var left = CapabilitySet.Parse(["cdc-v1", "zstd"]);
        var right = CapabilitySet.Parse(["zstd", "versions"]);
        var both = left.Intersect(right);
        Suite.Check("交集只保留双方共有项", both.Count == 1 && both.Contains(Capability.ZstdBlocks));
        Suite.Check("交集对称", right.Intersect(left).Count == both.Count && right.Intersect(left).Contains(Capability.ZstdBlocks));
        Suite.Check("与空集交集为空", left.Intersect(CapabilitySet.Empty).Count == 0);

        Suite.Check("E2eRelay 单方要求 → RejectConnection（双向）",
            CapabilityPolicy.Decide(Capability.E2eRelay, true, false) == CapabilityDecision.RejectConnection
            && CapabilityPolicy.Decide(Capability.E2eRelay, false, true) == CapabilityDecision.RejectConnection);
        Suite.Check("E2eRelay 双方都不需要 → DegradeToFixedBlock",
            CapabilityPolicy.Decide(Capability.E2eRelay, false, false) == CapabilityDecision.DegradeToFixedBlock);
        Suite.Check("E2eRelay 双方都有 → Enable",
            CapabilityPolicy.Decide(Capability.E2eRelay, true, true) == CapabilityDecision.Enable);
        Suite.Check("普通能力单方支持 → DegradeToFixedBlock",
            CapabilityPolicy.Decide(Capability.CdcV1, true, false) == CapabilityDecision.DegradeToFixedBlock);
        Suite.Check("普通能力双方支持 → Enable",
            CapabilityPolicy.Decide(Capability.CdcV1, true, true) == CapabilityDecision.Enable);
    }

    private static void HashAndVersionMatrix()
    {
        Suite.Section("核心·哈希 / 版本 / CDC 跨平台不变量");

        var h = BlockHasher.Compute("hello world"u8);
        var hb = new byte[BlockHash.SizeBytes];
        h.WriteTo(hb);
        Suite.Check("BlockHash.WriteTo / From 往返一致", BlockHash.From(hb) == h);
        Suite.Check("不同内容哈希不同", BlockHasher.Compute("hello worlD"u8) != h);

        var v1 = VersionVector.Empty.Increment(1);
        var v2 = v1.Increment(1);
        var other = VersionVector.Empty.Increment(2);
        Suite.Check("VersionVector：Increment 递进", v1.Compare(v2) == VersionRelation.Less);
        Suite.Check("VersionVector：双端各改 → Concurrent", v1.Compare(other) == VersionRelation.Concurrent);
        Suite.Check("VersionVector：Merge 同时支配两侧",
            v1.Merge(other).Compare(v1) == VersionRelation.Greater && v1.Merge(other).Compare(other) == VersionRelation.Greater);

        var fv = new FileVersion(v2, 1234567L);
        var fvBytes = FileVersion.Encode(fv);
        Suite.Check("FileVersion.Encode / TryDecode 往返", FileVersion.TryDecode(fvBytes, out var back) && back.Equals(fv));
        Suite.Check("FileVersion 截断 → TryDecode 返回 false", !FileVersion.TryDecode(fvBytes.AsSpan(0, fvBytes.Length - 1), out _));
        var withExtra = new byte[fvBytes.Length + 1];
        fvBytes.CopyTo(withExtra, 0);
        Suite.Check("FileVersion 尾部多 1 字节 → TryDecode 返回 false", !FileVersion.TryDecode(withExtra, out _));

        var cdc = new byte[2 << 20];
        for (var i = 0; i < cdc.Length; i++)
        {
            cdc[i] = (byte)((uint)i * 2654435761u >> 24);
        }

        var p2 = CdcParams.ForFileSize(4L << 20);
        var cuts = new int[128];
        var count = FastCdc.Split(cdc, p2, cuts);
        Suite.Check("CDC：2 MiB 数据产生切点", count > 0, $"cuts={count}");

        var within = true;
        var previous = 0;
        for (var i = 0; i < count; i++)
        {
            var size = cuts[i] - previous;
            if (size < p2.Min || size > p2.Max)
            {
                within = false;
            }

            previous = cuts[i];
        }

        Suite.Check("CDC：已产出块长都在 [Min, Max] 内", within);

        var again = new int[128];
        var count2 = FastCdc.Split(cdc, p2, again);
        Suite.Check("CDC：重复计算切点完全一致", count2 == count && again.AsSpan(0, count).SequenceEqual(cuts.AsSpan(0, count)));

        var tooSmall = new int[2];
        Suite.Check("CDC：切点缓冲不足返回已产出数量且不越界",
            FastCdc.Split(cdc, p2, tooSmall) == Math.Min(count, 2) && (count == 0 || tooSmall[0] == cuts[0]));
    }

    private static byte[] BuildBlockFrame(
        uint requestId,
        int size,
        BlockFrameStatus status,
        bool lastOfFile,
        BlockHash hash,
        ReadOnlySpan<byte> data,
        ReadOnlySpan<byte> version)
    {
        var header = new BlockFrameHeader
        {
            RequestId = requestId,
            Size = size,
            Status = status,
            LastOfFile = lastOfFile,
            Hash = hash,
            CurrentVersion = version.ToArray(),
        };

        var buffer = new byte[BlockFrameHeader.SizeBytes + data.Length + version.Length];
        header.WriteHead(buffer);
        data.CopyTo(buffer.AsSpan(BlockFrameHeader.SizeBytes));
        version.CopyTo(buffer.AsSpan(BlockFrameHeader.SizeBytes + data.Length));
        return buffer;
    }
}
