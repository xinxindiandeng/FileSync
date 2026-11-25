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
