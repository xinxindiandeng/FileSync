using System.Diagnostics;
using FileSync.Core;
using FileSync.Protocol;
using FileSync.Transport;

namespace FileSync.FullChain.Tests;

/// <summary>
/// 线程调度 / 运行效率 / GC 占用（补 §69 审计里"只打印数字没有阈值"的缺口）：
///   1) 线程池饥饿：worker 被同步阻塞占满时，块流水线仍必须推进 —— 依赖"线程池总有空闲线程"
///      的实现会在这里卡死（历史上协议层零长度帧死锁就是这么静默挂住的）。
///   2) 调用方同步等待（GetResult）：不得因同步上下文/线程亲和死锁。
///   3) 大块（4 MiB，必然进 LOH）往返：分配/传输比、Gen0/1/2 次数、累计 GC 暂停、CPU 每 MiB、
///      全部释放后的堆增量 —— 一次看完 GC 的"占用"和"延迟"。
/// 阈值一律是**宽松上界**（挡数量级退化与泄漏），实测值以 METRIC 输出供人工对比。
/// </summary>
internal static class SchedulingAndGcChecks
{
    public static async Task RunAsync()
    {
        await ThreadPoolStarvationAsync();
        await SyncWaitDoesNotDeadlockAsync();
        await LargeBlockGcAndCpuAsync();
    }

    // ───────────────────────── 1. 线程池饥饿 ─────────────────────────

    private static async Task ThreadPoolStarvationAsync()
    {
        Suite.Section("线程调度·线程池饥饿下块流水线仍推进");

        var payload = TestLink.RandomBytes(4096, 4242);
        var hash = BlockHasher.Compute(payload);

        var link = await TestLink.OpenBlockLinkAsync(
            async (conn, request, ct) => await TestLink.SendOkAsync(conn, request.Id, payload, hash, ct),
            credits: 2,
            timeout: TimeSpan.FromSeconds(30));

        if (link is null)
        {
            Suite.Check("线程池饥饿：握手成功", false);
            return;
        }

        await using (link)
        {
            // 占满线程池最小 worker 数（外加 2 个）：此后任何"必须拿到 worker 才能推进"的
            // 实现只能等注入新线程（约 0.5–1 s/个），同步阻塞实现则永远等不到。
            var blocked = Math.Min(16, Environment.ProcessorCount + 2);
            using var unblock = new ManualResetEventSlim(false);
            var blockers = Enumerable.Range(0, blocked).Select(_ => Task.Factory.StartNew(
                () => unblock.Wait(TimeSpan.FromSeconds(60)),
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default)).ToArray();

            Thread.Sleep(100); // 让阻塞任务先占住 worker（这里用同步等待保住本测试线程）

            var sw = Stopwatch.StartNew();
            var finished = true;
            BlockFetchResult result = default;
            try
            {
                result = await link.Pipeline.RequestAsync(TestLink.MakeRequest(0, payload), link.Cts.Token)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                finished = false;
            }

            sw.Stop();
            result.Payload?.Dispose();

            unblock.Set();
            try
            {
                await Task.WhenAll(blockers).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                // 阻塞任务自带 60 s 上限，这里只是不拖住用例
            }

            Suite.Metric("starvation_blocked_workers", $"{blocked}");
            Suite.Metric("starvation_request_ms", $"{sw.Elapsed.TotalMilliseconds:F0}");

            Suite.Check($"{blocked} 个 worker 被同步阻塞时块请求仍在 30 s 内完成",
                finished && result.IsOk, $"finished={finished} status={result.Status} ms={sw.ElapsedMilliseconds}");
            Suite.Check("线程池饥饿后：在途请求归零（信用没有泄漏）",
                link.Pipeline.InFlight == 0, $"inflight={link.Pipeline.InFlight}");
        }
    }

    // ───────────────────────── 2. 同步等待不死锁 ─────────────────────────

    private static async Task SyncWaitDoesNotDeadlockAsync()
    {
        Suite.Section("线程调度·调用方同步等待（GetResult）不死锁");

        const int requests = 4;
        var blocks = Enumerable.Range(0, requests).Select(i => TestLink.RandomBytes(2048 + i * 13, 7000 + i)).ToArray();
        var hashes = blocks.Select(b => BlockHasher.Compute(b)).ToArray();

        var link = await TestLink.OpenBlockLinkAsync(
            async (conn, request, ct) =>
                await TestLink.SendOkAsync(conn, request.Id, blocks[request.BlockIdx], hashes[request.BlockIdx], ct),
            credits: 2,
            timeout: TimeSpan.FromSeconds(30));

        if (link is null)
        {
            Suite.Check("同步等待：握手成功", false);
            return;
        }

        await using (link)
        {
            // 4 个线程同步阻塞收块：读循环的 continuation 只能另找 worker。
            // 若有 ConfigureAwait(true)/同步上下文依赖，这里会互相等死。
            var tasks = Enumerable.Range(0, requests).Select(i => Task.Factory.StartNew(() =>
            {
                var res = link.Pipeline.RequestAsync(TestLink.MakeRequest(i, blocks[i]), link.Cts.Token)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();
                var length = res.Payload?.Length ?? -1;
                res.Payload?.Dispose();
                return length == blocks[i].Length;
            }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default)).ToArray();

            var completed = true;
            bool[] ok;
            try
            {
                ok = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                completed = false;
                ok = [];
            }

            Suite.Check("4 个线程同步 GetResult 收块：30 s 内全部完成且字节数正确",
                completed && ok.Length == requests && ok.All(x => x), $"completed={completed} ok={string.Join(",", ok)}");
            Suite.Check("同步等待后：在途请求归零", link.Pipeline.InFlight == 0, $"inflight={link.Pipeline.InFlight}");
        }
    }

