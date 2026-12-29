using System.Diagnostics;
using System.IO.Pipelines;
using FileSync.Core;
using FileSync.Protocol;
using FileSync.Transport;

namespace FileSync.FullChain.Tests;

/// <summary>
/// 并发 / 线程调度 / 性能 / GC / 延迟：
/// 断言都是**宽松上界**（挡数量级退化与泄漏），同时把实测值打成 METRIC 供审计对比。
/// </summary>
internal static class ConcurrencyAndPerfChecks
{
    public static async Task RunAsync()
    {
        await CreditWindowStressAsync();
        await RateLimitAsync();
        await FrameThroughputAsync();
        await PipelineLatencyAndGcAsync();
    }

    // ───────────────────────── 1. CreditWindow 并发与取消 ─────────────────────────

    private static async Task CreditWindowStressAsync()
    {
        Suite.Section("并发·CreditWindow 多线程 acquire/release 与取消");

        using var window = new CreditWindow(3);

        // 填满 → 超时返回 false → 取消抛 OCE 且不计在途 → 释放归零
        var all = true;
        for (var i = 0; i < 3; i++)
        {
            all &= await window.AcquireAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        }

        Suite.Check("信用窗口：可取满全部 3 个信用", all && window.InFlight == 3);

        var timedOut = await window.AcquireAsync(TimeSpan.FromMilliseconds(40), CancellationToken.None);
        Suite.Check("信用窗口：已满时 acquire 超时返回 false，不改变在途数", !timedOut && window.InFlight == 3);

        using (var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(60)))
        {
            var wasCanceled = false;
            try
            {
                await window.AcquireAsync(TimeSpan.FromSeconds(5), cancelCts.Token);
            }
            catch (OperationCanceledException)
            {
                wasCanceled = true;
            }

            Suite.Check("信用窗口：等待中被取消 → OperationCanceledException，在途数不变", wasCanceled && window.InFlight == 3);
        }

        for (var i = 0; i < 3; i++)
        {
            window.Release();
        }

        Suite.Check("信用窗口：释放后 InFlight == 0", window.InFlight == 0);

        // 多线程压力：在途峰值不得超过容量，结束后归零
        var active = 0;
        var maxActive = 0;
        var failures = 0;
        var gate = new object();

        var workers = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                var acquired = await window.AcquireAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                if (!acquired)
                {
                    Interlocked.Increment(ref failures);
                    continue;
                }

                lock (gate)
                {
                    active++;
                    if (active > maxActive)
                    {
                        maxActive = active;
                    }
                }

                await Task.Yield();
                await Task.Yield();
                await Task.Yield();

                lock (gate)
                {
                    active--;
                }

