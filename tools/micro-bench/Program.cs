// 单项微基准：把"1 GiB 传输的 CPU 花在哪"拆成可以复跑的几条。
//
// 它不是门禁，也不进 run-all —— 与 tools/bench-transfer.sh 同一条纪律：
// **基准只用来判断"该优化哪一段"，不用来当红绿卡口。**
//
// 用法：dotnet run --project tools/micro-bench/MicroBench.csproj -c Release [块大小字节]
// 默认块 1 MiB、总量 64 MiB。判读要点：
//   * SHA-256 与 CRC 是"每字节"成本，随总量线性增长；
//   * 管道段大小影响的是**分配量**（4 KiB → 64 MiB 负载 65 MB 垃圾），不是单次拷贝速度；
//   * `FlushToDisk` 与"写进页缓存"相差近 40 倍 —— 端到端吞吐的分母常常是它。
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using FileSync.Core;
using FileSync.Engine;
using Google.Protobuf;

const int MiB = 1 << 20;

var blockSize = args.Length > 0 ? int.Parse(args[0]) : MiB;
var total = 64 * MiB;
var data = new byte[total];
new Random(20261126).NextBytes(data);

var results = new List<(string Name, double Ms, string Note)>();
var sink = new byte[64];

void Measure(string name, Action body, int repetitions = 3)
{
    body(); // 预热：JIT 分层 + 页缓存
    var best = double.MaxValue;
    var allocBefore = GC.GetTotalAllocatedBytes(precise: false);
    for (var i = 0; i < repetitions; i++)
    {
        var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        body();
        var used = (Process.GetCurrentProcess().TotalProcessorTime - cpuBefore).TotalMilliseconds;
        if (used < best)
        {
            best = used;
        }
    }

    var alloc = (GC.GetTotalAllocatedBytes(precise: false) - allocBefore) / repetitions;
    results.Add((name, best, $"{alloc / 1024.0:F0} KiB/次分配"));
}

// 分块迭代器：所有"每块"用例共用，保证块边界一致。
IEnumerable<(int Offset, int Length)> Blocks()
{
    for (var offset = 0; offset < total; offset += blockSize)
    {
        yield return (offset, Math.Min(blockSize, total - offset));
    }
}

var crcTable = BuildCrcTable();

Console.WriteLine($"总量 {total / MiB} MiB，块 {blockSize / 1024} KiB，取 3 次最好值（CPU 时间）");
Console.WriteLine();

Measure("SHA-256 整块（BCL，一次调用）", () =>
{
    SHA256.HashData(data);
});

Measure("SHA-256 逐块（IncrementalHash 每块新建）", () =>
{
    foreach (var (offset, length) in Blocks())
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(data.AsSpan(offset, length));
        hash.GetHashAndReset(sink);
    }
});

Measure("BlockHasher.Compute（每块新建）", () =>
{
    foreach (var (offset, length) in Blocks())
    {
        BlockHasher.Compute(data.AsSpan(offset, length));
    }
});

Measure("CRC32C 查表（旧实现）", () =>
{
    var crc = 0xFFFFFFFFu;
    foreach (var b in data.AsSpan())
    {
        crc = crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
    }

    sink[0] = (byte)crc;
});

Measure("memcpy（ArrayPool 租还）", () =>
{
    var dst = ArrayPool<byte>.Shared.Rent(total);
    data.AsSpan().CopyTo(dst);
    ArrayPool<byte>.Shared.Return(dst);
});

Measure("ByteString.CopyFrom（每块）", () =>
{
    foreach (var (offset, length) in Blocks())
    {
        var bytes = ByteString.CopyFrom(data.AsSpan(offset, length));
        sink[0] = (byte)bytes.Length;
    }
});

Measure("protobuf 序列化（每块，含上面的复制）", () =>
{
    foreach (var (offset, length) in Blocks())
    {
        var message = new FileSync.Protocol.Wire.BlockData
        {
            Id = 1,
            Size = (uint)length,
            Data = ByteString.CopyFrom(data.AsSpan(offset, length)),
        };
        sink[0] = (byte)message.ToByteArray().Length;
    }
});

Measure("AES-GCM（近似 TLS 加密开销）", () =>
{
    using var aes = new AesGcm(new byte[32], 16);
    var dst = new byte[total];
    var tag = new byte[16];
    aes.Encrypt(new byte[12], data.AsSpan(0, total - 64), dst.AsSpan(0, total - 64), tag);
});

