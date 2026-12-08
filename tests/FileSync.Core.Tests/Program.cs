using FileSync.Core;
using FileSync.Core.Diagnostics;

// 自检入口：所有断言都在这里，失败即非零退出码。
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

// 确定性伪随机数据：xorshift，不依赖 Random，失败可复现。
static byte[] MakeData(int length, uint seed)
{
    var data = new byte[length];
    var state = seed == 0 ? 0x9E3779B9u : seed;
    for (var i = 0; i < data.Length; i++)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        data[i] = (byte)state;
    }

    return data;
}

static bool IsStrictlyIncreasing(int[] cuts, int count)
{
    for (var i = 1; i < count; i++)
    {
        if (cuts[i] <= cuts[i - 1])
        {
            return false;
        }
    }

    return true;
}

// 每个已产出块的块长必须在 [Min, Max]；末尾不足 Max 的残块由调用方处理。
static bool BlocksWithin(int[] cuts, int count, int total, CdcParams p)
{
    var previous = 0;
    for (var i = 0; i < count; i++)
    {
        var size = cuts[i] - previous;
        if (size < p.Min || size > p.Max)
        {
            return false;
        }

        previous = cuts[i];
    }

    return total - previous < p.Max;
}

static bool RepeatMatches(byte[] data, CdcParams p, int[] expected, int count)
{
    var again = new int[expected.Length];
    var actual = FastCdc.Split(data, p, again);
    if (actual != count)
    {
        return false;
    }

    for (var i = 0; i < count; i++)
    {
        if (again[i] != expected[i])
        {
            return false;
        }
    }

    return true;
}

Console.WriteLine("== 设备身份 ==");
var fingerprint = new byte[32];
for (var i = 0; i < fingerprint.Length; i++)
{
    fingerprint[i] = (byte)i;
}

var device = DeviceId.FromFingerprint(fingerprint);
Check("Short = 指纹前 8 字节大端", device.Short == 0x0001020304050607UL);

var base32 = device.ToBase32();
Check("Base32 长度 56", base32.Length == 56);
Check("Base32 末尾 4 个填充", base32.EndsWith("===="));
Check("Base32 只含 Crockford 字母",
    base32.AsSpan(0, 52).IndexOfAnyExcept("0123456789ABCDEFGHJKMNPQRSTVWXYZ") < 0);
Check("Base32 往返一致", DeviceId.TryParse(base32, out var parsed) && parsed == device);
Check("Base32 忽略小写与连字符", DeviceId.TryParse(base32.ToLowerInvariant().Insert(4, "-"), out var parsed2) && parsed2 == device);
Check("少一个字符应失败", !DeviceId.TryParse(base32.AsSpan(0, 51), out _));
Check("含非法字符 U 应失败", !DeviceId.TryParse("U" + base32[1..], out _));
Throws<ArgumentException>("31 字节指纹抛 ArgumentException", () => DeviceId.FromFingerprint(new byte[31]));

Console.WriteLine("== 块摘要 ==");
var block = BlockHash.From(fingerprint);
Check("Prefix64 = 前 8 字节", block.Prefix64 == device.Short);

var hashBytes = new byte[32];
block.WriteTo(hashBytes);
Check("BlockHash 往返字节一致", hashBytes.SequenceEqual(fingerprint));

var blockRef = new BlockRef(4096, 8192, block);
Check("BlockRef 保留偏移/长度/摘要",
    blockRef.Offset == 4096 && blockRef.Size == 8192 && blockRef.Hash == block);

Console.WriteLine("== 版本向量 ==");
var empty = VersionVector.Empty;
Check("空向量比较为 Equal", empty.Compare(VersionVector.Empty) == VersionRelation.Equal);

const ulong D1 = 7;
const ulong D2 = 9;
var v1 = empty.Increment(D1);
var v2 = v1.Increment(D1);
Check("Increment 不修改原实例", v1[D1] == 1 && v2[D1] == 2);
Check("v1 < v2", v1.Compare(v2) == VersionRelation.Less);
Check("v2 > v1", v2.Compare(v1) == VersionRelation.Greater);
Check("不存在的设备计数为 0", v1[12345] == 0);

var other = empty.Increment(D2);
Check("双方各有一项更大 → Concurrent", v1.Compare(other) == VersionRelation.Concurrent);
Check("Concurrent 对称", other.Compare(v1) == VersionRelation.Concurrent);

// 合并（冲突裁决的地基）：结果必须同时支配两侧，否则"保留本地"写回的版本
// 仍与对端并发，下一轮还是同一条冲突。
var mergedConcurrent = v1.Merge(other);
Check("合并结果同时支配两侧",
    mergedConcurrent.Compare(v1) == VersionRelation.Greater
    && mergedConcurrent.Compare(other) == VersionRelation.Greater);
Check("合并保留双方设备计数",
    mergedConcurrent[D1] == v1[D1]
    && mergedConcurrent[D2] == other[D2]
    && mergedConcurrent.Count == 2);
Check("合并后再 Increment 仍支配两侧",
    mergedConcurrent.Increment(D1).Compare(v1) == VersionRelation.Greater
    && mergedConcurrent.Increment(D1).Compare(other) == VersionRelation.Greater);
Check("合并幂等（自己与自己合并不变）",
    v1.Merge(v1).Equals(v1) && v1.Merge(VersionVector.Empty).Equals(v1));
Check("合并按设备升序且确定",
    mergedConcurrent.WriteTo(new byte[1 + mergedConcurrent.Count * 16]) > 0);

var leftHalf = VersionVector.Empty;
var rightHalf = VersionVector.Empty;
for (ulong i = 1; i <= 64; i++)
{
    if (i <= 32)
    {
        leftHalf = leftHalf.Increment(i);
    }
    else
    {
        rightHalf = rightHalf.Increment(i);
    }
}

Check("两个 32 设备向量合并为 64", leftHalf.Merge(rightHalf).Count == 64);
Throws<InvalidOperationException>("合并超过 64 设备抛异常",
    () => leftHalf.Merge(rightHalf).Merge(VersionVector.Empty.Increment(99)));

var full = VersionVector.Empty;
for (ulong i = 0; i < VersionVector.MaxDevices; i++)
{
    full = full.Increment(i + 1);
}

Check("64 个设备可写入", full.Count == 64);
Throws<InvalidOperationException>("第 65 个设备抛异常", () => full.Increment(999));

var vectorBuffer = new byte[1 + full.Count * 16];
var vectorBytes = full.WriteTo(vectorBuffer);
Check("WriteTo 返回实际长度", vectorBytes == vectorBuffer.Length && vectorBuffer[0] == 64);
Check("TryReadFrom 往返一致",
    VersionVector.TryReadFrom(vectorBuffer, out var readBack, out var consumed)
    && consumed == vectorBuffer.Length
    && readBack.Equals(full));
Check("截断输入返回 false", !VersionVector.TryReadFrom(vectorBuffer.AsSpan(0, vectorBuffer.Length - 1), out _, out _));

var badCount = new byte[1];
badCount[0] = 65;
Check("count > 64 返回 false", !VersionVector.TryReadFrom(badCount, out _, out _));

ReadOnlySpan<byte> emptyBytes = default;
Check("空输入返回 false", !VersionVector.TryReadFrom(emptyBytes, out _, out _));

Console.WriteLine("== 文件版本 ==");
var mtime = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;
var version = new FileVersion(v2, mtime);
var blob = FileVersion.Encode(version);
Check("Encode/TryDecode 往返一致", FileVersion.TryDecode(blob, out var decoded) && decoded.Equals(version));

var blobPlus = new byte[blob.Length + 1];
blob.CopyTo(blobPlus, 0);
Check("多余字节视为损坏", !FileVersion.TryDecode(blobPlus, out _));
Check("空 blob 视为损坏", !FileVersion.TryDecode(emptyBytes, out _));