                window.Release();
            }
        })).ToArray();

        var stressDone = true;
        try
        {
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException)
        {
            stressDone = false;
        }

        Suite.Check("信用窗口并发：6 线程 × 20 轮全部成功（无 OCE/无超时）", stressDone && failures == 0, $"failures={failures}");
        Suite.Check("信用窗口并发：在途峰值不超过容量 3", maxActive <= 3, $"maxActive={maxActive}");
        Suite.Check("信用窗口并发：结束后无信用泄漏（InFlight == 0）", window.InFlight == 0, $"inflight={window.InFlight}");
    }

    // ───────────────────────── 2. TokenBucket 限速（真实时钟）─────────────────────────

    private static async Task RateLimitAsync()
    {
        Suite.Section("并发·令牌桶限速（真实时钟）");

        var bucket = new TokenBucket(1 << 20);
        Suite.Check("令牌桶：默认容量 = max(rate, 1 MiB)", bucket.Capacity == TokenBucket.MinCapacity);

        var drained = bucket.TryConsume(1 << 20);
        // 取满之后桶按速率继续回填：从构造到扣减只要隔几毫秒就会补上几百字节（实测 67–127 B）。
        // 所以断言只锁"没有凭空多给"：残余 < 64 KiB（约 64 ms 的回填量），不是 == 0。
        Suite.Check("令牌桶：初始可一次取满容量（残余 < 64 KiB 回填量）",
            drained && bucket.Tokens < 64 * 1024, $"tokens={bucket.Tokens:F1}");

        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await bucket.WaitAsync(256 << 10, cts.Token); // 256 KiB @ 1 MiB/s ≈ 250 ms
        sw.Stop();

        Suite.Check("令牌桶：额度耗尽后 WaitAsync 按速率等待（150 ms–5 s）", sw.ElapsedMilliseconds >= 150 && sw.ElapsedMilliseconds < 5000, $"ms={sw.ElapsedMilliseconds}");
        Suite.Check("令牌桶：等待完成后总扣减正确（余额 ≤ 半容量，没有凭空多发）", bucket.Tokens < (1 << 19), $"tokens={bucket.Tokens:F0}");
        Suite.Metric("ratelimit_wait_ms", $"{sw.ElapsedMilliseconds}");
    }

    // ───────────────────────── 3. 帧编解码吞吐与分配 ─────────────────────────

    private static async Task FrameThroughputAsync()
    {
        Suite.Section("性能·帧编解码吞吐与分配");

        const int frames = 1000;
        const int payloadSize = 4096;
        var payload = TestLink.RandomBytes(payloadSize, 9001);

        var pipe = new Pipe(new PipeOptions(
            pauseWriterThreshold: 32 * 1024 * 1024,
            resumeWriterThreshold: 16 * 1024 * 1024));
        var writer = new FrameWriter();
        var reader = new FrameReader();

        using var owner = new BufferOwner(FrameReader.MaxFrameBytes);
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var gen2Before = GC.CollectionCount(2);
        var sw = Stopwatch.StartNew();

        var writeTask = Task.Run(async () =>
        {
            for (var i = 0; i < frames; i++)
            {
                await writer.WriteAsync(pipe.Writer, FrameType.Ping, payload, FrameFlags.None, CancellationToken.None);
            }

            pipe.Writer.Complete();
        });

        var ok = 0;
        var totalBytes = 0L;
        for (var i = 0; i < frames; i++)
        {
            var result = await reader.ReadAsync(pipe.Reader, owner, CancellationToken.None);
            if (result == FrameReadResult.Ok && reader.LastHeader.Length == payloadSize)
            {
                ok++;
                totalBytes += reader.LastHeader.Length;
            }
        }

        await writeTask;
        sw.Stop();

        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        var gen2 = GC.CollectionCount(2) - gen2Before;
        var mbPerSec = totalBytes / (1024.0 * 1024.0) / Math.Max(0.001, sw.Elapsed.TotalSeconds);

        Suite.Metric("frame_frames", $"{frames}");
        Suite.Metric("frame_total_ms", $"{sw.Elapsed.TotalMilliseconds:F1}");
        Suite.Metric("frame_mb_per_sec", $"{mbPerSec:F1}");
        Suite.Metric("frame_alloc_bytes", $"{allocated}");
        Suite.Metric("frame_alloc_bytes_per_frame", $"{allocated / frames}");
        Suite.Metric("frame_gen2_delta", $"{gen2}");

        Suite.Check($"帧编解码 {frames} × {payloadSize} B：全部 Ok", ok == frames, $"ok={ok}/{frames}");
        Suite.Check("帧吞吐 > 1 MB/s（宽松下界）", mbPerSec > 1.0, $"{mbPerSec:F1} MB/s");
        Suite.Check("帧编解码分配：每帧 ≤ 8 KiB", allocated / frames <= 8 * 1024, $"perFrame={allocated / frames} B");
        Suite.Check("帧编解码 GC：Gen2 增量 ≤ 3", gen2 <= 3, $"gen2={gen2}");
    }

    // ───────────────────────── 4. 块流水线延迟分布 / 吞吐 / GC 延迟 ─────────────────────────

    private static async Task PipelineLatencyAndGcAsync()
    {
        Suite.Section("性能·块流水线延迟分布、吞吐与 GC 暂停");

        const int requests = 120;
        var blocks = Enumerable.Range(0, requests).Select(i => TestLink.RandomBytes(1024 + (i % 7) * 37, 8000 + i)).ToArray();
        var hashes = blocks.Select(b => BlockHasher.Compute(b)).ToArray();

        var link = await TestLink.OpenBlockLinkAsync(async (conn, request, ct) =>
        {
            await TestLink.SendOkAsync(conn, request.Id, blocks[request.BlockIdx], hashes[request.BlockIdx], ct);
        }, credits: 8, timeout: TimeSpan.FromSeconds(20));

        if (link is null)
        {
            Suite.Check("延迟/GC：握手成功", false);
            return;
        }

        await using (link)
        {
            var latencies = new double[requests];
            var failed = 0;

            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var gen2Before = GC.CollectionCount(2);
            var pauseBefore = GC.GetTotalPauseDuration();
            var total = Stopwatch.StartNew();

            var tasks = Enumerable.Range(0, requests).Select(i => Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                var res = await link.Pipeline.RequestAsync(TestLink.MakeRequest(i, blocks[i]), link.Cts.Token);
                sw.Stop();
                latencies[i] = sw.Elapsed.TotalMilliseconds;
                var good = res.IsOk && res.Payload!.Length == blocks[i].Length;
                res.Payload?.Dispose();
                if (!good)
                {
                    Interlocked.Increment(ref failed);
                }
            })).ToArray();

            var completed = true;
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(120));
            }
            catch (TimeoutException)
            {
                completed = false;
            }

            total.Stop();

            var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            var gen2 = GC.CollectionCount(2) - gen2Before;
            var pauseMs = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;

            Array.Sort(latencies);
            double Percentile(double q) => latencies[Math.Min(latencies.Length - 1, (int)(latencies.Length * q))];
            var p50 = Percentile(0.50);
            var p95 = Percentile(0.95);
            var p99 = Percentile(0.99);
            var totalMs = total.Elapsed.TotalMilliseconds;

            Suite.Metric("pipeline_requests", $"{requests}");
            Suite.Metric("pipeline_total_ms", $"{totalMs:F1}");
            Suite.Metric("pipeline_p50_ms", $"{p50:F2}");
            Suite.Metric("pipeline_p95_ms", $"{p95:F2}");
            Suite.Metric("pipeline_p99_ms", $"{p99:F2}");
            Suite.Metric("pipeline_alloc_bytes", $"{allocated}");
            Suite.Metric("pipeline_alloc_bytes_per_req", $"{allocated / requests}");
            Suite.Metric("pipeline_gen2_delta", $"{gen2}");
            Suite.Metric("pipeline_gc_pause_ms", $"{pauseMs:F2}");

            Suite.Check("并发 120 个块请求（窗口 8）：全部成功", completed && failed == 0, $"failed={failed}");
            Suite.Check("延迟：p99 < 2000 ms（宽松上界）", p99 < 2000, $"p99={p99:F1} ms");
            Suite.Check("分配：每个块请求 ≤ 48 KiB（宽松上界，挡分配泄漏）", allocated / requests <= 48 * 1024, $"perReq={allocated / requests} B");
            Suite.Check("GC：Gen2 增量 ≤ 3", gen2 <= 3, $"gen2={gen2}");
            Suite.Check("GC：累计暂停 < 3000 ms", pauseMs < 3000, $"pause={pauseMs:F1} ms");
            Suite.Check("块流水线结束后 InFlight == 0", link.Pipeline.InFlight == 0);
        }
    }
}
