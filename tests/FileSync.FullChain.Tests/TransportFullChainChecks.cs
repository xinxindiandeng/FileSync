using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using FileSync.Core;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
using FileSync.Transport;

namespace FileSync.FullChain.Tests;

/// <summary>
/// 全链路（协议 → TLS → 帧 → 块流水线 → 重组）：
/// 不只测「正常拿到块」，也测乱序/重复/未知 id/错误 hash/Unavailable/超时/取消/断连/槽位回滚。
/// </summary>
internal static class TransportFullChainChecks
{
    public static async Task RunAsync()
    {
        await HandshakeMatrixAsync();
        await FullChainCdcTransferAsync();
        await WindowBoundAsync();
        await OutOfOrderAsync();
        await DuplicateAndUnknownResponseAsync();
        await HashMismatchAsync();
        await UnavailableWithVersionAsync();
        await TimeoutThenLateResponseAsync();
        await CancellationReleasesCreditAsync();
        await ConnectionDropFailsFastAsync();
        await PipelineDisposeCancelsInFlightAsync();
        await MaxBlockRoundTripAsync();
        await ConcurrentConnectionsAsync();
    }

    // ───────────────────────── 1. TLS 握手矩阵 ─────────────────────────

    private static async Task HandshakeMatrixAsync()
    {
        Suite.Section("传输·TLS 握手与能力交集");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // 1) 正常握手 + 能力交集
        {
            using var server = new PeerConnector(TestIdentities.A, CapabilitySet.Parse(["cdc-v1", "versions", "session-revalidate"]), new IPEndPoint(IPAddress.Loopback, 0));
            using var client = new PeerConnector(TestIdentities.B, CapabilitySet.Parse(["cdc-v1", "zstd", "session-revalidate"]), new IPEndPoint(IPAddress.Loopback, 0));
            var acceptTask = server.AcceptAsync(p => p == TestIdentities.B.Id, cts.Token).AsTask();
            var dial = await client.DialAsync(new IPEndPoint(IPAddress.Loopback, server.Port), TestIdentities.A.Id, cts.Token);
            var accepted = await acceptTask;

            Suite.Check("TLS 握手成功（双向）", dial.IsConnected && accepted.IsConnected);
            Suite.Check("拨号侧 PeerId = 服务端设备", dial.Connection?.PeerId == TestIdentities.A.Id);
            Suite.Check("接受侧 PeerId = 客户端设备", accepted.Connection?.PeerId == TestIdentities.B.Id);

            var caps = dial.Connection?.Capabilities;
            Suite.Check(
                "能力交集只保留共有（cdc-v1 + session-revalidate）",
                caps is { Count: 2 } && caps.Contains(Capability.CdcV1) && caps.Contains(Capability.SessionRevalidate)
                && !caps.Contains(Capability.ZstdBlocks) && !caps.Contains(Capability.VersionStore),
                $"count={caps?.Count}");
            Suite.Check(
                "接受侧看到的能力交集与拨号侧一致",
                accepted.Connection is { Capabilities: var serverCaps } && serverCaps.Count == 2 && serverCaps.Contains(Capability.CdcV1) && serverCaps.Contains(Capability.SessionRevalidate));

            if (dial.Connection is not null)
            {
                await dial.Connection.DisposeAsync();
            }

            if (accepted.Connection is not null)
            {
                await accepted.Connection.DisposeAsync();
            }
        }

        // 2) 指纹不符（拨号侧固定了错误身份）
        {
            using var server = new PeerConnector(TestIdentities.A, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));
            using var client = new PeerConnector(TestIdentities.B, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));
            var acceptTask = server.AcceptAsync(_ => true, cts.Token).AsTask();
            var dial = await client.DialAsync(new IPEndPoint(IPAddress.Loopback, server.Port), TestIdentities.B.Id, cts.Token);
            var accepted = await acceptTask;
            Suite.Check("指纹固定错设备 → 拨号侧 IdentityMismatch", dial.Outcome == ConnectOutcome.IdentityMismatch && !dial.IsConnected, $"outcome={dial.Outcome}");
            Suite.Check("指纹不符 → 接受侧不建立连接", !accepted.IsConnected, $"outcome={accepted.Outcome}");
            if (dial.Connection is not null)
            {
                await dial.Connection.DisposeAsync();
            }