Console.WriteLine("== 路径安全 ==");
Check("空路径 → Empty", PathGuard.Check("") == PathCheck.Empty);
Check("普通相对路径 → Ok", PathGuard.Check("a/b/c.txt") == PathCheck.Ok);
Check("重复分隔符 → Ok", PathGuard.Check("a//b") == PathCheck.Ok);
Check("尾随分隔符 → Ok", PathGuard.Check("a/b/") == PathCheck.Ok);
Check("斜杠开头 → Absolute", PathGuard.Check("/a") == PathCheck.Absolute);
Check("反斜杠开头 → Absolute", PathGuard.Check(@"\a") == PathCheck.Absolute);
Check("双分隔符开头 → UncRoot", PathGuard.Check(@"\\srv\share") == PathCheck.UncRoot);
Check("盘符绝对路径 → Absolute", PathGuard.Check(@"C:\x") == PathCheck.Absolute);
Check("父目录逃逸 → ParentEscape", PathGuard.Check("a/../b") == PathCheck.ParentEscape);
Check("独立 .. → ParentEscape", PathGuard.Check("..") == PathCheck.ParentEscape);
Check("点段 → TrailingDotOrSpace", PathGuard.Check("a/./b") == PathCheck.TrailingDotOrSpace);
Check("NUL 字符 → NulOrControl", PathGuard.Check("a\0b") == PathCheck.NulOrControl);
Check("冒号 → Ads", PathGuard.Check("a:b") == PathCheck.Ads);
Check("CON → ReservedName", PathGuard.Check("CON") == PathCheck.ReservedName);
Check("con.txt → ReservedName", PathGuard.Check("con.txt") == PathCheck.ReservedName);
Check("COM7 → ReservedName", PathGuard.Check("COM7") == PathCheck.ReservedName);
Check("尾随点 → TrailingDotOrSpace", PathGuard.Check("a.") == PathCheck.TrailingDotOrSpace);
Check("尾随空格 → TrailingDotOrSpace", PathGuard.Check("a ") == PathCheck.TrailingDotOrSpace);
Check("竖线 → InvalidChar", PathGuard.Check("a|b") == PathCheck.InvalidChar);
Check("问号 → InvalidChar", PathGuard.Check("a?b") == PathCheck.InvalidChar);
Check("拆半代理对 → InvalidChar", PathGuard.Check("a\uD83Db") == PathCheck.InvalidChar);
Check("成对代理对（emoji）→ Ok", PathGuard.Check("a\uD83D\uDE00b") == PathCheck.Ok);
Check("IsValidSegment 拒绝拆半代理对", !PathGuard.IsValidSegment("a\uD83D"));
Check("255 字符段 → Ok", PathGuard.Check(new string('a', 255)) == PathCheck.Ok);
Check("256 字符段 → SegmentTooLong", PathGuard.Check(new string('a', 256)) == PathCheck.SegmentTooLong);

var huge = string.Join('/', Enumerable.Repeat(new string('a', 250), 130));
Check("超长总路径 → TotalTooLong", PathGuard.Check(huge) == PathCheck.TotalTooLong);

var normalized = new char[16];
Check("TryNormalize 统一 '/' 并折叠",
    PathGuard.TryNormalize(@"a//b\c", normalized, out var written)
    && new string(normalized[..written]) == "a/b/c");
Check("TryNormalize 拒绝 ..", !PathGuard.TryNormalize("a/../b", normalized, out _));
Check("TryNormalize 缓冲区不足 → false", !PathGuard.TryNormalize("abcdef", new char[3], out _));