    // ───────────────────────── 3. 大块 LOH：GC 与 CPU ─────────────────────────

    private static async Task LargeBlockGcAndCpuAsync()
    {
        Suite.Section("性能·大块（4 MiB，LOH）往返：分配比 / GC 次数与暂停 / CPU 每 MiB");

        const int size = 4 * 1024 * 1024;
        const int requests = 6;
        var blocks = Enumerable.Range(0, requests).Select(i => TestLink.RandomBytes(size, 9000 + i)).ToArray();
        var hashes = blocks.Select(b => BlockHasher.Compute(b)).ToArray();

        var link = await TestLink.OpenBlockLinkAsync(
            async (conn, request, ct) =>
                await TestLink.SendOkAsync(conn, request.Id, blocks[request.BlockIdx], hashes[request.BlockIdx], ct),
            credits: 3,
            timeout: TimeSpan.FromSeconds(60));

        if (link is null)
        {
            Suite.Check("大块 GC：握手成功", false);
            return;
        }

        await using (link)
        {
            // 度量前先清一次：把前面用例留下的垃圾从基线里剔掉（基线与终值都取强制 GC 后的堆）。
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            var heapBefore = GC.GetTotalMemory(forceFullCollection: true);

            var process = Process.GetCurrentProcess();
            var cpuBefore = process.TotalProcessorTime;
            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var gen0Before = GC.CollectionCount(0);
            var gen1Before = GC.CollectionCount(1);
            var gen2Before = GC.CollectionCount(2);
            var pauseBefore = GC.GetTotalPauseDuration();

            var failed = 0;
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < requests; i++)
            {
                var res = await link.Pipeline.RequestAsync(TestLink.MakeRequest(i, blocks[i]), link.Cts.Token);
                if (!res.IsOk || res.Payload!.Length != size)
                {
                    failed++;
                }

                res.Payload?.Dispose();
            }

            sw.Stop();
            var cpuMs = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            var gen0 = GC.CollectionCount(0) - gen0Before;
            var gen1 = GC.CollectionCount(1) - gen1Before;
            var gen2 = GC.CollectionCount(2) - gen2Before;
            var pauseMs = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;

            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            var heapAfter = GC.GetTotalMemory(forceFullCollection: true);

            var transferred = (long)requests * size;
            var throughputMbPerSec = transferred / (1024.0 * 1024.0) / Math.Max(0.001, sw.Elapsed.TotalSeconds);
            var allocRatio = allocated / (double)transferred;
            var cpuMsPerMb = cpuMs / (transferred / (1024.0 * 1024.0));

            Suite.Metric("loh_transferred_mib", $"{transferred / 1024.0 / 1024.0:F0}");
            Suite.Metric("loh_total_ms", $"{sw.Elapsed.TotalMilliseconds:F1}");
            Suite.Metric("loh_mb_per_sec", $"{throughputMbPerSec:F1}");
            Suite.Metric("loh_alloc_ratio", $"{allocRatio:F2}");
            Suite.Metric("loh_gen0", $"{gen0}");
            Suite.Metric("loh_gen1", $"{gen1}");
            Suite.Metric("loh_gen2", $"{gen2}");
            Suite.Metric("loh_gc_pause_ms", $"{pauseMs:F2}");
            Suite.Metric("loh_cpu_ms_per_mib", $"{cpuMsPerMb:F2}");
            Suite.Metric("loh_heap_delta_bytes", $"{heapAfter - heapBefore}");

            Suite.Check($"{requests} × 4 MiB 块全部成功", failed == 0, $"failed={failed}");
            // 实测三平台稳定在 4.5：发一块要 4 MiB 发送缓冲 + 4 MiB 收块缓冲，再加 TLS 记录缓冲。
            // 上界留到 6（仍能挡住"再多几份隐藏复制"），不追求 1.x 的漂亮数字。
            Suite.Check("分配比：每传 1 MiB 分配 ≤ 6 MiB（挡多余复制/分配泄漏）",
                allocRatio <= 6.0, $"ratio={allocRatio:F2}");
            Suite.Check("GC：Gen2 增量 ≤ 10（大块不做无意义晋升）", gen2 <= 10, $"gen2={gen2}");
            Suite.Check("GC：累计暂停 < 3000 ms", pauseMs < 3000, $"pause={pauseMs:F1} ms");
            Suite.Check("运行效率：CPU ≤ 300 ms/MiB（宽松上界）", cpuMsPerMb <= 300, $"cpu={cpuMsPerMb:F1} ms/MiB");
            // ArrayPool 会留住最后一批缓冲，实测终值约 13 MiB；32 MiB 上界挡住"块没归还"的泄漏
            // （6 块全泄漏 ≥ 24 MiB，且会随块数线性增长）。
            Suite.Check("GC 占用：全部释放后堆增量 ≤ 32 MiB（没有把块留在堆上）",
                heapAfter - heapBefore <= 32L * 1024 * 1024, $"delta={(heapAfter - heapBefore) / 1024} KiB");
        }
    }
}