foreach (var (label, segment) in new[] { ("4 KiB", 4 << 10), ("128 KiB", 128 << 10) })
{
    var caption = $"Pipe 写入+读出（{label} 段）";
    Measure(caption, () =>
    {
        var pipe = new System.IO.Pipelines.Pipe(new System.IO.Pipelines.PipeOptions(
            pauseWriterThreshold: 0,
            resumeWriterThreshold: 0,
            minimumSegmentSize: segment,
            useSynchronizationContext: false));
        for (var offset = 0; offset < total; offset += segment)
        {
            pipe.Writer.Write(data.AsSpan(offset, Math.Min(segment, total - offset)));
            pipe.Writer.FlushAsync().AsTask().GetAwaiter().GetResult();
        }

        pipe.Writer.Complete();
        long read = 0;
        while (read < total)
        {
            var result = pipe.Reader.ReadAsync().AsTask().GetAwaiter().GetResult();
            read += result.Buffer.Length;
            pipe.Reader.AdvanceTo(result.Buffer.End);
        }

        pipe.Reader.Complete();
    }, repetitions: 1);
}

foreach (var (name, ms, note) in results)
{
    Console.WriteLine($"  {name,-34} {ms,8:F1} ms   {note}");
}

// ── 两条与"页缓存 vs 磁盘"直接相关的账，用来判断端到端吞吐的分母是谁 ──
Console.WriteLine();
var probeDir = Path.Combine(Path.GetTempPath(), "fsync-micro-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(probeDir);
try
{
    var probePath = Path.Combine(probeDir, "probe.bin");
    using (var handle = File.OpenHandle(probePath, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.Asynchronous))
    {
        RandomAccess.SetLength(handle, 256L * MiB);
        var buffer = new byte[MiB];
        var clock = Stopwatch.StartNew();
        for (long offset = 0; offset < 256L * MiB; offset += MiB)
        {
            RandomAccess.WriteAsync(handle, buffer.AsMemory(), offset).AsTask().GetAwaiter().GetResult();
        }

        var writeMs = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        RandomAccess.FlushToDisk(handle);
        var flushMs = clock.Elapsed.TotalMilliseconds;

        Console.WriteLine($"  写 256 MiB 进页缓存                {writeMs,8:F0} ms   {256.0 / (writeMs / 1000),6:F0} MiB/s");
        Console.WriteLine($"  紧接着 FlushToDisk                 {flushMs,8:F0} ms   {256.0 / (flushMs / 1000),6:F0} MiB/s");
    }
}
finally
{
    Directory.Delete(probeDir, recursive: true);
}


// ── P2-9：ArrayPool<byte>.Shared 到底池化到多大 ─────────────────────────
// 审计算是"1 MiB 桶上限，更大的每次 new"。若成立，块（1–4 MiB）的每一次 Rent
// 都是一次 LOH 分配 —— 但那与被测得的 136 MB/GiB 对不上。
// 判据不看文档，看**第二轮 Rent 的分配字节数**：复用 ≈ 0，不复用 ≈ 32 × size。
Console.WriteLine();
Console.WriteLine("== 池化上限（P2-9）==");
foreach (var (size, count) in new[] { (512 << 10, 32), (1 << 20, 32), (2 << 20, 32), (4 << 20, 32), (4 << 20, 64) })
{
    var keep = new List<byte[]>();
    for (var i = 0; i < count; i++)
    {
        keep.Add(ArrayPool<byte>.Shared.Rent(size));
    }

    foreach (var b in keep)
    {
        ArrayPool<byte>.Shared.Return(b);
    }

    keep.Clear();

    var before = GC.GetTotalAllocatedBytes(precise: true);
    for (var i = 0; i < count; i++)
    {
        keep.Add(ArrayPool<byte>.Shared.Rent(size));
    }

    foreach (var b in keep)
    {
        ArrayPool<byte>.Shared.Return(b);
    }

    var alloc = GC.GetTotalAllocatedBytes(precise: true) - before;
    Console.WriteLine(
        $"  {size >> 10,5} KiB x{count} 次重新 Rent：新分配 {alloc / 1024.0,9:F0} KiB   " +
        (alloc < (long)size * 4 ? "复用" : "每次都 new"));
}

// ── P2-3 / P2-4：计划阶段基准（20 万文件）──────────────────────────────
// 审计怀疑两处：P2-3 计划阶段三次遍历 + 每次 ToTransferItem 都整份 new int[]；
// P2-4 Partial 每文件 new HashSet / List / ToArray。
// 判读：`Select ≈ CalculateAll + 字典 + 遍历 + ToTransferItem`，两者之差就是 P2-3 的上限；
// 全 Partial 场景的"分配/次"就是 P2-4 的收益上限。**先量，再决定值不值得改。**
Console.WriteLine();

const int PlanFiles = 200_000;
const int PlanBlocks = 4;

Console.WriteLine($"== 计划阶段（{PlanFiles} 文件，每文件 {PlanBlocks} 块）==");

void MeasureScene(string scene, double partialRatio)
{
    var (remoteScene, localScene) = BuildPlanScene(partialRatio);
    var entries = new FileEntry[remoteScene.Length];
    for (var i = 0; i < entries.Length; i++)
    {
        entries[i] = remoteScene[i].Entry;
    }

    // 两个都量：只量 Select 无法区分"需求计算贵"还是"组装传输项贵"。
    Measure($"CalculateAll（{scene}）", () => NeedCalculator.CalculateAll(localScene, entries));
    Measure($"Select（{scene}）", () => TransferPlanner.Select(remoteScene, localScene));

    // 一个场景 40 万个 BlockHash[] 加上 KnownBlocks，三个场景同时驻留会多占几百 MB；
    // 量完就回收，保证下一场景测到的是它自己的内存行为。
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
}

var planStart = results.Count;
MeasureScene("全部相同", 0.0);
MeasureScene("30% 部分缺块", 0.3);
MeasureScene("全部部分缺块", 1.0);
MeasureScene("全部新增", -1);

// 上面那张传输表早就打完了，这里只补计划阶段新增的几行。
foreach (var (name, ms, note) in results.Skip(planStart))
{
    Console.WriteLine($"  {name,-32} {ms,8:F1} ms   {note}");
}

Console.WriteLine();
Console.WriteLine("判读：Select - CalculateAll 的差值 = P2-3 可优化上限；");
Console.WriteLine("      全 Partial 的分配/次 ≈ 每文件 int[] + HashSet + List 的成本 = P2-4 收益上限。");

(RemoteFile[] Remote, LocalIndexView Local) BuildPlanScene(double partialRatio)
{
    // 负数表示"本地一条都没有"（首次同步：全部 All）。
    var noLocal = partialRatio < 0;
    var partialCount = noLocal ? 0 : (int)(PlanFiles * partialRatio);
    var remote = new RemoteFile[PlanFiles];
    var localEntries = new Dictionary<string, LocalEntry>(PlanFiles, StringComparer.Ordinal);
    var known = new HashSet<BlockHash>(PlanFiles * PlanBlocks);
    var v1 = VersionVector.Empty.Increment(1);
    var v2 = v1.Increment(2);

    for (var i = 0; i < PlanFiles; i++)
    {
        var path = $"dir{i / 1000:D3}/file{i:D6}.bin";
        var hashes = new BlockHash[PlanBlocks];
        var refs = new BlockRef[PlanBlocks];
        for (var b = 0; b < PlanBlocks; b++)
        {
            // 每个文件的块都不同：共享同一组 hash 会让 KnownBlocks 只命中一次，
            // Partial 收窄退化成"缺 0 块"，量不到 P2-4 的真实路径。
            hashes[b] = new BlockHash((ulong)i, (ulong)b, 0x9E3779B97F4A7C15UL, 0);
            refs[b] = new BlockRef(b * 4096L, 4096, hashes[b]);
        }

        if (i < partialCount)
        {
            // 本地较旧且只有前两块：文件级 Partial，全库块集合再收窄为"缺后两块"。
            var mine = hashes.AsSpan(0, PlanBlocks / 2).ToArray();
            localEntries[path] = new LocalEntry(new FileVersion(v1, i), false, false, mine);
            known.UnionWith(mine);
            remote[i] = new RemoteFile(
                new FileEntry(path, new FileVersion(v2, i), false, false, hashes), i, refs);
        }
        else
        {
            if (!noLocal)
            {
                localEntries[path] = new LocalEntry(new FileVersion(v1, i), false, false, hashes);
                known.UnionWith(hashes);
            }

            remote[i] = new RemoteFile(
                new FileEntry(path, new FileVersion(v1, i), false, false, hashes), i, refs);
        }
    }

    return (remote, new LocalIndexView(localEntries, known));
}

static uint[] BuildCrcTable()
{
    var table = new uint[256];
    for (uint i = 0; i < table.Length; i++)
    {
        var crc = i;
        for (var bit = 0; bit < 8; bit++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x82F63B78u : crc >> 1;
        }

        table[i] = crc;
    }

    return table;
}