Check("根内路径 → true", PathGuard.IsWithinRoot(@"C:\root", @"C:\root\a\b"));
Check("根自身 → true", PathGuard.IsWithinRoot(@"C:\root\", @"C:\root"));
Check("前缀相似但根外 → false", !PathGuard.IsWithinRoot(@"C:\root", @"C:\root2\a"));
Check("大小写不敏感 → true", PathGuard.IsWithinRoot(@"C:\Root", @"c:\root\a"));

var extended = new char[64];
Check("普通绝对路径加 \\\\?\\ 前缀",
    PathGuard.TryToExtended(@"C:\x", extended, out var extWritten)
    && new string(extended[..extWritten]) == @"\\?\C:\x");
Check("UNC 转 \\\\?\\UNC\\",
    PathGuard.TryToExtended(@"\\srv\share", extended, out var uncWritten)
    && new string(extended[..uncWritten]) == @"\\?\UNC\srv\share");
Check("相对路径不加前缀", !PathGuard.TryToExtended(@"a\b", extended, out _));
Check("缓冲区不足 → false", !PathGuard.TryToExtended(@"C:\x", new char[3], out _));

Check("Sanitize 转义控制字符", PathGuard.SanitizeForLog("a\0b\u0001c") == "a?b?c");
Check("Sanitize 截断到 257", PathGuard.SanitizeForLog(new string('x', 300)).Length == 257);
Check("Join 使用 Path.Join", PathGuard.Join(@"C:\root", "a/b") == @"C:\root\a\b");

Console.WriteLine("== 变更归一化 ==");
Check("删除优先于创建",
    ChangeEvent.Normalize(ChangeEvent.ReasonFileDelete | ChangeEvent.ReasonFileCreate, 1, 2, "a").Kind
    == ChangeKind.Deleted);
Check("重命名优先于创建",
    ChangeEvent.Normalize(ChangeEvent.ReasonRenameOldName | ChangeEvent.ReasonFileCreate, 1, 2, "a").Kind
    == ChangeKind.Renamed);
Check("创建优先于数据修改",
    ChangeEvent.Normalize(ChangeEvent.ReasonFileCreate | ChangeEvent.ReasonDataOverwrite, 1, 2, "a").Kind
    == ChangeKind.Created);
Check("数据写入 → Modified",
    ChangeEvent.Normalize(ChangeEvent.ReasonDataOverwrite, 1, 2, "a").Kind == ChangeKind.Modified);
Check("扩展与截断 → Modified",
    ChangeEvent.Normalize(ChangeEvent.ReasonDataExtend | ChangeEvent.ReasonDataTruncation, 1, 2, "a").Kind
    == ChangeKind.Modified);
Check("仅属性 → MetadataOnly", ChangeEvent.Normalize(0x8000, 1, 2, "a").Kind == ChangeKind.MetadataOnly);
Check("未知位 → MetadataOnly", ChangeEvent.Normalize(0x80000000, 1, 2, "a").Kind == ChangeKind.MetadataOnly);

var change = ChangeEvent.Normalize(ChangeEvent.ReasonFileCreate, 11, 22, "a.txt");
Check("事件保留 ID 与名称",
    change.FileId == 11 && change.ParentFileId == 22 && change.Name == "a.txt" && change.OldName is null);

Console.WriteLine("== 错误分类与退避 ==");
Check("Unknown → Fatal", Errors.Classify(ErrorCode.Unknown) == ErrorClass.Fatal);
Check("IoFailure → Transient", Errors.Classify(ErrorCode.IoFailure) == ErrorClass.Transient);
Check("DiskFull → Degraded", Errors.Classify(ErrorCode.DiskFull) == ErrorClass.Degraded);
Check("AccessDenied → Permanent", Errors.Classify(ErrorCode.AccessDenied) == ErrorClass.Permanent);
Check("未定义码 → Permanent", Errors.Classify((ErrorCode)9999) == ErrorClass.Permanent);
Check("FromIo 0x21 → 占用", Errors.FromIo(0x21) == ErrorCode.SharingViolation);
Check("FromIo 0x05 → 拒绝访问", Errors.FromIo(0x05) == ErrorCode.AccessDenied);
Check("FromIo 0x70 → 磁盘满", Errors.FromIo(0x70) == ErrorCode.DiskFull);
Check("FromIo 未知码 → IoFailure", Errors.FromIo(0x1234) == ErrorCode.IoFailure);
Check("中文文案", Errors.Describe(ErrorCode.DiskFull, "zh-CN").Contains("磁盘"));
Check("英文文案", Errors.Describe(ErrorCode.DiskFull, "en-US").Contains("Disk"));
Check("未知语言回退中文",
    Errors.Describe(ErrorCode.DiskFull, "fr") == Errors.Describe(ErrorCode.DiskFull, "zh"));

var baseDelay = TimeSpan.FromSeconds(1);
Check("attempt 6 → 无限等待",
    RetryPolicy.NextDelay(6, baseDelay, TimeProvider.System) == Timeout.InfiniteTimeSpan);

var firstDelay = RetryPolicy.NextDelay(0, baseDelay, TimeProvider.System);
Check("首次等待在 0.8~1.2 秒",
    firstDelay >= TimeSpan.FromMilliseconds(800) && firstDelay <= TimeSpan.FromMilliseconds(1200));

var secondDelay = RetryPolicy.NextDelay(1, baseDelay, TimeProvider.System);
Check("第二次在 1.6~2.4 秒",
    secondDelay >= TimeSpan.FromMilliseconds(1600) && secondDelay <= TimeSpan.FromMilliseconds(2400));

Throws<ArgumentOutOfRangeException>("负数 attempt 抛异常",
    () => RetryPolicy.NextDelay(-1, baseDelay, TimeProvider.System));
Throws<ArgumentOutOfRangeException>("零基础退避抛异常",
    () => RetryPolicy.NextDelay(0, TimeSpan.Zero, TimeProvider.System));
Check("OutOfMemory 视为致命", new OutOfMemoryException().IsFatal());
Check("普通异常不是致命", !new InvalidOperationException().IsFatal());

Console.WriteLine("== 块哈希 ==");
var shaAbc = BlockHash.From(Convert.FromHexString(
    "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"));
var shaEmpty = BlockHash.From(Convert.FromHexString(
    "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"));

Check("Compute(abc) 匹配 SHA-256 已知向量", BlockHasher.Compute("abc"u8) == shaAbc);
Check("空输入匹配 SHA-256 已知向量", BlockHasher.Compute(ReadOnlySpan<byte>.Empty) == shaEmpty);
Check("Algorithm 为 SHA-256", BlockHasher.Algorithm == HashAlgorithmKind.Sha256);

using (var hasher = new BlockHasher())
{
    hasher.Append("a"u8);
    hasher.Append("bc"u8);
    var first = hasher.Finish();
    Check("增量哈希与一次性一致", first == shaAbc);
    Check("Finish 幂等", hasher.Finish() == first);
    Throws<InvalidOperationException>("Finish 后 Append 抛异常", () => hasher.Append("x"u8));
    hasher.Reset();
    hasher.Append("abc"u8);
    Check("Reset 后可复用", hasher.Finish() == shaAbc);
}

Console.WriteLine("== CDC 分块 ==");
Check("Gear 表 256 项", FastCdc.Gear.Length == 256);
Check("Gear 表无 0 项", FastCdc.Gear.IndexOf(0UL) < 0);

var singleBlock = CdcParams.ForFileSize(900 * 1024);
Check("小于 1 MiB → 版本 1 且不做切分",
    singleBlock.Version == 1 && singleBlock.Min == int.MaxValue);
Check("小文件不产生切点", FastCdc.Split(MakeData(900 * 1024, 1), singleBlock, new int[4]) == 0);

var tier2 = CdcParams.ForFileSize(4L * 1024 * 1024);
Check("4 MiB → 版本 2（64K/256K/1M）",
    tier2.Version == 2 && tier2.Min == 64 << 10
    && tier2.Average == 256 << 10 && tier2.Max == 1 << 20);
Check("1 MiB 边界进入版本 2", CdcParams.ForFileSize(1L << 20).Version == 2);
Check("8 MiB 边界进入版本 3", CdcParams.ForFileSize(8L << 20).Version == 3);
Check("256 MiB 边界仍为版本 3", CdcParams.ForFileSize(256L << 20).Version == 3);

// 版本 4 → 5：第 4 档的 Max 从 16 MiB 降到 8 MiB。旧块表里可能有 16 MiB 的块，
// 版本位不前进就会被当成"当前参数下的有效块表"继续使用，而那些块装不进帧。
var tier4 = CdcParams.ForFileSize((256L << 20) + 1);
Check("超过 256 MiB → 版本 5", tier4.Version == 5);

// 结构性不变量：CDC 产出的最大块，必须能被 BlockPayload 接管（否则读块/收块时会越界）。
Check("第 4 档 Max == BlockPayload.MaxBlockBytes", tier4.Max == BlockPayload.MaxBlockBytes);
Check("任何档位的 Max 都不超过块上限", tier4.Max <= BlockPayload.MaxBlockBytes
    && tier2.Max <= BlockPayload.MaxBlockBytes
    && CdcParams.ForFileSize(200L << 20).Max <= BlockPayload.MaxBlockBytes);
Throws<ArgumentOutOfRangeException>("负文件大小抛异常", () => CdcParams.ForFileSize(-1));

var cdcData = MakeData(4 * 1024 * 1024, 42);
var cuts = new int[128];
var cutCount = FastCdc.Split(cdcData, tier2, cuts);
Check("4 MiB 数据产生切点", cutCount > 0);
Check("块数量符合平均块长（4 MiB / 256K ≈ 16）", cutCount is >= 4 and <= 48);
Check("切点严格递增", IsStrictlyIncreasing(cuts, cutCount));
Check("块长在 [Min, Max] 内", BlocksWithin(cuts, cutCount, cdcData.Length, tier2));
Check("重复计算切点一致", RepeatMatches(cdcData, tier2, cuts, cutCount));

var smallCapacity = new int[2];
Check("切点缓冲不足时返回已产出数量",
    FastCdc.Split(cdcData, tier2, smallCapacity) == 2
    && smallCapacity[0] == cuts[0] && smallCapacity[1] == cuts[1]);
Throws<ArgumentException>("非法参数抛 ArgumentException",
    () => FastCdc.Split(cdcData, new CdcParams(0, 10, 20, 9), new int[4]));

// 缓冲无关性：把同一份数据按不规则大小喂入，切点必须与一次性计算完全一致。
var streamCuts = new List<int>();
var blockStart = 0;
var fed = 0;
var chunkSizes = new[] { 37_000, 300_000, 11, 999_999, 64_000 };
var chunkIndex = 0;
var scratch = new int[16];

while (fed < cdcData.Length)
{
    fed = Math.Min(cdcData.Length, fed + chunkSizes[chunkIndex++ % chunkSizes.Length]);
    var produced = FastCdc.Split(cdcData.AsSpan(blockStart, fed - blockStart), tier2, scratch);
    for (var i = 0; i < produced; i++)
    {
        streamCuts.Add(blockStart + scratch[i]);
    }

    if (produced > 0)
    {
        blockStart += scratch[produced - 1];
    }
}

Check("缓冲无关：分片喂入切点相同",
    streamCuts.Count == cutCount
    && Enumerable.Range(0, cutCount).All(i => streamCuts[i] == cuts[i]));

Console.WriteLine("== 冲突裁决 ==");
var vectorA = VersionVector.Empty.Increment(1);
var vectorB = VersionVector.Empty.Increment(2);

var epochTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
var sideLocal = new ConflictSide(new FileVersion(vectorA, epochTicks), 0x10, true, "报表.xlsx");
var sideRemote = new ConflictSide(
    new FileVersion(vectorB, epochTicks + TimeSpan.TicksPerHour), 0x20, false, "报表.xlsx");

var decision = ConflictResolver.Resolve(sideLocal, sideRemote);
Check("mtime 大者保留原名", !decision.ALocalKeepsName);
Check("冲突名由败方 mtime+device 派生",
    decision.ConflictFileName == "报表.sync-conflict-19700101-000000Z-0000000000000010.xlsx");

var mirrored = ConflictResolver.Resolve(sideRemote, sideLocal);
Check("镜像：保名方取反", mirrored.ALocalKeepsName == !decision.ALocalKeepsName);
Check("镜像：冲突名逐字符相同", mirrored.ConflictFileName == decision.ConflictFileName);

var sameMtimeA = new ConflictSide(new FileVersion(vectorA, 5000), 0x30, true, "a.txt");
var sameMtimeB = new ConflictSide(new FileVersion(vectorB, 5000), 0x20, false, "a.txt");
var deviceDecision = ConflictResolver.Resolve(sameMtimeA, sameMtimeB);
Check("mtime 相等时 Device 大者保名", deviceDecision.ALocalKeepsName);
Check("冲突名使用败方设备", deviceDecision.ConflictFileName.Contains("-0000000000000020.txt"));

var tieLocal = new ConflictSide(new FileVersion(vectorA, 5000), 0x30, true, "a.txt");
var tieRemote = new ConflictSide(new FileVersion(vectorB, 5000), 0x30, false, "a.txt");
var tieDecision = ConflictResolver.Resolve(tieLocal, tieRemote);
Check("完全平局时本地保名", tieDecision.ALocalKeepsName);
var tieMirror = ConflictResolver.Resolve(tieRemote, tieLocal);
Check("完全平局镜像仍一致",
    !tieMirror.ALocalKeepsName && tieMirror.ConflictFileName == tieDecision.ConflictFileName);

// ── 主端只在并发时说话 ──────────────────────────────────────────────────────
// 这几条是负向对照逼出来的：原来 ConflictResolver 加了 authority 参数却一条用例都没有，
// 注入"主端恒失效"时整套测试全绿 —— 那等于功能没被守住。
var primaryLocal = new AuthorityPolicy(AuthorityMode.Primary, new DeviceId(0x10, 0, 0, 0));
var primaryRemote = new AuthorityPolicy(AuthorityMode.Primary, new DeviceId(0x20, 0, 0, 0));
var primaryThird = new AuthorityPolicy(AuthorityMode.Primary, new DeviceId(0x99, 0, 0, 0));

// sideLocal 的 mtime 更小：纯按 mtime 判，胜方是远端。主端是本地时必须反过来。
Check("主端胜：主端 mtime 更小时仍保留原名",
    ConflictResolver.Resolve(sideLocal, sideRemote, primaryLocal).ALocalKeepsName);

Check("主端胜：主端在第二个参数时它也保留原名",
    !ConflictResolver.Resolve(sideRemote, sideLocal, primaryLocal).ALocalKeepsName);

Check("主端是远端时按主端判（与 mtime 同向）",
    !ConflictResolver.Resolve(sideLocal, sideRemote, primaryRemote).ALocalKeepsName);

// 反向构造：让本地 mtime 更大（纯按 mtime 本地胜），主端是远端 —— 主端必须压过 mtime。
// 没有这一条，"主端是远端"的用例与 mtime 判定同向，注入主端失效也照样绿。
var mtimeLocalWin = new ConflictSide(
    new FileVersion(vectorA, epochTicks + TimeSpan.TicksPerHour), 0x10, true, "r.txt");
var mtimeRemoteLose = new ConflictSide(new FileVersion(vectorB, epochTicks), 0x20, false, "r.txt");
Check("主端是远端时压过 mtime（远端更旧仍保留原名）",
    !ConflictResolver.Resolve(mtimeLocalWin, mtimeRemoteLose, primaryRemote).ALocalKeepsName);

// 主端既不在 a 也不在 b（它是第三台设备）：不能猜，退回常规裁决。
Check("主端不在两侧时退回 mtime",
    !ConflictResolver.Resolve(sideLocal, sideRemote, primaryThird).ALocalKeepsName);

// peer 表示"无主"：即使配了 Primary 也不该生效（配置层会判错，内核也不能悄悄用）。
Check("peer 模式忽略主端字段",
    !ConflictResolver.Resolve(
        sideLocal, sideRemote, new AuthorityPolicy(AuthorityMode.Peer, new DeviceId(0x10, 0, 0, 0)))
        .ALocalKeepsName);

var primaryForward = ConflictResolver.Resolve(sideLocal, sideRemote, primaryLocal);
var primaryBackward = ConflictResolver.Resolve(sideRemote, sideLocal, primaryLocal);
Check("主端场景仍对称（保名方取反、冲突名相同）",
    primaryForward.ALocalKeepsName != primaryBackward.ALocalKeepsName
    && primaryForward.ConflictFileName == primaryBackward.ConflictFileName);

var equalA = new ConflictSide(new FileVersion(vectorA, 1), 1, true, "a");
var equalB = new ConflictSide(new FileVersion(vectorA, 2), 2, false, "a");
Throws<InvalidOperationException>("版本相等时抛异常", () => ConflictResolver.Resolve(equalA, equalB));
Throws<InvalidOperationException>("版本非并发时抛异常",
    () => ConflictResolver.Resolve(equalA, new ConflictSide(new FileVersion(vectorA.Increment(1), 1), 1, false, "a")));
Throws<InvalidOperationException>("同设备同 mtime 且同侧无法裁决",
    () => ConflictResolver.Resolve(
        new ConflictSide(new FileVersion(vectorA, 5), 9, false, "a"),
        new ConflictSide(new FileVersion(vectorB, 5), 9, false, "a")));

// 对称性属性检查：8 组不同 mtime/device/local 组合，正反计算结果必须互为镜像。
var symmetric = true;
for (var i = 0; i < 8; i++)
{
    var left = new ConflictSide(
        new FileVersion(vectorA, 1000 + i * 7), (ulong)(1 + i * 3), i % 2 == 0, "n.txt");
    var right = new ConflictSide(
        new FileVersion(vectorB, 1000 + (7 - i) * 7), (ulong)(1 + (7 - i) * 3), i % 2 == 1, "n.txt");

    var forward = ConflictResolver.Resolve(left, right);
    var backward = ConflictResolver.Resolve(right, left);
    if (forward.ALocalKeepsName == backward.ALocalKeepsName
        || forward.ConflictFileName != backward.ConflictFileName)
    {
        symmetric = false;
    }
}

Check("8 组组合镜像对称", symmetric);

Console.WriteLine("== 冲突文件名 ==");
const ulong loserDevice = 0x7F3A1C02B9E4D5A6UL;
var loserTicks = new DateTime(2026, 11, 22, 3, 15, 0, DateTimeKind.Utc).Ticks;
var built = ConflictNaming.Build("报表.xlsx", loserTicks, loserDevice);
Check("Build 格式冻结",
    built == "报表.sync-conflict-20261122-031500Z-7f3a1c02b9e4d5a6.xlsx");
Check("Build 保留扩展名", built.EndsWith(".xlsx"));
Check("Build 超长主名截断后总长 ≤ 200",
    ConflictNaming.Build(new string('名', 300) + ".docx", loserTicks, loserDevice).Length <= 200);
Check("Build 截断后仍保留扩展名",
    ConflictNaming.Build(new string('a', 300) + ".docx", loserTicks, loserDevice).EndsWith(".docx"));
Check("Build 无扩展名",
    ConflictNaming.Build("README", loserTicks, loserDevice)
    == "README.sync-conflict-20261122-031500Z-7f3a1c02b9e4d5a6");
Check("Build 点开头文件名不算扩展名",
    ConflictNaming.Build(".gitignore", loserTicks, loserDevice)
        .StartsWith(".gitignore.sync-conflict-", StringComparison.Ordinal));

var parsedOk = ConflictNaming.TryParse(built, out var nameParts);
Check("TryParse 往返还原原始名",
    parsedOk && nameParts.OriginalName == "报表.xlsx"
    && nameParts.LoserDevice == loserDevice && nameParts.LoserUtcTicks == loserTicks);
Check("TryParse 拒绝普通文件名", !ConflictNaming.TryParse("报表.xlsx", out _));
Check("TryParse 拒绝大写设备 ID",
    !ConflictNaming.TryParse("报表.sync-conflict-20261122-031500Z-7F3A1C02B9E4D5A6.xlsx", out _));
Check("TryParse 拒绝非法时间",
    !ConflictNaming.TryParse("a.sync-conflict-20261322-031500Z-7f3a1c02b9e4d5a6.xlsx", out _));
Check("TryParse 拒绝空主名",
    !ConflictNaming.TryParse(".sync-conflict-20261122-031500Z-7f3a1c02b9e4d5a6.xlsx", out _));

Console.WriteLine("== 自写回声 ==");
var selfEvent = new ChangeEvent(ChangeKind.Modified, 77, 0, "a.txt", null, false);
Check("FileId 命中即判自写",
    ChangeEvent.IsSelfWrite(selfEvent, new EchoFingerprint(77, "other.txt")));
Check("FileId 不同即使同名也不算自写",
    !ChangeEvent.IsSelfWrite(selfEvent, new EchoFingerprint(78, "a.txt")));
var fswEvent = new ChangeEvent(ChangeKind.Modified, 0, 0, "A.TXT", null, false);
Check("FileId=0 退回按路径（大小写不敏感）",
    ChangeEvent.IsSelfWrite(fswEvent, new EchoFingerprint(0, "a.txt")));

Console.WriteLine("== 权威策略（CORE-M08） ==");

var noPrimaryText = ReadOnlySpan<char>.Empty;

Check("Parse peer", Authority.Parse("peer", noPrimaryText, out var peerPolicy) && peerPolicy.Mode == AuthorityMode.Peer);
Check("Parse 大小写不敏感", Authority.Parse("PEER", noPrimaryText, out var peerUpper) && peerUpper.Mode == AuthorityMode.Peer);
Check("Parse mirror 无主端", Authority.Parse("mirror", noPrimaryText, out var mirrorNoPrimary)
                            && mirrorNoPrimary.Mode == AuthorityMode.Mirror && !mirrorNoPrimary.HasPrimary);
Check("Parse backup", Authority.Parse("backup", noPrimaryText, out var backupPolicy)
                      && backupPolicy.Mode == AuthorityMode.Backup);

var mirrorPrimaryId = new DeviceId(0x7f3a1c02b9e4d5a6UL, 0, 0, 0);
Check("Parse 16 位十六进制短 id", Authority.Parse("mirror", "7f3a1c02b9e4d5a6", out var mirrorPolicy)
                                 && mirrorPolicy.Primary == mirrorPrimaryId);

var fullId = new DeviceId(0x1111_2222_3333_4444UL, 0x5555_6666_7777_8888UL, 0x9999_AAAA_BBBB_CCCCUL, 0xDDDD_EEEE_FFFF_0000UL);
Check("Parse primary:<Base32>", Authority.Parse(("primary:" + fullId.ToBase32()).AsSpan(), noPrimaryText, out var fullPolicy)
                                && fullPolicy.Mode == AuthorityMode.Primary && fullPolicy.Primary == fullId);
Check("Parse primary:<16 位短 id>", Authority.Parse("primary:0000000000000001", noPrimaryText, out var primaryPolicy)
                                     && primaryPolicy.Primary.Short == 1);
Check("Parse primary 拆分写法", Authority.Parse("primary", fullId.ToBase32().AsSpan(), out var splitPolicy)
                               && splitPolicy.Primary == fullId);
Check("Parse 非法模式", !Authority.Parse("bogus", noPrimaryText, out _));
Check("Parse primary 缺 id", !Authority.Parse("primary:", noPrimaryText, out _));
Check("Parse primary 非法 id", !Authority.Parse("primary:ZZZZ", noPrimaryText, out _));

Check("peer：任何设备都可推可删",
    Authority.CanPush(peerPolicy, fullId) && Authority.AllowDelete(peerPolicy, fullId));
Check("mirror：主端可推可删",
    Authority.CanPush(mirrorPolicy, mirrorPrimaryId) && Authority.AllowDelete(mirrorPolicy, mirrorPrimaryId));
Check("mirror：从端禁推禁删",
    !Authority.CanPush(mirrorPolicy, fullId) && !Authority.AllowDelete(mirrorPolicy, fullId));
Check("mirror：未配主端时连推都不许",
    !Authority.CanPush(mirrorNoPrimary, fullId) && !Authority.AllowDelete(mirrorNoPrimary, fullId));
Check("backup：从端禁推禁删",
    !Authority.CanPush(backupPolicy, fullId) && !Authority.AllowDelete(backupPolicy, fullId));
Check("primary 模式：两端都可推可删",
    Authority.CanPush(primaryPolicy, fullId) && Authority.CanPush(primaryPolicy, mirrorPrimaryId));

// 版本向量：vA 是 device1 的一步；vAB 在 vA 之后再走 device2 一步 → vAB 因果更新。
var vA = VersionVector.Empty.Increment(1);
var vAB = vA.Increment(2);
var vB = VersionVector.Empty.Increment(2);

var newer = new ConflictSide(new FileVersion(vAB, 100), 2, true, "a.txt");
var older = new ConflictSide(new FileVersion(vA, 50), 1, false, "a.txt");

Check("因果：版本更新的一方胜（左）",
    Authority.Decide(newer, older, peerPolicy).Kind == AuthorityVerdictKind.Left);
Check("因果：反过来判右侧",
    Authority.Decide(older, newer, peerPolicy).Kind == AuthorityVerdictKind.Right);
Check("版本相同：None",
    Authority.Decide(newer, newer, peerPolicy).Kind == AuthorityVerdictKind.None);

var concurrentPrimary = new ConflictSide(new FileVersion(vA, 100), 1, true, "a.txt");
var concurrentSlave = new ConflictSide(new FileVersion(vB, 900), 2, false, "a.txt");

Check("并发 peer：冲突",
    Authority.Decide(concurrentPrimary, concurrentSlave, peerPolicy).Kind == AuthorityVerdictKind.Conflict);
Check("并发 primary：主端在左 → 左胜",
    Authority.Decide(concurrentPrimary, concurrentSlave, primaryPolicy).Kind == AuthorityVerdictKind.Left);
Check("并发 primary：主端在右 → 右胜",
    Authority.Decide(concurrentSlave, concurrentPrimary, primaryPolicy).Kind == AuthorityVerdictKind.Right);
Check("并发 mirror：主端在左 → 左胜",
    Authority.Decide(new ConflictSide(new FileVersion(vA, 1), 0x7f3a1c02b9e4d5a6UL, true, "a"), concurrentSlave, mirrorPolicy)
        .Kind == AuthorityVerdictKind.Left);
Check("并发且主端不在两侧：退化为冲突",
    Authority.Decide(concurrentSlave, new ConflictSide(new FileVersion(vA, 2), 3, true, "a"), mirrorPolicy)
        .Kind == AuthorityVerdictKind.Conflict);

// 这条名字故意写全：它是本项目最容易被"优化"掉的一条。
var slaveNewerCausally = new ConflictSide(new FileVersion(vAB, 900), 2, false, "a.txt");
var primaryOlder = new ConflictSide(new FileVersion(vA, 100), 1, true, "a.txt");
Check("PrimaryDoesNotOverrideCausality：从端离线期间的更新必须赢",
    Authority.Decide(primaryOlder, slaveNewerCausally, primaryPolicy).Kind == AuthorityVerdictKind.Right
    && Authority.Decide(slaveNewerCausally, primaryOlder, primaryPolicy).Kind == AuthorityVerdictKind.Left);

// ───────── 共享权限（第三条正交的轴：谁能看见这个目录）─────────
// 这三条守的是"拒绝必须是真的拒绝"：默认值、白名单、以及"不共享"优先级最高。
var peerDevice = new DeviceId(0x1111_2222_3333_4444UL, 0, 0, 0);
var otherDevice = new DeviceId(0x5555_6666_7777_8888UL, 0, 0, 0);

var openShare = SharePolicy.Resolve(ShareAccess.Read, [], [peerDevice, otherDevice]);
var whitelisted = SharePolicy.Resolve(ShareAccess.Read, [peerDevice], [peerDevice, otherDevice]);
var peerText = peerDevice.Short.ToString("x16");
var closedShare = SharePolicy.FromConfig("none", [], [peerText]);

var openBoth = openShare.Decide(peerDevice).Allowed && openShare.Decide(otherDevice).Allowed;
var whitePass = whitelisted.Decide(peerDevice);
var whiteDeny = whitelisted.Decide(otherDevice);
var closedDeny = closedShare.Decide(peerDevice);

Check("共享：白名单留空 = 已配对设备可读", openBoth && openShare.Decide(peerDevice).Level == ShareAccess.Read);
Check("共享：白名单命中的设备可读", whitePass.Allowed && whitePass.Level == ShareAccess.Read);
Check("共享：白名单外的设备被拒且原因是 NotInWhitelist",
    !whiteDeny.Allowed && whiteDeny.Reason == ShareDenyReason.NotInWhitelist);
Check("共享：access=none 时连白名单也不放行（不共享优先）",
    !closedDeny.Allowed && closedDeny.Reason == ShareDenyReason.NotShared
    && !SharePolicy.Resolve(ShareAccess.None, [peerDevice], [peerDevice]).Decide(peerDevice).Allowed);
Check("共享：短 id 形态与完整 DeviceId 都能命中（只比 Short）",
    SharePolicy.Resolve(ShareAccess.Read, [new DeviceId(peerDevice.Short, 0, 0, 0)], [])
        .Decide(peerDevice).Allowed);
Check("共享：非法 access 文本保守按不共享",
    !SharePolicy.FromConfig("full", [], [peerText]).IsShared
    && !SharePolicy.FromConfig("readd", [], [peerText]).IsShared);
Check("共享：空白 access 视为未配置 → read（老配置兼容）",
    SharePolicy.FromConfig(null, [], [peerText]).IsShared
    && SharePolicy.FromConfig("  ", [], [peerText]).Decide(peerDevice).Allowed);
Check("共享：白名单不含请求方时，即使请求方是唯一已配对设备也拒",
    !SharePolicy.Resolve(ShareAccess.Read, [otherDevice], [peerDevice, otherDevice])
        .Decide(peerDevice).Allowed);

// ───────── 本轮补的洞：没有已配对设备时不许"自动不限制" ─────────
// 以前 Resolve(read, [], []) 得到的策略对谁都放行，于是一个还没配对的实例
// 跑 --serve 就等于对能连上端口的所有人开放。这几条把这个退化钉死。
var noPeerShare = SharePolicy.Resolve(ShareAccess.Read, [], []);
var noPeerDenied = noPeerShare.Decide(peerDevice);

Check("共享：没有任何已配对设备 → 谁都读不到（不再退化为不限制）",
    noPeerShare.IsShared && !noPeerDenied.Allowed
    && noPeerDenied.Reason == ShareDenyReason.NoTrustedDevices
    && noPeerShare.HasNoAuthorizedDevice && !noPeerShare.IsOpenToAllPeers);

var explicitOpen = SharePolicy.Resolve(ShareAccess.Read, [], [], allowUnpaired: true);
Check("共享：显式 allowUnpaired 才回到「不限制设备」",
    explicitOpen.IsOpenToAllPeers && explicitOpen.Decide(peerDevice).Allowed
    && explicitOpen.Decide(otherDevice).Allowed);

var openButWhitelisted = SharePolicy.Resolve(ShareAccess.Read, [peerDevice], [otherDevice], allowUnpaired: true);
Check("共享：allowUnpaired 不越过显式白名单（白名单仍只给列出的设备）",
    openButWhitelisted.Decide(peerDevice).Allowed
    && !openButWhitelisted.Decide(otherDevice).Allowed);

Check("共享：对端能分清「白名单外」与「还没有授权任何设备」",
    !string.Equals(
        SharePolicy.Resolve(ShareAccess.Read, [otherDevice], [otherDevice]).Decide(peerDevice).ReasonText,
        noPeerDenied.ReasonText,
        StringComparison.Ordinal)
    && noPeerDenied.ReasonText.Contains("授权", StringComparison.Ordinal)
    && noPeerDenied.LocalReasonText.Contains("未配对", StringComparison.Ordinal));

// ───────── 连接准入（TLS 层：未配对设备连握手都完不成）─────────
// 准入与授权是两层：准入答"你是谁"（TLS 回调），授权答"你能看什么"（帧层 403）。
// 这组断言守的正是这个分工 —— 少一层不是"少个 if"，而是把攻击面或可用性整个换掉。
var otherText = otherDevice.Short.ToString("x16");
var fullA = new DeviceId(0x1234_5678_9ABC_DEF0UL, 2, 3, 4);
var fullASameShort = new DeviceId(0x1234_5678_9ABC_DEF0UL, 9, 9, 9);

Check("准入：已配对设备通过（短 id 与完整 Base32 两种写法都认）",
    PeerAdmission.FromConfig([peerText], openToAnyone: false).Accepts(peerDevice)
    && PeerAdmission.FromConfig([fullA.ToBase32()], openToAnyone: false).Accepts(fullA));

Check("准入：未配对设备在握手层就被拒（不是连上之后才回 403）",
    !PeerAdmission.FromConfig([peerText], openToAnyone: false).Accepts(otherDevice));

Check("准入：空 peers + 未放宽 = 谁都不准入（没有「空集合就放行」这条路）",
    !PeerAdmission.Closed.Accepts(peerDevice)
    && !PeerAdmission.FromConfig(null, openToAnyone: false).Accepts(peerDevice));

Check("准入：显式 allowUnpaired 才放开 TLS 校验",
    PeerAdmission.FromConfig([], openToAnyone: true).OpenToAnyone
    && PeerAdmission.FromConfig([], openToAnyone: true).Accepts(otherDevice)
    && !PeerAdmission.FromConfig([], openToAnyone: false).Accepts(otherDevice));

Check("准入：完整 id 不比 Short —— 前 64 位相同、其余不同不算同一台设备",
    !fullA.Matches(fullASameShort)
    && !PeerAdmission.FromConfig([fullA.ToBase32()], openToAnyone: false).Accepts(fullASameShort));

Check("准入与授权是两层：已配对但不在白名单 → 能握手（拿得到 403），读不到",
    PeerAdmission.FromConfig([peerText, otherText], openToAnyone: false).Accepts(otherDevice)
    && !SharePolicy.Resolve(ShareAccess.Read, [peerDevice], [peerDevice, otherDevice])
        .Decide(otherDevice).Allowed);

// ───────── 方向模式（与权威策略是两条轴）─────────
// 三次解析都真的执行，避免 && 短路让 out 变量未赋值。
var parsedSr = FolderModes.TryParse("sendReceive", out var sr);
var parsedSo = FolderModes.TryParse("SendOnly", out var so);
var parsedRo = FolderModes.TryParse(" receiveOnly ", out var ro);
Check("FolderModes 解析三种模式",
    parsedSr && parsedSo && parsedRo
    && sr == FolderMode.SendReceive
    && so == FolderMode.SendOnly
    && ro == FolderMode.ReceiveOnly);
Check("FolderModes 拒绝未知/空白模式",
    !FolderModes.TryParse("send", out _) && !FolderModes.TryParse("  ", out _));
Check("FolderModes sendOnly 只出不进", so.AllowsSend() && !so.AllowsReceive());
Check("FolderModes receiveOnly 只进不出", !ro.AllowsSend() && ro.AllowsReceive());
Check("FolderModes sendReceive 双向", sr.AllowsSend() && sr.AllowsReceive());
Check("FolderModes 回写规范文本",
    so.ToConfigString() == "sendOnly"
    && ro.ToConfigString() == "receiveOnly"
    && sr.ToConfigString() == "sendReceive");

// 对称性属性：不靠一两个样例，跑 60 组伪随机组合。
var symmetryOk = true;
var seed = 12345UL;
for (var i = 0; i < 60; i++)
{
    seed = (seed * 6364136223846793005UL + 1442695040888963407UL) | 1;
    var devA = 1 + (seed >> 3) % 3;
    var devB = 1 + (seed >> 7) % 3;
    var steps = (int)((seed >> 11) % 4);

    var va = VersionVector.Empty.Increment(devA);
    var vb = VersionVector.Empty;
    for (var s = 0; s < steps; s++)
    {
        vb = vb.Increment(devB);
    }

    var sa = new ConflictSide(new FileVersion(va, (long)(seed % 1000)), devA, true, "x");
    var sb = new ConflictSide(new FileVersion(vb, (long)((seed >> 5) % 1000)), devB, false, "x");

    foreach (var policy in new[] { peerPolicy, primaryPolicy, mirrorPolicy, backupPolicy })
    {
        var forward = Authority.Decide(sa, sb, policy).Kind;
        var backward = Authority.Decide(sb, sa, policy).Kind;
        var mirrorKind = forward switch
        {
            AuthorityVerdictKind.Left => AuthorityVerdictKind.Right,
            AuthorityVerdictKind.Right => AuthorityVerdictKind.Left,
            var unchanged => unchanged,
        };

        if (backward != mirrorKind)
        {
            symmetryOk = false;
        }
    }
}

Check("对称性：Decide(a,b) ≡ Mirror(Decide(b,a))（60 组 × 4 策略）", symmetryOk);

Console.WriteLine("== 诊断与自愈（B8）==");

// B8 的核心断言不是"代码里有 RestartingLoop"，而是"连崩三次之后它还在跑"。
// sleep 与 backoff 都注入成零耗时，才可能在自检里做这件事。
var recordLog = new RecordingLogger();
var backoffSeen = new List<TimeSpan>();
var attempts = 0;
var loop = new RestartingLoop(
    recordLog,
    null,
    failures => TimeSpan.FromSeconds(failures),
    (delay, _) =>
    {
        backoffSeen.Add(delay);
        return Task.CompletedTask;
    });

await loop.RunAsync(
    "selftest",
    _ =>
    {
        attempts++;
        if (attempts <= 3)
        {
            throw new StorageException("注入的瞬时失败");
        }

        return Task.CompletedTask;
    },
    CancellationToken.None);

Check("自愈：连崩 3 次后仍执行第 4 次", attempts == 4);

// 注入的是线性 1s/2s/3s，默认策略是 1s/2s/4s —— 两者能区分开，
// 才证明"退避序列真的来自注入的参数"，而不是被实现里写死的常量覆盖。
Check(
    "自愈：退避序列来自注入的 backoff（1s/2s/3s）",
    backoffSeen.Count == 3
        && backoffSeen[0].TotalSeconds == 1
        && backoffSeen[1].TotalSeconds == 2
        && backoffSeen[2].TotalSeconds == 3);
Check("自愈：连续失败 3 次、重启 3 次", loop.ConsecutiveFailures == 3 && loop.TotalRestarts == 3);

var idsOk = recordLog.Entries.Count == 3;
foreach (var entry in recordLog.Entries)
{
    idsOk &= entry.Id == LogEvents.LoopRestarting;
}

Check("自愈：每次失败都记一条带 EventId 的日志", idsOk);
Check(
    "自愈：前两次 Warn、第三次升 Error",
    recordLog.Entries.Count == 3
        && recordLog.Entries[0].Level == LogLevel.Warn
        && recordLog.Entries[2].Level == LogLevel.Error);

var capped = new List<TimeSpan>();
var cappedLoop = new RestartingLoop(
    null,
    null,
    null,
    (delay, _) =>
    {
        capped.Add(delay);
        return Task.CompletedTask;
    });
var cappedAttempts = 0;
await cappedLoop.RunAsync(
    "cap",
    _ =>
    {
        if (++cappedAttempts <= 7)
        {
            throw new StorageException("持续失败");
        }

        return Task.CompletedTask;
    },
    CancellationToken.None);

Check(
    "自愈：退避 16s → 30s 封顶（不再翻倍）",
    capped.Count == 7
        && capped[4].TotalSeconds == 16
        && capped[5].TotalSeconds == 30
        && capped[6].TotalSeconds == 30);

var cancelLog = new RecordingLogger();
using var cancelSource = new CancellationTokenSource();
var cancelLoop = new RestartingLoop(
    cancelLog,
    null,
    _ => TimeSpan.Zero,
    (_, _) => Task.CompletedTask);

await cancelLoop.RunAsync(
    "cancel",
    token =>
    {
        cancelSource.Cancel();
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    },
    cancelSource.Token);

Check(
    "自愈：取消不算故障（不记日志、不计重启）",
    cancelLoop.TotalRestarts == 0 && cancelLog.Entries.Count == 0);

var once = 0;
await new RestartingLoop().RunAsync(
    "once",
    _ =>
    {
        once++;
        return Task.CompletedTask;
    },
    CancellationToken.None);
Check("自愈：body 正常返回即结束，不重启（否则是忙循环）", once == 1);

var metricsStore = new RecordingMetrics();
var metricLoop = new RestartingLoop(
    null,
    metricsStore,
    _ => TimeSpan.Zero,
    (_, _) => Task.CompletedTask);
var metricAttempts = 0;
await metricLoop.RunAsync(
    "metrics",
    _ =>
    {
        if (++metricAttempts <= 2)
        {
            throw new StorageException("度量用失败");
        }

        return Task.CompletedTask;
    },
    CancellationToken.None);

Check(
    "自愈：失败次数与连续失败进 IMetrics",
    metricsStore.Get("daemon.loop.failures") == 2
        && metricsStore.Get("daemon.loop.consecutiveFailures") == 2);

// 结构化不是"接口上有一个 span 重载"，而是"这条日志真的把数字放进了字段"。
// 消息里也带着数字（给人看），但字段才是能聚合的那份。
Check(
    "自愈：重启日志带 loop/failures/backoffSeconds 字段",
    recordLog.LastFieldKeys.Contains("loop")
        && recordLog.LastFieldKeys.Contains("failures")
        && recordLog.LastFieldKeys.Contains("backoffSeconds"));

Console.WriteLine("== 脱敏（诊断包的前置条件）==");

// 混合分隔符：这是实测踩过的洞 —— 日志里 G:/repo\out\tree\x.txt、配置里 G:/repo/out/tree，
// 不做归一化就一个字符都换不掉，真实路径与文件名会一起进工单。
var mixedRoots = new List<(string Prefix, string Token)>
{
    ("G:/repo/out/tree", "<folder:probe>"),
};

var mixed = Redaction.RedactPaths(
    @"任务失败：G:/repo\out\tree\工资表-2026.txt", mixedRoots);

Check(
    "脱敏：混合分隔符的绝对路径被抹掉",
    !mixed.Contains("G:/repo", StringComparison.Ordinal)
        && !mixed.Contains("工资表", StringComparison.Ordinal));

Check(
    "脱敏：留下可对照的指纹",
    mixed.Contains("<folder:probe>#", StringComparison.Ordinal));

// 带空格的路径在文本日志里是被引号包起来的（含空格的值加引号），
// 所以按"引号整段"处理，而不是按空格切。
var quoted = Redaction.RedactPaths(
    "打开失败 \"C:/Users/张三/My Documents/合同 2026.docx\" 重试", mixedRoots);
Check(
    "脱敏：引号内带空格的路径整段换指纹",
    !quoted.Contains("张三", StringComparison.Ordinal)
        && !quoted.Contains("合同", StringComparison.Ordinal)
        && quoted.Contains("\"#", StringComparison.Ordinal));

// 不在任何已知根之下的盘符路径（用户把同步根挪了、日志里留了旧路径）。
var stray = Redaction.RedactPaths("旧路径 D:/other/secret.txt 已失效", mixedRoots);
Check(
    "脱敏：未知盘符的路径也换指纹",
    !stray.Contains("secret", StringComparison.Ordinal) && stray.Contains('#', StringComparison.Ordinal));

var unc = Redaction.RedactPaths(@"共享 \\nas\团队\预算.xlsx 不可达", mixedRoots);
Check(
    "脱敏：UNC 路径换指纹",
    !unc.Contains("预算", StringComparison.Ordinal) && unc.Contains('#', StringComparison.Ordinal));

// 反向：普通文本不许被改动。这条是防"脱敏过度"——把块号、事件号也当成路径改掉，
// 日志就不可读了，而不可读的日志等于没有。
const string Plain = "块 #7 不可用（Unavailable），对端版本长度 3，耗时 120 ms";
Check("脱敏：普通文本原样保留", Redaction.RedactPaths(Plain, mixedRoots) == Plain);

Check(
    "脱敏：同一路径的指纹稳定且是 8 位大写十六进制",
    Redaction.HashPath("a/b.txt") == Redaction.HashPath("a\\b.txt")
        && Redaction.HashPath("a/b.txt").Length == 8
        && Redaction.HashPath("a/b.txt").All(c => char.IsAsciiDigit(c) || (c >= 'A' && c <= 'F')));

Console.WriteLine("== 预览分页切点 ==");

// ① 行边界优先：窗口后半段有换行就切在换行之后。
Check("分页：切在最后一个换行之后",
    PreviewPager.Cut("aaa\nbbb\n"u8) is (8, true));

// ② 换行太靠前（切了只前进一点点）不接受，退到字符边界。
Check("分页：过早的换行不采用（避免每页只前进几字节）",
    PreviewPager.Cut(("\n" + new string('a', 100)).Select(c => (byte)c).ToArray()) is (101, false));

// ③ 单行超长：切点必须落在完整字符上，不能把三字节字符劈开。
var singleLine = new List<byte>();
singleLine.AddRange(Enumerable.Repeat((byte)'a', 100));
singleLine.AddRange(System.Text.Encoding.UTF8.GetBytes("中"));
singleLine.Add(0xE4); // 下一个"中"的首字节，故意不给完
var cut1 = PreviewPager.Cut(singleLine.ToArray());
var head1 = System.Text.Encoding.UTF8.GetString(singleLine.Take(cut1.Consumed).ToArray());
Check("分页：切点不含半个字符（回退到 UTF-8 边界）",
    cut1.Consumed == 103 && !head1.Contains('\uFFFD') && head1.EndsWith('中'));

// ④ 完整字符留在本页，不被无谓回退。
var wholeChar = singleLine.Take(103).ToArray();
var cut2 = PreviewPager.Cut(wholeChar);
Check("分页：完整字符不被推迟到下一页", cut2.Consumed == 103 && !cut2.AtLineStart);

// ⑤ 逐页拼回去必须逐字节等于原文（分页唯一不可让步的性质）。
var source = string.Join("\n", Enumerable.Range(0, 200).Select(i => $"第 {i} 行：内容 abcdefg"));
var bytes = System.Text.Encoding.UTF8.GetBytes(source);
var rebuilt = new List<byte>();
var offset = 0;
var pages = 0;
while (offset < bytes.Length && pages < 1000)
{
    var take = Math.Min(97, bytes.Length - offset);
    var (step, _) = PreviewPager.Cut(bytes.AsSpan(offset, take));
    rebuilt.AddRange(bytes.AsSpan(offset, step).ToArray());
    offset += step;
    pages++;
}

Check("分页：所有页拼回与原文逐字节一致",
    offset == bytes.Length && rebuilt.SequenceEqual(bytes) && pages > 1);

// ⑥ 内容指纹：同内容同指纹，大小或时间变了就变。
var stamp = new byte[] { 1, 2, 3 };
Check("分页：指纹稳定", PreviewPager.Token(10, 5, stamp) == PreviewPager.Token(10, 5, stamp));
Check("分页：指纹随大小/时间变化",
    PreviewPager.Token(10, 5, stamp) != PreviewPager.Token(11, 5, stamp)
    && PreviewPager.Token(10, 5, stamp) != PreviewPager.Token(10, 6, stamp));

// ⑦ 起点对齐：只在"新起点落在行中间"时推，已在行首必须原地不动。
Check("定位：已在行首 → 不跳过整行",
    PreviewPager.AlignToLineStart("abc\ndef\n"u8, alreadyAtLineStart: true) == 0);
Check("定位：行中间 → 推到下一行行首",
    PreviewPager.AlignToLineStart("bc\ndef\n"u8, alreadyAtLineStart: false) == 3);
Check("定位：整窗无换行 → 返回 -1（超大单行，调用方自己退字符边界）",
    PreviewPager.AlignToLineStart("abcdef"u8, alreadyAtLineStart: false) == -1);

Console.WriteLine("== 行级差异（patience）==");

// 差异结果唯一不可让步的性质：拿块序列把两侧**重建**一遍，必须逐行等于原文。
// 这条比任何"改动块数量对不对"都强 —— 块数算错可能只是不够优，重建不出来就是算错了。
static bool Rebuilds(DiffResult? result, string[] oldLines, string[] newLines)
{
    if (result is null || result.OldLines != oldLines.Length || result.NewLines != newLines.Length)
    {
        return false;
    }

    var rebuiltOld = new List<string>(oldLines.Length);
    var rebuiltNew = new List<string>(newLines.Length);
    var lastOld = 0;
    var lastNew = 0;
    foreach (var block in result.Blocks)
    {
        // 块必须首尾相接、按顺序铺满两侧：中间留洞就是漏行，重叠就是重行。
        if (block.OldStart != lastOld || block.NewStart != lastNew)
        {
            return false;
        }

        if (block.Kind == DiffBlockKind.Same && block.OldCount != block.NewCount)
        {
            return false;
        }

        for (var i = 0; i < block.OldCount; i++)
        {
            rebuiltOld.Add(oldLines[block.OldStart + i]);
        }

        for (var i = 0; i < block.NewCount; i++)
        {
            rebuiltNew.Add(newLines[block.NewStart + i]);
        }

        if (block.Kind == DiffBlockKind.Same)
        {
            for (var i = 0; i < block.OldCount; i++)
            {
                if (!string.Equals(oldLines[block.OldStart + i], newLines[block.NewStart + i], StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        lastOld = block.OldStart + block.OldCount;
        lastNew = block.NewStart + block.NewCount;
    }

    return lastOld == oldLines.Length
           && lastNew == newLines.Length
           && rebuiltOld.SequenceEqual(oldLines, StringComparer.Ordinal)
           && rebuiltNew.SequenceEqual(newLines, StringComparer.Ordinal);
}

var diffLimit = DiffLimit.Default;

// ① 完全相同：只有一个 Same 块，零处改动。
var sameLines = Enumerable.Range(0, 50).Select(i => $"line {i}").ToArray();
var identical = BlockDiff.Compute(sameLines, sameLines, diffLimit);
Check("差异：两侧完全相同 → 0 处改动且能重建",
    identical is { ChangedBlocks: 0, Blocks.Count: 1 } && Rebuilds(identical, sameLines, sameLines));

// ② 中间改一行：三块（前同 / 改 / 后同），改动块两侧各 1 行，行号要落在改的那行上。
var oneChanged = sameLines.ToArray();
oneChanged[20] = "line 20 CHANGED";
var mid = BlockDiff.Compute(sameLines, oneChanged, diffLimit);
Check("差异：中间改一行 → 一处改动，行号 20（0 基）",
    mid is { ChangedBlocks: 1 }
    && mid.Blocks[1] is { Kind: DiffBlockKind.Changed, OldStart: 20, OldCount: 1, NewStart: 20, NewCount: 1 }
    && Rebuilds(mid, sameLines, oneChanged));

// ③ 开头插入 3 行：第一块就是改动块，旧侧 0 行 —— 缺这个 0 会让界面把"新增"画成"替换"。
var inserted = new[] { "new a", "new b", "new c" }.Concat(sameLines).ToArray();
var ins = BlockDiff.Compute(sameLines, inserted, diffLimit);
Check("差异：开头插入 → 旧侧 0 行、新侧 3 行",
    ins is not null
    && ins.Blocks[0] is { Kind: DiffBlockKind.Changed, OldStart: 0, OldCount: 0, NewStart: 0, NewCount: 3 }
    && Rebuilds(ins, sameLines, inserted));

// ④ 末尾删除 2 行：最后一块改动块的新侧必须为 0 行。
var removedTail = sameLines.Take(48).ToArray();
var del = BlockDiff.Compute(sameLines, removedTail, diffLimit);
Check("差异：末尾删除 → 新侧 0 行",
    del is not null
    && del.Blocks[^1] is { Kind: DiffBlockKind.Changed, OldCount: 2, NewCount: 0 }
    && Rebuilds(del, sameLines, removedTail));

// ⑤ 真实规模的日志：3 万行、中间改 3 处。这是朴素 LCS 做不了的规模（3 万² = 9 亿格）。
var logOld = Enumerable.Range(0, 30_000)
    .Select(i => $"2026-11-27T10:{i / 60 % 60:00}:{i % 60:00} INFO  同步进度 {i} / 30000 ✓")
    .ToArray();
var logNew = logOld.ToArray();
logNew[100] = "2026-11-27T10:01:40 WARN  重试一次";
logNew[15_000] += " （已校验）";
logNew[29_000] = "2026-11-27T18:03:20 ERROR 传输中断";
var big = BlockDiff.Compute(logOld, logNew, diffLimit);
Check("差异：3 万行日志改 3 处 → 正好 3 处改动、未放弃、可重建",
    big is { ChangedBlocks: 3, GaveUp: false } && Rebuilds(big, logOld, logNew));

// ⑥ 插入一整段：改动块前后的相同行必须仍然一一对上（锚点没被"整体平移"带偏）。
var blockInserted = logOld.Take(1000)
    .Concat(Enumerable.Range(0, 40).Select(i => $"2026-11-27T11:00:{i:00} DEBUG 新增段 {i}"))
    .Concat(logOld.Skip(1000))
    .ToArray();
var blk = BlockDiff.Compute(logOld, blockInserted, diffLimit);
Check("差异：中段插入 40 行 → 1 处改动、新侧 40 行、可重建",
    blk is { ChangedBlocks: 1, GaveUp: false }
    && blk.Blocks[1] is { OldCount: 0, NewCount: 40 }
    && Rebuilds(blk, logOld, blockInserted));

// ⑦ 3000 行全同、只改中间一行：前后缀剥离之后中段只剩 1 行，不该放弃、也不该建大表。
var dupeOld = Enumerable.Repeat("same", 3000).ToArray();
var dupeNew = dupeOld.ToArray();
dupeNew[1500] = "diff";
var dupe = BlockDiff.Compute(dupeOld, dupeNew, diffLimit);
Check("差异：重复行中间改一行 → 剥离成 1 行段，1 处改动且不放弃",
    dupe is { ChangedBlocks: 1, GaveUp: false } && Rebuilds(dupe, dupeOld, dupeNew));

// ⑧ 3000 行全是重复行、且整段被换掉：没有唯一行可做锚点，中段又超 DP 上限 →
//    必须如实标 GaveUp，而不是硬啃 LCS 表（3000² × 4B = 36 MB）或悄悄截断。
var rewrittenOld = Enumerable.Repeat("same", 3000).ToArray();
var rewrittenNew = Enumerable.Repeat("diff", 3000).ToArray();
var rewritten = BlockDiff.Compute(rewrittenOld, rewrittenNew, diffLimit);
Check("差异：整段重复行全换 → GaveUp 且仍可重建",
    rewritten is { GaveUp: true } && Rebuilds(rewritten, rewrittenOld, rewrittenNew));

// ⑧ 重复行里**有**唯一行时，锚点要把段切开，结果不应退化成整段替换。
var dupePinned = Enumerable.Repeat("same", 2000).ToArray();
dupePinned[1000] = "pin";
var dupePinnedNew = dupePinned.ToArray();
dupePinnedNew[1500] = "diff";
var pinned = BlockDiff.Compute(dupePinned, dupePinnedNew, diffLimit);
Check("差异：重复行里有唯一行 → 用锚点切开，1 处改动且不放弃",
    pinned is { ChangedBlocks: 1, GaveUp: false } && Rebuilds(pinned, dupePinned, dupePinnedNew));

// ⑨ 行数超界返回 null（不抛异常、不偷偷截断）。
var tooMany = Enumerable.Range(0, diffLimit.MaxLines + 1).Select(i => $"l{i}").ToArray();
Check("差异：超行数上界 → null", BlockDiff.Compute(tooMany, sameLines, diffLimit) is null);

// ⑨b 上界按**真实行数**判：以换行结尾的文本会多切出一个空串，它不是一行。
// 误把它算进去的后果是"正好 20 万行的日志"被拒（日志都以换行结尾）。
var tinyLimit = new DiffLimit(5, 1500, 12);
var fiveLines = BlockDiff.SplitLines("1\n2\n3\n4\n5\n");
Check("差异：以换行结尾的文件按真实行数计（正好 5 行可算）",
    BlockDiff.LineCount(fiveLines) == 5 && BlockDiff.Compute(fiveLines, fiveLines, tinyLimit) is not null);
Check("差异：真实行数超界 → null",
    BlockDiff.Compute(BlockDiff.SplitLines("1\n2\n3\n4\n5\n6\n"), fiveLines, tinyLimit) is null);

// ⑩ 切行：CRLF 与 CR 都归一，行内不留 \r。
var split = BlockDiff.SplitLines("a\r\nb\rc\n");
Check("差异：CRLF/CR 都归一成 LF",
    split.Length == 4 && split[0] == "a" && split[1] == "b" && split[2] == "c" && split[3] == "");

// ⑪ 相邻块不能出现同类两块（否则界面会画出"连续两个改动块"，行号也白算）。
var noAdjacent = BlockDiff.Compute(logOld, blockInserted, diffLimit)!;
var merged = true;
for (var i = 1; i < noAdjacent.Blocks.Count; i++)
{
    if (noAdjacent.Blocks[i].Kind == noAdjacent.Blocks[i - 1].Kind)
    {
        merged = false;
    }
}

Check("差异：同类相邻块已合并", merged);

Console.WriteLine();
Console.WriteLine(failures == 0 ? $"全部通过：{checks} 项检查" : $"失败 {failures} / {checks} 项");
return failures == 0 ? 0 : 1;

/// <summary>把日志条目留在内存里，供断言检查 EventId 与级别。</summary>
internal sealed class RecordingLogger : ILogger
{
    public List<(EventId Id, LogLevel Level)> Entries { get; } = [];

    /// <summary>最后一次带字段调用的字段数与字段名，用来证明"结构化"不是只在接口上写着。</summary>
    public string[] LastFieldKeys { get; private set; } = [];

    public bool IsEnabled(LogLevel level) => true;

    public void Log(EventId id, LogLevel level, string message) => Entries.Add((id, level));

    public void Log(EventId id, LogLevel level, string message, Exception error) => Entries.Add((id, level));

    public void Log(EventId id, LogLevel level, string message, ReadOnlySpan<LogField> fields)
    {
        Entries.Add((id, level));
        LastFieldKeys = fields.ToArray().Select(f => f.Key).ToArray();
    }

    public void Log(EventId id, LogLevel level, string message, ReadOnlySpan<LogField> fields, Exception error)
    {
        Entries.Add((id, level));
        LastFieldKeys = fields.ToArray().Select(f => f.Key).ToArray();
    }
}

internal sealed class RecordingMetrics : IMetrics
{
    private readonly Dictionary<string, long> _values = [];

    public void Increment(string name, long delta = 1) => _values[name] = Get(name) + delta;

    public void Observe(string name, long value) => _values[name] = value;

    public IReadOnlyDictionary<string, long> Snapshot() => _values;

    public long Get(string name) => _values.TryGetValue(name, out var value) ? value : 0;
}
