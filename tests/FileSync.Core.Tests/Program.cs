using FileSync.Core;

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
Check("超过 256 MiB → 版本 4", CdcParams.ForFileSize((256L << 20) + 1).Version == 4);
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

Console.WriteLine();
Console.WriteLine(failures == 0 ? $"全部通过：{checks} 项检查" : $"失败 {failures} / {checks} 项");
return failures == 0 ? 0 : 1;