            if (accepted.Connection is not null)
            {
                await accepted.Connection.DisposeAsync();
            }
        }

        // 3) 未配对设备（接受侧谓词拒绝）
        {
            using var server = new PeerConnector(TestIdentities.A, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));
            using var client = new PeerConnector(TestIdentities.B, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));
            var acceptTask = server.AcceptAsync(_ => false, cts.Token).AsTask();
            var dial = await client.DialAsync(new IPEndPoint(IPAddress.Loopback, server.Port), TestIdentities.A.Id, cts.Token);
            var accepted = await acceptTask;
            Suite.Check("未配对设备 → 拨号侧未建立连接", !dial.IsConnected);
            Suite.Check(
                "未配对设备 → 接受侧 IdentityMismatch 且记下被拒身份",
                accepted.Outcome == ConnectOutcome.IdentityMismatch && accepted.RejectedPeer is { } rejected && rejected == TestIdentities.B.Id,
                $"outcome={accepted.Outcome} rejected={(accepted.RejectedPeer is { } rp ? rp.ToBase32()[..16] : "null")}");
            if (dial.Connection is not null)
            {
                await dial.Connection.DisposeAsync();
            }
        }

        // 4) 并发接入：一个服务端同时接受 4 条连接，各自收发互不串线
        {
            using var server = new PeerConnector(TestIdentities.A, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));
            var clients = Enumerable.Range(0, 4)
                .Select(_ => new PeerConnector(TestIdentities.B, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0)))
                .ToList();

            try
            {
                var endpoint = new IPEndPoint(IPAddress.Loopback, server.Port);
                var accepts = Task.Run(async () =>
                {
                    var results = new List<ConnectResult>();
                    for (var i = 0; i < clients.Count; i++)
                    {
                        results.Add(await server.AcceptAsync(p => p == TestIdentities.B.Id, cts.Token));
                    }

                    return results;
                });

                var dials = await Task.WhenAll(clients.Select(c => c.DialAsync(endpoint, TestIdentities.A.Id, cts.Token).AsTask()));
                var acceptedList = await accepts;

                Suite.Check(
                    "并发 4 个客户端握手：全部建立",
                    dials.All(d => d.IsConnected) && acceptedList.All(a => a.IsConnected),
                    $"dials={dials.Count(d => d.IsConnected)}/4 accepts={acceptedList.Count(a => a.IsConnected)}/4");

                var pings = new int[acceptedList.Count];
                var loops = new List<Task<FrameReadResult>>();
                for (var i = 0; i < acceptedList.Count; i++)
                {
                    var index = i;
                    loops.Add(acceptedList[i].Connection!.RunReceiveLoopAsync((type, _, _) =>
                    {
                        if (type == FrameType.Ping)
                        {
                            Interlocked.Increment(ref pings[index]);
                        }

                        return ValueTask.CompletedTask;
                    }, cts.Token).AsTask());
                }

                for (var i = 0; i < dials.Length; i++)
                {
                    await dials[i].Connection!.SendAsync(new Ping { Nonce = (ulong)(100 + i) }, cts.Token);
                }

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (pings.Sum() < dials.Length && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(10, cts.Token);
                }

                Suite.Check(
                    "并发 4 条连接各自收发 Ping（无串线/无丢帧）",
                    pings.Sum() == dials.Length && pings.All(x => x == 1),
                    $"pings=[{string.Join(',', pings)}]");

                foreach (var d in dials)
                {
                    if (d.Connection is not null)
                    {
                        await d.Connection.DisposeAsync();
                    }
                }

                foreach (var a in acceptedList)
                {
                    if (a.Connection is not null)
                    {
                        await a.Connection.DisposeAsync();
                    }
                }
            }
            finally
            {
                foreach (var c in clients)
                {
                    c.Dispose();
                }
            }
        }
    }

    // ───────────────────────── 2. 全链路：CDC → hash → 传输 → 重组 ─────────────────────────

    private static async Task FullChainCdcTransferAsync()
    {
        Suite.Section("全链路·CDC 切块 → hash → TLS 帧 → 块流水线 → 重组");

        var data = TestLink.RandomBytes(4 << 20, 42);
        var p = CdcParams.ForFileSize(data.Length);
        var cuts = new int[4096];
        var cutCount = FastCdc.Split(data, p, cuts);

        // FastCdc.Split 的契约：切点**不含**末尾，末尾由调用方按文件长度补齐。
        // 少补这一处会丢掉最后一段（CI 实测：4 MiB 只切出 11 个内部切点，末块被截掉）。
        var ends = new int[cutCount + 1];
        cuts.AsSpan(0, cutCount).CopyTo(ends);
        ends[cutCount] = data.Length;
        var blockCount = ends.Length;

        var starts = new int[blockCount];
        var lengths = new int[blockCount];
        var hashes = new BlockHash[blockCount];
        var prev = 0;
        for (var i = 0; i < blockCount; i++)
        {
            starts[i] = prev;
            lengths[i] = ends[i] - prev;
            hashes[i] = BlockHasher.Compute(data.AsSpan(prev, lengths[i]));
            prev = ends[i];
        }

        var link = await TestLink.OpenBlockLinkAsync(async (conn, request, ct) =>
        {
            var idx = request.BlockIdx;
            await TestLink.SendOkAsync(conn, request.Id, data.AsMemory(starts[idx], lengths[idx]), hashes[idx], ct);
        }, credits: 4, timeout: TimeSpan.FromSeconds(30));

        if (link is null)
        {
            Suite.Check("全链路：握手成功", false);
            return;
        }

        await using (link)
        {
            var assembled = new byte[data.Length];
            var results = new bool[blockCount];
            var tasks = Enumerable.Range(0, blockCount).Select(i => Task.Run(async () =>
            {
                var request = new BlockRequest
                {
                    Folder = "tree",
                    Path = "big.bin",
                    BlockIdx = i,
                    Hash = Google.Protobuf.ByteString.CopyFrom(TestLink.HashBytes(hashes[i])),
                };
                var res = await link.Pipeline.RequestAsync(request, link.Cts.Token);
                var ok = res.IsOk && res.Payload!.Length == lengths[i];
                if (ok)
                {
                    res.Payload!.Data.Span.CopyTo(assembled.AsSpan(starts[i], lengths[i]));
                }

                res.Payload?.Dispose();
                results[i] = ok;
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

            var originalDigest = SHA256.HashData(data);
            var assembledDigest = SHA256.HashData(assembled);
            Suite.Check(
                "全链路：CDC 切块 → 逐块传输 → 重组（逐块 Ok）",
                completed && blockCount > 0 && results.All(x => x),
                $"chunks={blockCount} ok={results.Count(x => x)}/{blockCount}");
            Suite.Check(
                "全链路：重组结果与原文件逐字节一致（含整文件 SHA-256）",
                assembled.AsSpan().SequenceEqual(data) && assembledDigest.AsSpan().SequenceEqual(originalDigest));

            Suite.Metric("fullchain_chunks", $"{blockCount}");
            Suite.Metric("fullchain_bytes", $"{data.Length}");
        }
    }

    // ───────────────────────── 3. 信用窗口边界 ─────────────────────────

    private static async Task WindowBoundAsync()
    {
        Suite.Section("块流水线·信用窗口上限（背压）");

        var blocks = Enumerable.Range(0, 24).Select(i => TestLink.RandomBytes(1024 + i, 2000 + i)).ToArray();
        var hashes = blocks.Select(b => BlockHasher.Compute(b)).ToArray();
        const int credits = 8;

        var firstBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var buffered = new List<BlockRequest>();
        var bufferedGate = new object();

        var link = await TestLink.OpenBlockLinkAsync(async (conn, request, ct) =>
        {
            var isBuffered = false;
            lock (bufferedGate)
            {
                if (buffered.Count < credits)
                {
                    buffered.Add(request);
                    isBuffered = true;
                    if (buffered.Count == credits)
                    {
                        firstBatch.TrySetResult();
                    }
                }
            }

            if (isBuffered)
            {
                return;
            }

            // 窗口释放后到达的请求：立即回包
            var idx = request.BlockIdx;
            await TestLink.SendOkAsync(conn, request.Id, blocks[idx], hashes[idx], ct);
        }, credits, TimeSpan.FromSeconds(20));

        if (link is null)
        {
            Suite.Check("信用窗口：握手成功", false);
            return;
        }

        await using (link)
        {
            var responder = Task.Run(async () =>
            {
                await observed.Task;
                foreach (var req in buffered.ToArray())
                {
                    await TestLink.SendOkAsync(link.ServerConn, req.Id, blocks[req.BlockIdx], hashes[req.BlockIdx], link.Cts.Token);
                }
            });

            var tasks = Enumerable.Range(0, blocks.Length).Select(async i =>
            {
                var res = await link.Pipeline.RequestAsync(TestLink.MakeRequest(i, blocks[i]), link.Cts.Token);
                var ok = res.IsOk && res.Payload!.Length == blocks[i].Length;
                res.Payload?.Dispose();
                return ok;
            }).ToArray();

            var reached = false;
            try
            {
                await firstBatch.Task.WaitAsync(TimeSpan.FromSeconds(15));
                reached = true;
            }
            catch (TimeoutException)
            {
            }

            Suite.Check("信用窗口：并发请求先填满窗口（8 个在途）", reached);
            if (reached)
            {
                Suite.Check(
                    "信用窗口：窗口满时第 9 个请求被挡住（在途 == 窗口容量）",
                    link.Pipeline.InFlight == credits,
                    $"inflight={link.Pipeline.InFlight}");
            }

            observed.TrySetResult();

            bool[] results = [];
            try
            {
                results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(60));
            }
            catch (TimeoutException)
            {
            }

            Suite.Check("信用窗口：分批释放后全部请求完成且数据正确", results.Length == blocks.Length && results.All(x => x));
            Suite.Check("信用窗口：全部完成后无信用泄漏（在途 == 0）", link.Pipeline.InFlight == 0, $"inflight={link.Pipeline.InFlight}");

            try
            {
                await responder;
            }
            catch
            {
            }
        }
    }

    // ───────────────────────── 4. 乱序响应 ─────────────────────────

    private static async Task OutOfOrderAsync()
    {
        Suite.Section("块流水线·乱序响应");

        var blocks = Enumerable.Range(0, 6).Select(i => TestLink.RandomBytes(2048 + i * 13, 3000 + i)).ToArray();
        var hashes = blocks.Select(b => BlockHasher.Compute(b)).ToArray();
        var collected = new List<BlockRequest>();

        var link = await TestLink.OpenBlockLinkAsync(async (conn, request, ct) =>
        {
            collected.Add(request);
            if (collected.Count < blocks.Length)
            {
                return;
            }

            // 收齐后逆序回包
            for (var i = collected.Count - 1; i >= 0; i--)
            {
                var req = collected[i];
                await TestLink.SendOkAsync(conn, req.Id, blocks[req.BlockIdx], hashes[req.BlockIdx], ct);
            }
        }, credits: 8, timeout: TimeSpan.FromSeconds(20));

        if (link is null)
        {
            Suite.Check("乱序响应：握手成功", false);
            return;
        }

        await using (link)
        {
            var tasks = Enumerable.Range(0, blocks.Length).Select(async i =>
            {
                var res = await link.Pipeline.RequestAsync(TestLink.MakeRequest(i, blocks[i]), link.Cts.Token);
                var ok = res.IsOk && res.Payload!.Data.Span.SequenceEqual(blocks[i]);
                res.Payload?.Dispose();
                return ok;
            }).ToArray();

            bool[] results = [];
            try
            {
                results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(60));
            }
            catch (TimeoutException)
            {
            }

            Suite.Check("逆序回包（6 个请求）：逐块 Ok 且内容对应正确", results.Length == blocks.Length && results.All(x => x));
        }
    }

    // ───────────────────────── 5. 重复响应 / 未知 requestId ─────────────────────────

    private static async Task DuplicateAndUnknownResponseAsync()
    {
        Suite.Section("块流水线·重复响应与未知 requestId");

        var blocks = new[] { TestLink.RandomBytes(768, 4001), TestLink.RandomBytes(512, 4002), TestLink.RandomBytes(256, 4003) };
        var hashes = blocks.Select(b => BlockHasher.Compute(b)).ToArray();
        var allSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var link = await TestLink.OpenBlockLinkAsync(async (conn, request, ct) =>
        {
            if (request.BlockIdx == 0)
            {
                // 先发一个不存在的 requestId，再发真实响应两次
                await TestLink.SendOkAsync(conn, 0xDEADBEEFu, blocks[2], hashes[2], ct);
                await TestLink.SendOkAsync(conn, request.Id, blocks[0], hashes[0], ct);
                await TestLink.SendOkAsync(conn, request.Id, blocks[0], hashes[0], ct);
            }
            else
            {
                await TestLink.SendOkAsync(conn, request.Id, blocks[request.BlockIdx], hashes[request.BlockIdx], ct);
            }

            allSent.TrySetResult();
        }, credits: 4, timeout: TimeSpan.FromSeconds(10));

        if (link is null)
        {
            Suite.Check("重复响应：握手成功", false);
            return;
        }

        await using (link)
        {
            var first = await link.Pipeline.RequestAsync(TestLink.MakeRequest(0, blocks[0]), link.Cts.Token);
            var firstOk = first.IsOk && first.Payload!.Data.Span.SequenceEqual(blocks[0]);
            first.Payload?.Dispose();

            try
            {
                await allSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
            }

            await Task.Delay(80, link.Cts.Token); // 让重复帧被读循环处理掉

            var second = await link.Pipeline.RequestAsync(TestLink.MakeRequest(1, blocks[1]), link.Cts.Token);
            var secondOk = second.IsOk && second.Payload!.Data.Span.SequenceEqual(blocks[1]);
            second.Payload?.Dispose();

            Suite.Check("未知 requestId 的响应被忽略（不污染在途请求）", firstOk);
            Suite.Check("重复响应（同 id 两次）只取第一次，后续请求不受影响", secondOk);
            Suite.Check("重复/未知响应之后在途 == 0", link.Pipeline.InFlight == 0);
        }
    }

    // ───────────────────────── 6. hash 不符与恢复 ─────────────────────────

    private static async Task HashMismatchAsync()
    {
        Suite.Section("块流水线·hash 校验失败与恢复");

        var good = TestLink.RandomBytes(1024, 5001);
        var goodHash = BlockHasher.Compute(good);
        var other = TestLink.RandomBytes(1024, 5002);
        var otherHash = BlockHasher.Compute(other);

        var link = await TestLink.OpenBlockLinkAsync(async (conn, request, ct) =>
        {
            switch (request.BlockIdx)
            {
                case 0:
                    // 服务端声明了与实际内容不符的 hash
                    await TestLink.SendOkAsync(conn, request.Id, good, otherHash, ct);
                    break;
                case 1:
                    await TestLink.SendOkAsync(conn, request.Id, good, goodHash, ct);
                    break;
                default:
                    // 客户端请求里声明了 good 的 hash，但服务端回了 other（自身 hash 正确）
                    await TestLink.SendOkAsync(conn, request.Id, other, otherHash, ct);
                    break;
            }
        }, credits: 2, timeout: TimeSpan.FromSeconds(10));

        if (link is null)
        {
            Suite.Check("hash 不符：握手成功", false);
            return;
        }

        await using (link)
        {
            var declaredWrong = await link.Pipeline.RequestAsync(TestLink.MakeRequest(0, good), link.Cts.Token);
            declaredWrong.Payload?.Dispose();
            Suite.Check("对端声明的 hash 与实际内容不符 → PeerError",
                declaredWrong.Status == BlockFetchStatus.PeerError,
                $"status={declaredWrong.Status}");

            var recovered = await link.Pipeline.RequestAsync(TestLink.MakeRequest(1, good), link.Cts.Token);
            var recoveredOk = recovered.IsOk && recovered.Payload!.Data.Span.SequenceEqual(good);
            recovered.Payload?.Dispose();
            Suite.Check("一次 hash 失败后，同一连接上的后续请求仍成功（连接未被误杀）", recoveredOk);

            // 请求声明的期望 hash 与返回内容不一致
            var wrongExpected = new BlockRequest
            {
                Folder = "tree",
                Path = "file.bin",
                BlockIdx = 2,
                Hash = Google.Protobuf.ByteString.CopyFrom(TestLink.HashBytes(goodHash)),
            };
            var expectedMismatch = await link.Pipeline.RequestAsync(wrongExpected, link.Cts.Token);
            expectedMismatch.Payload?.Dispose();
            Suite.Check("请求声明的期望 hash 与返回内容不符 → PeerError",
                expectedMismatch.Status == BlockFetchStatus.PeerError,
                $"status={expectedMismatch.Status}");
            Suite.Check("hash 校验失败不泄漏在途（InFlight == 0）", link.Pipeline.InFlight == 0);
        }
    }

    // ───────────────────────── 7. Unavailable + 版本 ─────────────────────────

    private static async Task UnavailableWithVersionAsync()
    {
        Suite.Section("块流水线·Unavailable 携带对端版本");

        var version = FileVersion.Encode(new FileVersion(VersionVector.Empty.Increment(9), 77000));
        var link = await TestLink.OpenBlockLinkAsync(async (conn, request, ct) =>
        {
            await conn.SendBlockAsync(
                new BlockFrameHeader
                {
                    RequestId = request.Id,
                    Status = BlockFrameStatus.Unavailable,
                    CurrentVersion = version,
                },
                default,
                owner: null,
                ct);
        }, credits: 2, timeout: TimeSpan.FromSeconds(10));

        if (link is null)
        {
            Suite.Check("Unavailable：握手成功", false);
            return;
        }

        await using (link)
        {
            var res = await link.Pipeline.RequestAsync(TestLink.MakeRequest(0, "x"u8.ToArray()), link.Cts.Token);
            Suite.Check("Unavailable → 状态 Unavailable", res.Status == BlockFetchStatus.Unavailable, $"status={res.Status}");
            Suite.Check("Unavailable → 带回对端当前版本（可解码且相等）",
                res.CurrentVersion is { } v && v.Equals(new FileVersion(VersionVector.Empty.Increment(9), 77000)));
            Suite.Check("Unavailable 后 InFlight == 0", link.Pipeline.InFlight == 0);
        }
    }

    // ───────────────────────── 8. 超时与迟到响应 ─────────────────────────

    private static async Task TimeoutThenLateResponseAsync()
    {
        Suite.Section("块流水线·超时与迟到响应");

        var good = TestLink.RandomBytes(512, 6001);
        var goodHash = BlockHasher.Compute(good);
        var held = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);

        var link = await TestLink.OpenBlockLinkAsync(async (conn, request, ct) =>
        {
            if (request.BlockIdx == 0)
            {
                held.TrySetResult(request.Id);
                return; // 故意不回
            }

            await TestLink.SendOkAsync(conn, request.Id, good, goodHash, ct);
        }, credits: 2, timeout: TimeSpan.FromMilliseconds(300));

        if (link is null)
        {
            Suite.Check("超时：握手成功", false);
            return;
        }

        await using (link)
        {
            var sw = Stopwatch.StartNew();
            var timedOut = await link.Pipeline.RequestAsync(TestLink.MakeRequest(0, good), link.Cts.Token);
            sw.Stop();
            Suite.Check("对端不回 → Timeout（在超时预算附近返回）",
                timedOut.Status == BlockFetchStatus.Timeout && sw.ElapsedMilliseconds < 5000,
                $"status={timedOut.Status} ms={sw.ElapsedMilliseconds}");
            Suite.Check("超时后不残留（InFlight == 0）", link.Pipeline.InFlight == 0);

            // 迟到响应：必须被丢弃
            if (held.Task.Wait(2000))
            {
                var heldId = await held.Task;
                await TestLink.SendOkAsync(link.ServerConn, heldId, good, goodHash, link.Cts.Token);
            }

            await Task.Delay(80, link.Cts.Token);

            var after = await link.Pipeline.RequestAsync(TestLink.MakeRequest(1, good), link.Cts.Token);
            var afterOk = after.IsOk && after.Payload!.Length == good.Length;
            after.Payload?.Dispose();
            Suite.Check("迟到响应被忽略，随后新请求仍成功", afterOk);
        }
    }

    // ───────────────────────── 9. 取消 ─────────────────────────

    private static async Task CancellationReleasesCreditAsync()
    {
        Suite.Section("块流水线·取消与信用归还");

        var good = TestLink.RandomBytes(401, 6101);
        var goodHash = BlockHasher.Compute(good);

        var link = await TestLink.OpenBlockLinkAsync(async (conn, request, ct) =>
        {
            if (request.BlockIdx == 0)
            {
                return; // 不回
            }

            await TestLink.SendOkAsync(conn, request.Id, good, goodHash, ct);
        }, credits: 1, timeout: TimeSpan.FromSeconds(30));

        if (link is null)
        {
            Suite.Check("取消：握手成功", false);
            return;
        }

        await using (link)
        {
            using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(link.Cts.Token);
            cancelCts.CancelAfter(80);

            var sw = Stopwatch.StartNew();
            var canceled = false;
            try
            {
                await link.Pipeline.RequestAsync(TestLink.MakeRequest(0, good), cancelCts.Token);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }

            sw.Stop();
            Suite.Check("调用方取消 → OperationCanceledException", canceled);
            Suite.Check("取消及时返回（不拖到 30 s 超时）", sw.ElapsedMilliseconds < 5000, $"ms={sw.ElapsedMilliseconds}");
            Suite.Check("取消后信用归还（InFlight == 0）", link.Pipeline.InFlight == 0);

            var next = await link.Pipeline.RequestAsync(TestLink.MakeRequest(1, good), link.Cts.Token);
            var nextOk = next.IsOk && next.Payload!.Length == good.Length;
            next.Payload?.Dispose();
            Suite.Check("取消后后续请求可用（窗口未被泄漏）", nextOk);
        }
    }

    // ───────────────────────── 10. 对端断连：快速失败 ─────────────────────────

    private static async Task ConnectionDropFailsFastAsync()
    {
        Suite.Section("块流水线·对端断连快速失败");

        var block = TestLink.RandomBytes(512, 6201);
        var link = await TestLink.OpenBlockLinkAsync((_, _, _) => ValueTask.CompletedTask, credits: 2, timeout: TimeSpan.FromSeconds(30));

        if (link is null)
        {
            Suite.Check("断连：握手成功", false);
            return;
        }

        await using (link)
        {
            var pending = link.Pipeline.RequestAsync(TestLink.MakeRequest(0, block), link.Cts.Token).AsTask();
            await Task.Delay(100, link.Cts.Token);

            var sw = Stopwatch.StartNew();
            await link.ServerConn.DisposeAsync(); // 对端断开

            BlockFetchResult? result = null;
            try
            {
                result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch
            {
                // 落到下面的断言失败
            }

            sw.Stop();
            Suite.Check("对端断开：在途请求在超时前以 PeerError 结束",
                result is { Status: BlockFetchStatus.PeerError } && sw.ElapsedMilliseconds < 5000,
                $"status={(result is null ? "null" : result.Value.Status.ToString())} ms={sw.ElapsedMilliseconds}");
        }
    }

    // ───────────────────────── 11. Pipeline.Dispose：在途请求判 Cancelled ─────────────────────────

    private static async Task PipelineDisposeCancelsInFlightAsync()
    {
        Suite.Section("块流水线·Dispose 与在途请求");

        var block = TestLink.RandomBytes(256, 6301);
        var link = await TestLink.OpenBlockLinkAsync((_, _, _) => ValueTask.CompletedTask, credits: 3, timeout: TimeSpan.FromSeconds(30));

        if (link is null)
        {
            Suite.Check("Dispose：握手成功", false);
            return;
        }

        await using (link)
        {
            var tasks = Enumerable.Range(0, 3)
                .Select(_ => link.Pipeline.RequestAsync(TestLink.MakeRequest(0, block), link.Cts.Token).AsTask())
                .ToArray();

            await Task.Delay(100, link.Cts.Token);
            link.Pipeline.Dispose();

            BlockFetchResult[] results = [];
            try
            {
                results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }

            Suite.Check("Pipeline.Dispose：3 个在途请求以 Cancelled 结果返回（不抛 ObjectDisposedException）",
                results.Length == 3 && results.All(r => r.Status == BlockFetchStatus.Cancelled),
                $"returned={results.Length}");
        }
    }

    // ───────────────────────── 12. 最大块（8 MiB）─────────────────────────

    private static async Task MaxBlockRoundTripAsync()
    {
        Suite.Section("块流水线·最大块（8 MiB）往返");

        var big = new byte[BlockPayload.MaxBlockBytes];
        for (var i = 0; i < big.Length; i += 4099)
        {
            big[i] = (byte)(i % 251);
        }

        var hash = BlockHasher.Compute(big);
        var link = await TestLink.OpenBlockLinkAsync(async (conn, request, ct) =>
        {
            await TestLink.SendOkAsync(conn, request.Id, big, hash, ct);
        }, credits: 1, timeout: TimeSpan.FromSeconds(60));

        if (link is null)
        {
            Suite.Check("8 MiB 块：握手成功", false);
            return;
        }

        await using (link)
        {
            var sw = Stopwatch.StartNew();
            var res = await link.Pipeline.RequestAsync(TestLink.MakeRequest(0, big), link.Cts.Token);
            sw.Stop();

            var ok = res.IsOk && res.Payload!.Length == big.Length && res.Payload.Hash == hash && res.Payload.Data.Span.SequenceEqual(big);
            res.Payload?.Dispose();
            Suite.Check("最大块 8 MiB：经 TLS + 裸块帧往返逐字节一致", ok, $"ms={sw.ElapsedMilliseconds}");
            Suite.Check("最大块传输后 InFlight == 0", link.Pipeline.InFlight == 0);
            Suite.Metric("max_block_ms", $"{sw.ElapsedMilliseconds}");
        }
    }

    // ───────────────────────── 13. 多连接并发 ─────────────────────────

    private static async Task ConcurrentConnectionsAsync()
    {
        Suite.Section("传输·多连接并发");

        const int connections = 4;
        const int blocksPerConnection = 8;
        var links = new List<BlockLink>();
        var datasets = new List<(byte[][] Blocks, BlockHash[] Hashes)>();

        try
        {
            for (var c = 0; c < connections; c++)
            {
                var blocks = Enumerable.Range(0, blocksPerConnection)
                    .Select(i => TestLink.RandomBytes(1024 + i * 7 + c * 11, 7000 + c * 100 + i))
                    .ToArray();
                var hashes = blocks.Select(b => BlockHasher.Compute(b)).ToArray();

                var link = await TestLink.OpenBlockLinkAsync(async (conn, request, ct) =>
                {
                    await TestLink.SendOkAsync(conn, request.Id, blocks[request.BlockIdx], hashes[request.BlockIdx], ct);
                }, credits: 4, timeout: TimeSpan.FromSeconds(20));

                if (link is null)
                {
                    Suite.Check($"并发连接 {c}：握手成功", false);
                    return;
                }

                links.Add(link);
                datasets.Add((blocks, hashes));
            }

            var tasks = new List<Task<bool>>();
            for (var c = 0; c < connections; c++)
            {
                var ci = c;
                for (var i = 0; i < blocksPerConnection; i++)
                {
                    var bi = i;
                    tasks.Add(Task.Run(async () =>
                    {
                        var blocks = datasets[ci].Blocks;
                        var res = await links[ci].Pipeline.RequestAsync(TestLink.MakeRequest(bi, blocks[bi]), links[ci].Cts.Token);
                        var ok = res.IsOk && res.Payload!.Data.Span.SequenceEqual(blocks[bi]);
                        res.Payload?.Dispose();
                        return ok;
                    }));
                }
            }

            bool[] results = [];
            try
            {
                results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(60));
            }
            catch (TimeoutException)
            {
            }

            Suite.Check(
                $"并发 {connections} 条连接 × {blocksPerConnection} 块：全部成功",
                results.Length == tasks.Count && results.All(x => x),
                $"ok={results.Count(x => x)}/{tasks.Count}");
        }
        finally
        {
            foreach (var l in links)
            {
                await l.DisposeAsync();
            }
        }
    }
}
