using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using FileSync.Core;
using FileSync.Core.Diagnostics;
using FileSync.Engine;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
using FileSync.Scanner;
using FileSync.Storage;
using FileSync.Transport;
using Google.Protobuf;
using WireFileEntry = FileSync.Protocol.Wire.FileEntry;

namespace FileSync.Host;

/// <summary>
/// 两台机器之间真的搬字节（HOST 层的第一条网络通路）。
///
/// | 命令 | 角色 |
/// |---|---|
/// | <c>--serve</c> | 推索引 + 应答块请求（被拉方） |
/// | <c>--pull</c> | 拨号 + 算需求 + 取块 + 落盘 + 落库（拉取方） |
///
/// 两个命令刻意都在**离线命令**的位置（互斥体之前）：它们各自绑定端口/连接，与
/// "daemon 只能有一个实例"是两件事；gate 脚本要能同时起两个进程互相拉，
/// 也要能在同一台开发机上跑十遍。
///
/// 身份的信任模型在两侧都是"钉指纹"，只是钉的东西不同：<c>--pull</c> 必须给出对端指纹
/// （<c>--peer-id</c>）并在 TLS 回调里做完整 32 字节比对；<c>--serve</c> 用
/// <c>PeerAdmission</c> 把 TLS 回调收窄到 <c>peers</c> 里的设备 —— **未配对设备连握手都完不成**。
///
/// 三层各管一件事，顺序不能反：
/// 1. **准入**（TLS 回调）：你是我们家的设备吗？不是 → 握手失败，一个应用字节都发不进来。
/// 2. **授权**（<c>SharePolicy.Decide</c>）：你能看这个目录吗？不能 → <c>Close{403, reason}</c>。
///    走到这一层说明设备已配对，所以**有资格拿到一个明确的原因**。
/// 3. **出口**（应答块前再判一次）：索引没发、块却给了，是最难发现的一类回归。
///
/// 只有 2 时，任何能连上端口的人都能握手并读到"你不在白名单里"—— 攻击面是整个网络，
/// 拒绝原因本身还成了可枚举的探测面。只有 1 时，已配对但未授权的设备只能看到一个
/// 没有原因的握手失败，会把"你没权限"误判成网络故障。两层都要。
///
/// 默认只绑回环（<c>127.0.0.1</c>）保留，但它是纵深防御的最后一道，不再承担主要保护。
/// </summary>
internal static class PeerCommand
{
    /// <summary>
    /// 一批索引的目标序列化字节数。帧上限约 8 MiB，这里取一半：留余量给 <c>IndexMessage</c>
    /// 自身字段与序列化抖动。
    ///
    /// **必须按字节切，不能按条数猜**：条目的真实大小由块表决定，一个 100 MB 文件
    /// （4 MiB 块）就有 25 条 <c>Block</c> ≈ 1.1 KB；按"2 万条 ≈ 4 MB"估，真实值能到 22 MB，
    /// 于是写泵拒绝、连接被关，客户端连需求都算不出来。这与 P1-1 是同一类错误：
    /// 拿平均数当上界。
    /// </summary>
    private const int MaxIndexBatchBytes = 4 << 20;

    /// <summary>一批最多多少条（防"每条都很小但条数极多"把消息头与数组开销放大）。</summary>
    private const int MaxEntriesPerBatch = 20_000;

    private static readonly TimeSpan IndexTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 服务端"等索引变化"最长挂多久（<c>IndexWatch.wait_ms</c> 的上限）。
    ///
    /// 不能让它等于客户端的 <c>--interval</c>：挂起期间这条连接的读循环是停住的
    /// （对端掉线要等这次等待返回才发现），并发槽位一直被占。10 s 是"对端消失最迟多久让位"
    /// 与"每 10 s 一条几十字节的往返"之间的取舍。
    /// </summary>
    private static readonly TimeSpan MaxWatchHold = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 本机声明的能力位。监听与拨号共用一份 —— 各写一份的话，新增能力位时总会漏掉一处，
    /// 而漏掉的表现是"这台机器永远协商不出这个能力"，不会报错。
    /// </summary>
    private static readonly CapabilitySet LocalCapabilities =
        CapabilitySet.Parse(["cdc-v1", "versions", "session-revalidate", "index-watch"]);

    /// <summary>
    /// 本进程累计 CPU 时间（毫秒）。**吞吐基准只认这个数，不认墙钟**：
    /// 回环上传 1 GiB 的墙钟里混着等磁盘、等内核缓冲、等 TCP 窗口的时间，
    /// 而"复制了几次、哈希了几遍、CRC 是查表还是 SIMD"只体现在 CPU 上。
    /// 两个数一起报，才能说清优化到底动了哪一头。
    /// </summary>
    private static long CpuMs() => (long)Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds;


    /// <summary>
    /// 退出码：0 成功；2 参数；3 路径不存在；4 存储；5 配置；6 连接失败；
    /// 7 协议/超时；8 对端明确拒绝（收到 <c>Close</c>，例如 403 无共享权限）。
    /// </summary>
    public static async Task<int> ServeAsync(PeerServeRequest request, CancellationToken ct)
    {
        var (db, config, code) = await TryOpenStoreAsync(request.DbPath, request.ConfigPath).ConfigureAwait(false);
        if (code != 0)
        {
            return code;
        }

        try
        {
            using var store = IndexStore.Open(db);
            store.Migrate();

            var folder = await ResolveFolderAsync(store, config, request.FolderId, request.Path).ConfigureAwait(false);
            if (folder is null)
            {
                ConsoleOut.Error("找不到要服务的同步根：给 --folder <id>，或先跑一次 --scan <目录>");
                return 2;
            }

            var mode = ResolveMode(config, folder.Id);
            if (!mode.AllowsSend())
            {
                ConsoleOut.Error(
                    $"同步根 {folder.Id} 是 receiveOnly：不向外提供数据（--serve 已拒绝；如果需要发布请改 mode）");
                return 2;
            }

            if (!Directory.Exists(folder.LocalPath))
            {
                ConsoleOut.Error($"同步根不存在：{folder.LocalPath}");
                return 3;
            }

            // 共享轴（第三条正交的轴）：谁能看见这个目录。
            // access=none 在启动时就拒绝，而不是等到对端连上来才沉默 —— 后者会表现成
            // 对面"对端没有推送索引"，排查方向会跑到网络上去。
            //
            // 这里拿的是一份**可变持有者**而不是两个局部变量：改动要在下一个连接时生效，
            // 所以后面所有判定都走 access.Share / access.Accepts 现场取值，
            // 绝不能把 share 存进局部变量跨连接复用（那样又回到"撤销权限要重启"）。
            var access = ServeAccess.Create(config, request.ConfigPath, folder.Id, request.AllowUnpaired);
            var share = access.Share;
            if (!share.IsShared)
            {
                ConsoleOut.Error(
                    $"同步根 {folder.Id} 的 share.access=none：这个目录没有共享，--serve 已拒绝启动" +
                    "（要发布请把配置里的 share.access 改成 read）");
                return 2;
            }

            // 共享了却没有任何设备可被授权：拒绝启动。
            //
            // 这里的"拒绝"是修复本身：以前这种状态被当成"不限制设备"，于是一个还没配对的
            // 实例执行 --serve 就等于对能连上这个端口的所有人开放（--bind 0.0.0.0 时是全网）。
            // 让它启动再对每个连接回 403 反而更糟 —— 表现成"对面连不上"，根因要查很久。
            if (share.HasNoAuthorizedDevice)
            {
                ConsoleOut.Error(
                    $"同步根 {folder.Id} 已设为只读共享，但没有任何设备可以被授权（未配对任何设备）：--serve 已拒绝启动");
                ConsoleOut.Error("修法（二选一，选一个照抄）：");
                ConsoleOut.Error(
                    "  1) 正常共享：先配对对端（fsync 界面「设备」页，或 --pair），白名单留空即代表「所有已配对设备」");
                ConsoleOut.Error(
                    $"  2) 临时发布（任何能连上本端口的人都可读）：在 {request.ConfigPath ?? "fsync.json"}" +
                    $" 的 folders[] 里给 {folder.Id} 加 \"share\": {{ \"access\": \"read\", \"allowUnpaired\": true }}");
                ConsoleOut.Error("（临时发布请确认 --bind 是回环；绑 0.0.0.0 等于对网络开放）");
                return 2;
            }

            if (share.IsOpenToAllPeers)
            {
                // 这一行必须显眼：它是"谁都能读"的唯一合法来源，且是配置/命令行显式写的。
                ConsoleOut.Line(
                    "共享：只读；「对未配对设备开放」（share.allowUnpaired=true 或 --allow-unpaired 显式开启）");
            }
            else
            {
                ConsoleOut.Line($"共享：只读；允许 {share.With.Length} 台设备（已配对/白名单）");
            }

            // ── 准入层（TLS 回调） ──
            // 与下面的共享闸回答的是两个不同问题：这里答"你是谁"，那里答"你能看什么"。
            // 只做共享闸时，任何能连上端口的人都能握手、并且收到一条"你不在白名单里"，
            // 等于把攻击面放宽到整个网络、还顺手把拒绝原因做成了可探测面。
            ConsoleOut.Line($"接入：{access.Admission.Describe()}");

            // 判据始终是 access.Accepts（而不是在这里把 OpenToAnyone 展开成 null）：
            // 它在每次握手时读取最新配置，所以"把设备删掉/打开 allowUnpaired"下一个连接即生效。
            // 传 null 会绕过这层刷新，等于又回到"改了要重启"。
            Func<DeviceId, bool> isTrusted = access.Accepts;

            // 公网 + 未配对放行 = 任何能连上端口的人都能读。这两个开关单独都还能解释，
            // 叠在一起就是"把只读目录挂到网上"，必须再要一次显式确认。
            if (!TryParseBind(request.Bind, out var listenAddress, out var bindError))
            {
                ConsoleOut.Error(bindError!);
                return 2;
            }

            if (!IPAddress.IsLoopback(listenAddress))
            {
                if (access.OpenToAnyone && !request.AllowPublic)
                {
                    ConsoleOut.Error(
                        $"--bind {listenAddress} 且允许未配对设备：等于把「任何能连上这个端口的人都能读」发布到网络上，已拒绝启动");
                    ConsoleOut.Error("修法（三选一）：");
                    ConsoleOut.Error("  1) 只在本机用：去掉 --bind（默认 127.0.0.1）");
                    ConsoleOut.Error("  2) 正常共享：去掉 --allow-unpaired（或配置里的 share.allowUnpaired），先配对再连");
                    ConsoleOut.Error("  3) 确实要在网络上临时发布：再加 --allow-public（表示你知道任何人都能读）");
                    return 2;
                }

                ConsoleOut.Line(
                    $"监听：{listenAddress}（非回环）—— 能连上这个端口的设备仍需通过配对校验，未配对设备连握手都会失败");
            }

            // 一句话说清"改配置要不要重启"：这是最容易猜错的一点。
            ConsoleOut.Line("配置热重载：已开启（改 peers / share 后「下一个连接」即生效；改同步根路径需重启）");

            ConsoleOut.Line($"构建索引快照：{folder.Id} → {folder.LocalPath}（首次会按需计算块哈希）");
            var started = DateTimeOffset.Now;
            var progress = new SnapshotProgressPrinter();

            // 必须带墓碑：不带就等于告诉对端"这些文件我这儿没有"，删除永远传不出去（还会被拉回来）。
            // 带 failures：被独占的文件要落一行失败记录并把条目置 stale ——
            // 否则"读不到"在库里与"本来就是空的"无法区分，用户也永远看不到"哪些文件同步不了"。
            var snapshot = await IndexSnapshot
                .BuildAsync(
                    store,
                    folder,
                    new BlockMapProvider(store),
                    ct,
                    includeTombstones: true,
                    progress: progress,
                    failures: new FailureStore(store))
                .ConfigureAwait(false);

            var blocked = 0;
            var unstable = 0;
            var tombstones = 0;
            foreach (var file in snapshot.Files)
            {
                if (file.Row.Deleted)
                {
                    tombstones++;
                    continue;
                }

                if (file.Map.IsChanging)
                {
                    // 日志/下载中的文件：不是错误，只是这一轮不推它的块（对端会看到 Invalid）。
                    unstable++;
                    continue;
                }

                if (file.Map.IsMissing || file.Map.IsLocked)
                {
                    blocked++;
                }
            }

            foreach (var dir in snapshot.Directories)
            {
                if (dir.Row.Deleted)
                {
                    tombstones++;
                }
            }

            ConsoleOut.Line(
                $"快照：文件 {snapshot.Files.Count - tombstones}，目录 {snapshot.Directories.Count}，字节 {snapshot.TotalBytes}，" +
                $"不可读 {blocked}，读取期间在变 {unstable}，墓碑 {tombstones}，耗时 {(DateTimeOffset.Now - started).TotalMilliseconds:F0} ms" +
                $"（块表构建 {progress.Last.Built}，缓存 {progress.Last.Cached}，库内提交 {store.BlockTableCommits} 次）");

            using var identity = DeviceIdentity.LoadOrCreate(IdentityPath(request.ConfigPath));
            var listen = new IPEndPoint(listenAddress, request.Port);

            using var connector = new PeerConnector(identity, LocalCapabilities, listen, deviceName: config.Device.Name);

            // 索引不再"启动时算一次、此后再也不变"：FSW → 去抖 → 重扫，连接永远读最新快照。
            // 用 identity.Short 作为扫描写入的 device 列（与 --scan 的口径一致）。
            //
            // allowDelete 与 --delete 同一道闸：receiveOnly 上面已经拒绝启动，这里只剩权威轴。
            // 不判它的话，mirror/backup 的从端会把"本地被删"当成事实外传 —— 而 authority 的整个意义
            // 就是"从端的本地改动不传播"。启动时算一次：authority 变化本来就要重启。
            _ = Authority.TryParseDevice(config.Device.Id, out var selfDevice);
            var allowDelete = Authority.AllowDelete(ResolveAuthority(config, folder.Id), selfDevice);
            using var refresher = new ServeIndexRefresher(
                store, folder, identity.Id.Short, db, request.ConfigPath, snapshot, allowDelete);
            refresher.Start();

            ConsoleOut.Line($"peer-id: {identity.DisplayId}");
            ConsoleOut.Line($"endpoint: {connector.ListenEndPoint}");
            if (!string.IsNullOrWhiteSpace(request.IdFile))
            {
                // 先写临时文件再原子替换：读方（集成测试、脚本、UI）是"文件一出现就 ReadAllText"，
                // 直接写会让它撞上独占写窗口（2026-12-11 CI：peer-6b.id being used by another process）。
                var idPath = Path.GetFullPath(request.IdFile);
                var idTemp = idPath + ".tmp";
                await File.WriteAllTextAsync(idTemp, identity.DisplayId, ct).ConfigureAwait(false);
                File.Move(idTemp, idPath, overwrite: true);
            }

            ConsoleOut.Flush();

            // 并发上限：每个 handler 持有一条 TLS 连接与一个读循环。
            const int MaxServingConnections = 16;
            // 不 Dispose：serve 退出时可能还有在途 handler，Release 到已释放信号量会抛。
            var slots = new SemaphoreSlim(MaxServingConnections);

            while (!ct.IsCancellationRequested)
            {
                // 准入在 TLS 回调里判定（isTrusted）：未配对设备的握手直接失败，
                // 一个字节的应用数据都发不进来。
                //
                // 为什么不能只靠下面那道共享闸：那样任何能连上端口的人都能完成握手，
                // 并拿到一条"你不在白名单里"——攻击面是整个网络，而拒绝原因本身
                // 还成了一个可枚举的探测面。两层都要，顺序也不能反：
                // 先证明"你是我们家的设备"，再判定"你能看这个目录"。
                //
                // 已配对但没被授权的设备仍然**能握手**，下面回 Close{403, reason} ——
                // 那是另一层的事，且必须说清原因（握手失败给不出原因）。
                var accepted = await connector.AcceptAsync(isTrusted, ct).ConfigureAwait(false);
                if (!accepted.IsConnected)
                {
                    // 取消是正常关闭路径，不当成"接受失败"打印或空等。
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    if (access.Blocked.Length > 0)
                    {
                        // 服务当前是"暂停"状态（配置被改坏 / 不再共享 / 路径变了）。
                        // 此时说"未配对设备"是误导 —— 对方可能明明在 peers 里，
                        // 真正的原因是本机这边主动停了。
                        ConsoleOut.Error($"拒绝连接：{access.Blocked}");
                    }
                    else if (accepted.RejectedPeer is { } refused)
                    {
                        // 未配对设备：连握手都没让它完成。这句话必须写出来 ——
                        // 否则日志只剩 "IdentityMismatch"，与网络故障无从区分，人就会去查网线。
                        var text = refused.ToBase32();
                        var shortId = text.Length >= 16 ? text[..16] : text;
                        ConsoleOut.Error(
                            $"拒绝未配对设备：{shortId}…（不在 peers 里；要长期放行请先配对，" +
                            "要临时放开用 --allow-unpaired 或 share.allowUnpaired=true）");
                    }
                    else
                    {
                        ConsoleOut.Error($"接受连接失败：{accepted.Outcome}");
                    }

                    // 单个坏客户端不能打掉常驻服务；500ms 退避防止对端疯狂重连把这里变成忙循环。
                    await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                    continue;
                }

                var connection = accepted.Connection!;
                ConsoleOut.Line($"已连接：{connection.PeerId.ToBase32()[..16]}…");

                // 第一道闸：连接级 —— 不授权就连索引都不发。
                // 每次现场取 access.Share：这次握手前刚刚可能重载过配置。
                var decision = access.Share.Decide(connection.PeerId);
                if (!decision.Allowed)
                {
                    await using (connection)
                    {
                        await DenyShareAsync(connection, folder.Id, decision, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                // --once 的契约是"只服务一条连接，等它完整结束再返回"，调用方按退出码判定，
                // 所以这条路径保持串行。
                if (request.Once)
                {
                    return await ServeOneAsync(connection, decision).ConfigureAwait(false);
                }

                // 一条连接一个 Task：慢设备拉大文件时，别的设备不必排队等它传完。
                // 只有"接受 + TLS 握手"仍串行，数据传输并发。
                if (!slots.Wait(0))
                {
                    ConsoleOut.Error($"并发连接已达上限（{MaxServingConnections}），拒绝新连接");
                    await connection.DisposeAsync().ConfigureAwait(false);
                    continue;
                }

                _ = Task.Run(
                    async () =>
                    {
                        try
                        {
                            await ServeOneAsync(connection, decision).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // 进程收尾：连接随 serve 一起关，不算失败。
                        }
                        catch (Exception ex)
                        {
                            // 单条连接的异常不能把常驻服务带走（串行时代价是整个 --serve 退出）。
                            ConsoleOut.Error($"连接处理失败：{ex.GetType().Name}: {ex.Message}");
                        }
                        finally
                        {
                            slots.Release();
                        }
                    },
                    CancellationToken.None);
            }

            return 0;

            // 单条连接的服务体：发共享声明 + 索引，再应答块请求；连接在这里拥有并释放。
            async Task<int> ServeOneAsync(PeerConnection connection, ShareDecision decision)
            {
                await using (connection)
                {
                    var connCpu = CpuMs();
                    var connClock = Stopwatch.StartNew();

                    // 先告诉对端"这个目录以什么权限开放"，再发索引。
                    // 对端据此在界面上标"只读"，而不是靠猜 —— 协议里没有这个帧时它只是不发而已。
                    await AdvertiseShareAsync(connection, folder, decision, identity, ct).ConfigureAwait(false);

                    // 快照与序号一起取（CurrentVersioned）：客户端会拿这个序号当"我拉到的是这一版"，
                    // 分两次读会把下一版的序号配给这一版的索引。
                    var current = refresher.CurrentVersioned;
                    var sent = await SendIndexAsync(connection, current.Snapshot, (ulong)current.Seq, ct)
                        .ConfigureAwait(false);
                    ConsoleOut.Line(
                        $"索引已发送：{sent} 批 / {current.Snapshot.Files.Count + current.Snapshot.Directories.Count} 条" +
                        $"（快照序号 {current.Seq}）");

                    var served = 0;
                    var failed = 0;

                    // 会话被撤销后只回一条 Close，之后不再应答 —— 对端收到就会关掉连接。
                    // 不设这个标记的话，对端在关闭前多发的几个请求会各收一条 Close，日志会误导。
                    var closed = false;

                    var result = await connection.RunReceiveLoopAsync(
                        async (type, flags, payload) =>
                        {
                            switch (type)
                            {
                                case FrameType.Request:
                                    if (closed)
                                    {
                                        break;
                                    }

                                    // 第二道闸（纵深防御）：块是真正泄露数据的地方。
                                    // 正常流程走不到这里（连接级已经拦过），但"索引没发、块却给了"
                                    // 是最难发现的一类回归，值得在出口处再判一次。
                                    //
                                    // 复用连接（远端预览会话）之后，这条判定还要负责"会话中途撤销"：
                                    // 先按 1 s TTL 惰性重读配置，再现场 Decid。窗口是"≤1 s + 一个在途请求"，
                                    // 不会因为连接活得久就把吊销拖到会话结束。
                                    access.RefreshIfStale();
                                    var blockDecision = access.Share.Decide(connection.PeerId);
                                    if (!blockDecision.Allowed)
                                    {
                                        failed++;
                                        closed = true;
                                        // 必须回帧：不回的话对端要等满块超时，把"已撤销"读成"网络卡住"。
                                        await DenyShareAsync(connection, folder.Id, blockDecision, ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var reply = await HandleBlockAsync(refresher.Current, payload, ct).ConfigureAwait(false);
                                    if (reply.Header.Status == BlockFrameStatus.Ok)
                                    {
                                        served++;
                                    }
                                    else
                                    {
                                        failed++;
                                    }

                                    // 所有权在这里交出：SendBlockAsync 无论成败都会处置 payload，
                                    // 所以这个分支**不能**再写 finally { payload.Dispose(); } ——
                                    // 那会让写泵读一块已经还给池的数组。
                                    await connection.SendBlockAsync(
                                        reply.Header,
                                        reply.Payload?.Data ?? ReadOnlyMemory<byte>.Empty,
                                        reply.Payload,
                                        ct).ConfigureAwait(false);
                                    break;

                                case FrameType.Ping:
                                    var ping = Ping.Parser.ParseFrom(payload.Span);
                                    await connection.SendAsync(new Ping { Nonce = ping.Nonce }, ct).ConfigureAwait(false);
                                    break;

                                case FrameType.IndexWatch:
                                    // 长轮询：挂到"快照序号变了"或挂满 wait_ms 才回一条。
                                    // 这是推送语义的全部实现 —— 客户端因此不必每个间隔重连重拉索引。
                                    // 挂起期间本连接的读循环停住，所以只适合客户端开的**专用通知连接**；
                                    // 上限由 MaxWatchHold 兜住（对端消失最迟这么久释放并发槽位）。
                                    var watch = IndexWatch.Parser.ParseFrom(payload.Span);
                                    var hold = TimeSpan.FromMilliseconds(
                                        Math.Clamp(watch.WaitMs, 0, (uint)MaxWatchHold.TotalMilliseconds));
                                    _ = await refresher
                                        .WaitForChangeAsync((long)watch.KnownSeq, hold, ct)
                                        .ConfigureAwait(false);

                                    var seq = (ulong)refresher.Seq;

                                    // known_seq=0 是"我还不知道"：只回当前序号，绝不回 changed=true ——
                                    // 否则客户端第一次探号就会被当成"刚变过"，形成"探号→拉一轮→再探号"的死循环。
                                    var changed = watch.KnownSeq != 0 && seq != watch.KnownSeq;
                                    await connection.SendAsync(new IndexChanged { Seq = seq, Changed = changed }, ct)
                                        .ConfigureAwait(false);
                                    break;

                                default:
                                    // Index/Progress/Close 在 M1 的服务端没有语义：收到就忽略，不猜。
                                    break;
                            }
                        },
                        ct).ConfigureAwait(false);

                    ConsoleOut.Line($"连接结束（{result}）：应答块 {served}，拒绝 {failed}");
                    // 基准用它算"服务端每秒吐了多少字节、花掉多少 CPU"。
                    // 必须在这里打印（而不是只写 --json）：--serve 没有 --json 形态，
                    // 而基准脚本要跑的就是真实的那条命令。
                    ConsoleOut.Line(
                        $"连接统计：{served} 块，耗时 {connClock.ElapsedMilliseconds} ms，CPU {CpuMs() - connCpu} ms");
                    ConsoleOut.Flush();

                    // stdout 那一行是基准脚本的输入（`tools/bench-transfer.sh` 解析"耗时 … CPU …"），
                    // 不能改成日志。这里补一条带 EventId 的，让"谁连的、连了多久、拒绝多少"能进日志流。
                    if (HostDiagnostics.Log.IsEnabled(LogLevel.Info))
                    {
                        HostDiagnostics.Log.Log(
                            LogEvents.ServeStats,
                            LogLevel.Info,
                            $"连接结束（{result}）：应答 {served} 块、拒绝 {failed}，"
                            + $"耗时 {connClock.ElapsedMilliseconds} ms，CPU {CpuMs() - connCpu} ms",
                            [
                                new LogField("result", result.ToString()),
                                new LogField("served", served),
                                new LogField("failed", failed),
                                new LogField("elapsedMs", connClock.ElapsedMilliseconds),
                                new LogField("cpuMs", CpuMs() - connCpu),
                            ]);
                    }

                    return request.Once ? (result == FrameReadResult.Eof ? 0 : 7) : 0;
                }
            }
        }
        catch (StorageException ex)
        {
            ConsoleOut.Error($"索引失败：{ex.Message}");
            return 4;
        }
    }

    /// <summary>
    /// <c>--pull</c> 入口。带 <c>--watch</c> 时变常驻拉取：一轮结束等"该拉下一轮了"再拉下一轮。
    ///
    /// 协议本身是**拉**模型（服务端不会无请求推送），所以"远端变了"这件事要靠一条**长轮询**
    /// 补上：客户端在专用连接上发 <c>IndexWatch{known_seq}</c>，服务端挂到序号变化（或挂满
    /// <c>--interval</c>）才回一条。于是 <c>--interval</c> 不再是发现延迟的上限，而退化成
    /// 心跳/兜底；对端是老 daemon（能力交集没有 <c>index-watch</c>）时自动退回固定间隔轮询。
    /// 目标目录的 FSW 仍然保留：它管的是"本机手工放进来的文件"，与远端通知是两条独立来源。
    /// </summary>
    public static async Task<int> PullAsync(PeerPullRequest request, CancellationToken ct)
    {
        if (!request.Watch)
        {
            return await PullOnceAsync(request, ct).ConfigureAwait(false);
        }

        var target = Path.GetFullPath(request.Into);
        Directory.CreateDirectory(target);

        var interval = TimeSpan.FromSeconds(Math.Max(1, request.IntervalSeconds));
        using var wake = new SemaphoreSlim(0, 1);
        using var watcher = new FswWatcher();
        IDisposable? subscription = null;

        void Wake()
        {
            try
            {
                // 满了就说明已经有一轮在跑，合并即可。
                // 不能用 CurrentCount 先查后 Release：FSW 是多线程回调，两个线程同时通过检查时
                // 第二次 Release 会抛 SemaphoreFullException（上限 1），异常落在线程池回调上无人接。
                wake.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }

        try
        {
            subscription = watcher.Start(target, _ => Wake(), _ => Wake());
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or ArgumentException)
        {
            ConsoleOut.Error($"目标目录监视未启用（仍是轮询模式）：{ex.Message}");
        }

        // 每轮的"拨号/索引/传输"是过程日志，常驻模式下会淹没终端；错误仍会打印。
        ConsoleOut.Quiet = true;
        ConsoleOut.Note(
            $"[watch] 常驻拉取 {target} ← {request.Host}:{request.Port}，等待通知（保底 {interval.TotalSeconds:F0} s），Ctrl+C 结束");

        var lastOk = true;
        var round = new PullRoundState();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int code;
                try
                {
                    code = await PullOnceAsync(request, ct, round).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // 拉取期间本机写入会产生一批 FSW 事件（正是我们自己写的），先清掉再等；
                // 否则这批事件会让下一轮立刻开跑，变成自触发空转。
                while (wake.Wait(0))
                {
                }

                if (code == 0 && !lastOk)
                {
                    ConsoleOut.Note($"[watch] {DateTimeOffset.Now:HH:mm:ss} 已恢复同步");
                }
                else if (code != 0 && lastOk)
                {
                    ConsoleOut.Note($"[watch] 同步暂不可用（exit {code}），转入重试");
                }

                lastOk = code == 0;

                try
                {
                    if (code == 0)
                    {
                        await WaitForNextRoundAsync(request, interval, round.IndexSeq, wake, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // 失败退避长一些：对端离线时没必要每 2 s 撞一次，错误行也会刷屏。
                        // 这一段刻意不挂通知连接 —— 连不上就没什么可等的。
                        await Task.Delay(
                                TimeSpan.FromSeconds(Math.Max(10, interval.TotalSeconds * 5)), ct)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            ConsoleOut.Quiet = false;
            subscription?.Dispose();
        }

        return 0;
    }

    /// <summary>
    /// 等到"该拉下一轮"为止：本机有事件、对端说索引变了、或者回退到固定间隔那一条路走完。
    /// 三个来源用 <see cref="Task.WhenAny(Task[])"/> 抢，先到的赢；本机事件要能随时打断挂起的等待。
    /// </summary>
    private static async Task WaitForNextRoundAsync(
        PeerPullRequest request,
        TimeSpan interval,
        ulong knownSeq,
        SemaphoreSlim wake,
        CancellationToken ct)
    {
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watch = WatchForChangeAsync(request, interval, knownSeq, watchCts.Token);
        var local = wake.WaitAsync(localCts.Token);
        _ = await Task.WhenAny(watch, local).ConfigureAwait(false);

        // 两边都要收尾，输的那一边必须**取消**而不是放着：留一个挂着的信号量等待器会吃掉
        // 下一次 FSW 唤醒，本机改动就少了一轮对账。
        watchCts.Cancel();
        localCts.Cancel();
        await QuietAsync(watch).ConfigureAwait(false);
        await QuietAsync(local).ConfigureAwait(false);
    }

    /// <summary>等一个任务结束并吞掉取消：收尾用，取消是这里的正常结局。</summary>
    private static async Task QuietAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// 挂在对端上等索引变化。**对端不支持通知、连不上、这一轮链路断了，都退回固定间隔**——
    /// 轮询仍然保留为正确性兜底，只是不再承担"发现延迟"。
    /// </summary>
    private static async Task WatchForChangeAsync(
        PeerPullRequest request,
        TimeSpan interval,
        ulong knownSeq,
        CancellationToken ct)
    {
        if (await TryWatchAsync(request, interval, knownSeq, ct).ConfigureAwait(false))
        {
            return;
        }

        await Task.Delay(interval, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 长轮询循环：一条连接反复问"你的索引变了吗"，变了就返回 true。
    /// 拿不到通知时返回 false（调用方退回固定间隔），常见原因是老 daemon 没有 <c>index-watch</c>
    /// 能力位、或对端不在线。
    /// </summary>
    /// <param name="knownSeq">
    /// 上一轮拉取到的索引快照序号。**必须用它而不是"连上后再问一个当前值"**：后者会把
    /// "拉完到建好通知"这段时间里发生的远端改动当成基线，那一轮改动就永远收不到通知
    /// （CI 首跑就是这么红的）。0 表示对端没给序号（老 daemon），此时才退化为先探一次当前值。
    /// </param>
    private static async Task<bool> TryWatchAsync(
        PeerPullRequest request,
        TimeSpan interval,
        ulong knownSeq,
        CancellationToken ct)
    {
        if (!TryParsePeer(request.PeerId, out var peerId))
        {
            return false;
        }

        var (_, config, code) = await TryOpenStoreAsync(request.DbPath, request.ConfigPath).ConfigureAwait(false);
        if (code != 0)
        {
            return false;
        }

        try
        {
            using var identity = DeviceIdentity.LoadOrCreate(IdentityPath(request.ConfigPath));

            // 与 PullOnceAsync 同一条拨号路径（同一个对端指纹钉法），只是这条连接不搬字节。
            using var connector = new PeerConnector(
                identity, LocalCapabilities, new IPEndPoint(IPAddress.Loopback, 0), config.Device.Name);

            if (!IPAddress.TryParse(request.Host, out var hostAddress))
            {
                hostAddress = (await Dns.GetHostAddressesAsync(request.Host, ct).ConfigureAwait(false))
                    .FirstOrDefault() ?? IPAddress.Loopback;
            }

            var dial = await connector
                .DialAsync(new IPEndPoint(hostAddress, request.Port), peerId, ct)
                .ConfigureAwait(false);
            if (!dial.IsConnected)
            {
                return false;
            }

            await using var connection = dial.Connection!;

            // 老 daemon 会静默忽略未知帧（协议规定如此），我们只会等到超时 —— 所以先看能力位，
            // 不认识就干脆别发，直接回退轮询。
            if (!connection.Capabilities.Contains(Capability.IndexWatch))
            {
                return false;
            }

            TaskCompletionSource<IndexChanged>? pending = null;
            var loop = connection.RunReceiveLoopAsync(
                (type, flags, payload) =>
                {
                    switch (type)
                    {
                        case FrameType.IndexChanged:
                            Volatile.Read(ref pending)?.TrySetResult(IndexChanged.Parser.ParseFrom(payload.Span));
                            break;

                        case FrameType.Ping:
                            var ping = Ping.Parser.ParseFrom(payload.Span);
                            _ = connection.SendAsync(new Ping { Nonce = ping.Nonce }, CancellationToken.None);
                            break;

                        default:
                            // Index / ClusterConfig 等：通知连接不关心内容，只等 IndexChanged。
                            break;
                    }

                    return ValueTask.CompletedTask;
                },
                ct).AsTask();

            try
            {
                var folderId = FirstNonEmpty(request.FolderId, DeriveFolderId(Path.GetFullPath(request.Into)))!;

                // 起点是"上一轮拉到的版本"；0 才是"不知道，先探一次当前值"。
                ulong known = knownSeq;
                var probe = known == 0;
                while (!ct.IsCancellationRequested)
                {
                    var hold = probe ? TimeSpan.Zero : interval;
                    probe = false;
                    var reply = new TaskCompletionSource<IndexChanged>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Volatile.Write(ref pending, reply);

                    var sent = await connection.SendAsync(
                            new IndexWatch
                            {
                                Folder = folderId,
                                KnownSeq = known,
                                WaitMs = (uint)hold.TotalMilliseconds,
                            },
                            ct)
                        .ConfigureAwait(false);
                    if (!sent)
                    {
                        return false;
                    }

                    IndexChanged answer;
                    try
                    {
                        // 服务端最多挂 MaxWatchHold，这里多给 5 s 余量；超时说明对端不认这条请求。
                        // 同时盯着读循环：对端进程被杀时不会有任何回包，只等超时会让"退回轮询"
                        // 慢上整整一个 --interval（60 s 的场景下就是 60 s 的同步停滞）。
                        var settled = await Task.WhenAny(reply.Task, loop)
                            .WaitAsync(hold + MaxWatchHold + TimeSpan.FromSeconds(5), ct)
                            .ConfigureAwait(false);
                        if (settled != reply.Task)
                        {
                            return false;
                        }

                        answer = await reply.Task.ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        return false;
                    }

                    if (answer.Changed)
                    {
                        return true;
                    }

                    if (answer.Seq == 0)
                    {
                        // 序号 0 不在服务端的取值范围内（从 1 开始）。宁可回退轮询，
                        // 也不要守着 0 反复探号 —— 那是空转。
                        return false;
                    }

                    known = answer.Seq;
                }

                return false;
            }
            finally
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                try
                {
                    await loop.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 取消：连接已关，读循环按惯例以取消收场。
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 通知是"锦上添花"：连不上、被拒、TLS 失败都不该让常驻拉取变红，
            // 调用方退回固定间隔即可（下一轮 PullOnceAsync 会把真正的原因报出来）。
            ConsoleOut.Note($"[watch] 通知链路不可用，退回轮询：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>一轮拉取里"要留给下一轮"的信息。<c>--watch</c> 用它把"我拉到的索引版本"传给通知连接。</summary>
    private sealed class PullRoundState
    {
        /// <summary>这一轮收到的索引快照序号；0 = 对端没给（老 daemon），下一轮退化为先探号。</summary>
        public ulong IndexSeq;
    }

    private static async Task<int> PullOnceAsync(
        PeerPullRequest request,
        CancellationToken ct,
        PullRoundState? round = null)
    {
        var target = Path.GetFullPath(request.Into);

        // 先清空：这一轮没收到索引（失败/超时）时，不能让上一轮的序号冒充"我拉到的是这一版"。
        if (round is not null)
        {
            round.IndexSeq = 0;
        }

        if (!TryParsePeer(request.PeerId, out var peerId))
        {
            ConsoleOut.Error($"对端指纹无效（要 Base32 的 56 字符）：{request.PeerId}");
            return 2;
        }

        var (db, config, code) = await TryOpenStoreAsync(request.DbPath, request.ConfigPath).ConfigureAwait(false);
        if (code != 0)
        {
            return code;
        }

        try
        {
            var folderId = FirstNonEmpty(request.FolderId, DeriveFolderId(target))!;
            var mode = ResolveMode(config, folderId);
            // 权威轴与方向轴分开取：方向决定"能不能收"，权威决定"并发了谁赢"。
            var authority = ResolveAuthority(config, folderId);
            if (!mode.AllowsReceive())
            {
                ConsoleOut.Error(
                    $"同步根 {folderId} 是 sendOnly：不允许接收对端变更（pull 已拒绝，目标目录与索引均未写入）");
                return 2;
            }

            // 目标目录在模式检查之后才创建：被拒绝的拉取不该在磁盘上留下任何痕迹。
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(target);
            }

            using var store = IndexStore.Open(db);
            store.Migrate();

            var folders = new FolderStore(store);
            var label = FirstNonEmpty(request.Label, Path.GetFileName(target.TrimEnd('\\', '/')), folderId)!;
            var folder = await folders.UpsertAsync(folderId, label, target, type: 0, blockPolicy: 0, ct).ConfigureAwait(false);

            using var identity = DeviceIdentity.LoadOrCreate(IdentityPath(request.ConfigPath));

            // 拨号方只需要一个能用的本地端口；绑 0 让系统分配，避免与 --serve 抢 22000。
            using var connector = new PeerConnector(identity, LocalCapabilities, new IPEndPoint(IPAddress.Loopback, 0), config.Device.Name);

            if (!IPAddress.TryParse(request.Host, out var hostAddress))
            {
                hostAddress = (await Dns.GetHostAddressesAsync(request.Host, ct).ConfigureAwait(false)).FirstOrDefault()
                    ?? IPAddress.Loopback;
            }

            var endpoint = new IPEndPoint(hostAddress, request.Port);
            ConsoleOut.Line($"拨号 {endpoint} …");
            var dial = await connector.DialAsync(endpoint, peerId, ct).ConfigureAwait(false);
            if (!dial.IsConnected)
            {
                if (dial.Outcome == ConnectOutcome.IdentityMismatch)
                {
                    ConsoleOut.Error("连接失败：IdentityMismatch（对端指纹与 --peer-id 不符）");
                    return 6;
                }

                if (dial.Outcome == ConnectOutcome.ProtocolMismatch)
                {
                    // 这一条有两个来源，必须都写出来，否则排查方向一定跑偏：
                    // 1) 真的协议版本不兼容；
                    // 2) 对端在 TLS 之后立刻断掉 —— TLS 1.3 下服务端拒绝客户端证书时，
                    //    客户端往往已经认为握手"完成"了（证书校验结果晚一步到达），
                    //    于是本机看到的是 Hello 阶段失败，而不是 IdentityMismatch。
                    //    "未配对"这个原因因此**在客户端侧不可分辨**，只能在服务端日志里看。
                    ConsoleOut.Error(
                        "连接失败：ProtocolMismatch（协议版本不兼容，或对端在握手后立即断开 —— " +
                        "未配对时对端会在证书校验处直接拒绝本机）");
                    ConsoleOut.Error(
                        "怎么确诊：看「对端」的 --serve 输出。它若写「拒绝未配对设备：<id>…」就是没配对；" +
                        "若写「接受连接失败：ProtocolMismatch」才是协议问题。");
                    ConsoleOut.Error(
                        "本机这一侧分不出这两种原因，是 TLS 1.3 的语义（服务端拒绝客户端证书时，" +
                        "客户端常已认为握手完成），不是日志缺失。");
                    return 6;
                }

                ConsoleOut.Error($"连接失败：{dial.Outcome}");
                return 6;
            }

            await using var connection = dial.Connection!;
            ConsoleOut.Line($"已连接：{connection.PeerHello.DeviceName}（{connection.PeerId.ToBase32()[..16]}…）");

            TokenBucket? bucket = request.LimitKbps > 0
                ? new TokenBucket((long)request.LimitKbps * 1024 / 8)
                : null;

            using var pipeline = new BlockPipeline(
                connection,
                credits: 16,
                timeout: TimeSpan.FromSeconds(30),
                bucket: bucket,
                log: HostDiagnostics.Log);
            var inbox = new IndexInbox();

            // 对端可能在发索引之前就回一条 Close{403, reason}（已配对，但没被授权看这个目录）。
            // 必须等它：否则只能等满 IndexTimeout，然后打一句"对端没有推送索引"——
            // 把"你没权限"说成"对端没开服务"，排查方向会整个跑偏。
            var refusal = new TaskCompletionSource<Close>(TaskCreationOptions.RunContinuationsAsynchronously);

            var loop = connection.RunReceiveLoopAsync(
                (type, flags, payload) =>
                {
                    switch (type)
                    {
                        case FrameType.Response:
                            // flags 必须透传：块响应的格式由帧头标志决定，
                            // 客户端因此能同时读裸块（新服务端）与 protobuf（旧服务端）。
                            pipeline.OnFrame(type, flags, payload);
                            break;

                        case FrameType.Index:
                            var message = IndexMessage.Parser.ParseFrom(payload.Span);
                            inbox.Accept(message);
                            break;

                        case FrameType.Ping:
                            var ping = Ping.Parser.ParseFrom(payload.Span);
                            _ = connection.SendAsync(new Ping { Nonce = ping.Nonce }, CancellationToken.None);
                            break;

                        case FrameType.Close:
                            // 解析失败不是致命问题：拒绝这件事已经成立，理由取不到也要说"被拒了"。
                            refusal.TrySetResult(TryParseClose(payload.Span));
                            break;

                        default:
                            break;
                    }

                    return ValueTask.CompletedTask;
                },
                ct);

            IndexMessage[] batches;
            try
            {
                var winner = await Task.WhenAny(inbox.Completion.Task, refusal.Task)
                    .WaitAsync(IndexTimeout, ct).ConfigureAwait(false);

                if (winner == refusal.Task)
                {
                    var closed = await refusal.Task.ConfigureAwait(false);
                    // 403 是对方明确说的话，必须原样转达：它区分"没共享这个目录" /
                    // "本机不在白名单" / "对端还没授权任何设备"。统一说成"连接失败"
                    // 等于把三种修法混成一种。
                    ConsoleOut.Error($"对端拒绝（Close {closed.Code}）：{closed.Reason}");
                    return 8;
                }

                batches = await inbox.Completion.Task.ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                ConsoleOut.Error($"等索引超时（{IndexTimeout.TotalSeconds:F0} s）：对端没有推送索引");
                return 7;
            }
            catch (ProtocolException ex)
            {
                // 对端说了话，但说的东西超出我们能安全接收的规模。这不是"没说话"（7），
                // 也不是"对方拒绝"（8）—— 归到"会话/协议失败"这一档（6）。
                ConsoleOut.Error(ex.Message);
                return 6;
            }

            // 这一轮索引是哪一版：--watch 下一轮建通知连接时用它当基线，
            // 免得"拉完到建好通知"之间的远端改动被悄悄当成已拉过。
            if (round is not null)
            {
                round.IndexSeq = inbox.SnapshotSeq;
            }

            var remote = IndexInbox.ToRemote(batches, out var dirs, out var dirTombstones, out var remoteEntries);

            // 墓碑带版本与类型：写回本地索引时"目录墓碑"必须仍是目录，否则它会在下一轮被当成文件。
            var tombstoneWrites = new Dictionary<string, (byte[] Version, int Type)>(StringComparer.OrdinalIgnoreCase);
            var liveRemoteFiles = 0;
            foreach (var file in remote)
            {
                if (file.Entry.Deleted)
                {
                    tombstoneWrites[file.Path] = (FileVersion.Encode(file.Entry.Version), EntryType.File);
                }
                else
                {
                    liveRemoteFiles++;
                }
            }

            foreach (var dir in dirTombstones)
            {
                tombstoneWrites[dir.Path] = (dir.VersionBytes, EntryType.Directory);
            }

            var remoteTombstones = tombstoneWrites.Count;

            ConsoleOut.Line(
                $"对端索引：批 {batches.Length}，条目 {remoteEntries}，其中文件 {liveRemoteFiles}，" +
                $"目录 {dirs.Count}，墓碑 {remoteTombstones}（目录 {dirTombstones.Count}）");

            // 本地视图也要带墓碑：否则"我有墓碑、对端有内容"会被判成"本地缺失"，
            // 于是把对端的内容又拉回来（删除作废），与"内容赢"的语义看似一致、实际方向相反。
            var local = await IndexSnapshot
                .BuildAsync(store, folder, provider: null, ct, includeTombstones: true)
                .ConfigureAwait(false);
            var view = BuildLocalView(local);

            var selection = TransferPlanner.Select(remote, view);

            // ── 冲突：先把本地败方改名，再把胜方当普通文件拉下来 ──
            // 顺序不能反：先拉胜方会直接覆盖本地未同步的修改，连版本库都来不及留。
            var coordinator = new ConflictCoordinator(
                new ConflictOptions(
                    folder.Id,
                    folder.RootEntryId,
                    target,
                    identity.Id.Short,
                    Strategy: VersioningPolicy.Resolve(config.Versioning),
                    Policy: authority),
                store);

            var conflictOutcomes = new List<ConflictOutcome>();
            var conflictFetches = new List<TransferItem>();
            var pendingConflicts = new List<ConflictOutcome>();
            var conflictsDeferred = 0;
            var conflictsFailed = 0;

            foreach (var candidate in selection.Conflicts)
            {
                if (!view.Entries.TryGetValue(candidate.File.Path, out var localEntry))
                {
                    conflictsDeferred++;
                    continue;
                }

                ConflictOutcome outcome;
                try
                {
                    outcome = await coordinator.HandleAsync(
                        candidate.File.Path,
                        new ConflictSide(
                            localEntry.Version,
                            identity.Id.Short,
                            IsLocal: true,
                            LastSegment(candidate.File.Path),
                            Size: -1,
                            DeviceLabel: identity.Id.ToBase32()),
                        new ConflictSide(
                            candidate.File.Entry.Version,
                            connection.PeerId.Short,
                            IsLocal: false,
                            LastSegment(candidate.File.Path),
                            Size: candidate.File.Size,
                            DeviceLabel: connection.PeerId.ToBase32()),
                        ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    // 调用方把非并发条目塞进来了：是需求计算的 bug，不是用户输入。
                    conflictsFailed++;
                    ConsoleOut.Error($"冲突裁决失败：{candidate.File.Path}（{ex.Message}）");
                    continue;
                }

                conflictOutcomes.Add(outcome);
                switch (outcome.Status)
                {
                    case ConflictStatus.RemoteKeepsName:
                    case ConflictStatus.AlreadyMoved:
                        var fetch = TransferPlanner.ToTransferItem(candidate.File);
                        if (fetch is null)
                        {
                            // 对端没有块表：改了名也拉不回来。立刻回滚 —— 原名下必须还有文件。
                            if (await coordinator.RollbackAsync(outcome, ct).ConfigureAwait(false))
                            {
                                conflictsDeferred++;
                            }
                            else
                            {
                                conflictsFailed++;
                            }

                            ConsoleOut.Error($"冲突条目没有块表，暂不处理：{candidate.File.Path}");
                            break;
                        }

                        conflictFetches.Add(fetch);
                        pendingConflicts.Add(outcome);
                        break;

                    case ConflictStatus.Deferred:
                        conflictsDeferred++;
                        ConsoleOut.Error($"冲突挂起：{candidate.File.Path}（{outcome.Detail}）");
                        break;

                    case ConflictStatus.Failed:
                        conflictsFailed++;
                        ConsoleOut.Error($"冲突失败：{candidate.File.Path}（{outcome.Detail}）");
                        break;

                    default:
                        break;
                }
            }

            var itemsToFetch = new List<TransferItem>(selection.Items.Count + conflictFetches.Count);
            itemsToFetch.AddRange(selection.Items);
            itemsToFetch.AddRange(conflictFetches);

            var plan = TransferPlanner.Plan(folder.Id, itemsToFetch, [new PeerCapacity(connection.PeerId)]);
            ConsoleOut.Line(
                $"需求：整份 {selection.Tally.All}，缺块 {selection.Tally.Partial}，相同 {selection.Tally.None}，" +
                $"冲突 {selection.Tally.Conflict}，需推送 {selection.Tally.Push}，不可读 {selection.Tally.Unreadable}");
            ConsoleOut.Line(
                $"冲突：检测 {selection.Conflicts.Count}，待保留副本 {pendingConflicts.Count}，" +
                $"挂起 {conflictsDeferred}，失败 {conflictsFailed}");
            ConsoleOut.Line($"计划：{plan.Files.Count} 个文件 / {plan.TotalBlocks} 块 / {plan.TotalBytes} 字节");

            var sources = new Dictionary<DeviceId, IBlockSource>
            {
                [connection.PeerId] = new PipelineBlockSource(connection.PeerId, pipeline),
            };

            var executor = new TransferExecutor(sources, new TransferOptions(target));

            // 空目录没有任何文件会顺带建出来，必须显式补（否则它只存在于索引里）。
            var dirsCreated = executor.EnsureDirectories(dirs.Select(d => d.Path));

            // 计时只包住"搬字节"这一段：索引交换、需求计算、落库都不算吞吐。
            var transferCpu = CpuMs();
            var allocBefore = GC.GetTotalAllocatedBytes(precise: false);
            var gen2Before = GC.CollectionCount(2);
            var transferClock = Stopwatch.StartNew();
            TransferReport report;
            try
            {
                report = await executor.ExecuteAsync(plan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 取消/暂停时胜方一个都没落盘，必须把败方从冲突副本名移回原名：
                // 否则原路径空着、内容只剩在 .sync-conflict 副本里，用户会以为文件丢了。
                // 回滚传 None —— 这个 ct 已经取消，再传它只会立刻抛。
                foreach (var pending in pendingConflicts)
                {
                    _ = await coordinator.RollbackAsync(pending, CancellationToken.None).ConfigureAwait(false);
                }

                throw;
            }

            transferClock.Stop();
            var transferMs = transferClock.ElapsedMilliseconds;
            var transferCpuMs = CpuMs() - transferCpu;

            // 分配量是"复制次数"的直接证词：每块一次 ByteString + 一次 ToByteArray，
            // 会让分配量达到负载的 2 倍以上（P2-15）。不报这个数，"要不要去掉复制"就只能靠猜。
            var allocMb = (GC.GetTotalAllocatedBytes(precise: false) - allocBefore) / (1024 * 1024);
            var gen2 = GC.CollectionCount(2) - gen2Before;

            // ── 冲突收尾：胜方真的落盘了才记账；否则把败方移回原名 ──
            var committedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var outcome in report.Files)
            {
                if (outcome.Committed)
                {
                    committedPaths.Add(outcome.Item.Path);
                }
            }

            var conflictCopies = new List<(ConflictOutcome Outcome, RemoteEntryWrite Write)>();
            var conflictsRolledBack = 0;
            foreach (var pending in pendingConflicts)
            {
                if (!committedPaths.Contains(pending.Path))
                {
                    if (await coordinator.RollbackAsync(pending, ct).ConfigureAwait(false))
                    {
                        conflictsRolledBack++;
                    }
                    else
                    {
                        conflictsFailed++;
                        ConsoleOut.Error(
                            $"冲突回滚失败：{pending.Path}（副本保留在 {pending.ConflictPath}）");
                    }

                    continue;
                }

                conflictCopies.Add((pending, coordinator.BuildConflictWrite(pending)));
            }

            // 冲突路径先收成集合：下面是"每个失败 × 每条冲突"的两层循环，
            // 用 Any(线性扫) 是 O(失败 × 冲突)，一次拉取里两者都能上千。
            var conflictPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in selection.Conflicts)
            {
                conflictPaths.Add(candidate.File.Path);
            }

            foreach (var failure in report.Failures)
            {
                if (failure.Path is not null && conflictPaths.Contains(failure.Path))
                {
                    ConsoleOut.Error($"冲突胜方传输失败：{failure.Path}（{failure.Status}）{failure.Detail}");
                }
            }

            // ── 删除：对端墓碑 + 本地有内容 + 本地没更新 → 删本地（先埋进版本库）──
            // 顺序在传输之后：删目录可能把刚建好的空目录去掉，反过来则会让"传进来的文件"落进一个已被删的父目录。
            // 之所以还要按"深→浅"排：目录只有在子项都删完之后才变空，浅的排前面就永远是 Deferred。
            var deletions = new List<string>(selection.Deletions);
            foreach (var dir in dirTombstones)
            {
                deletions.Add(dir.Path);
            }

            deletions.Sort(static (a, b) =>
            {
                var depth = Depth(b).CompareTo(Depth(a));
                return depth != 0 ? depth : string.CompareOrdinal(a, b);
            });

            var deleteReport = DeleteReport.Empty;
            var deleteDecision = DeleteDecision.Allow;

            if (deletions.Count > 0)
            {
                // 分母必须是**文件 + 目录**：删除清单里既有文件也有目录，
                // 只数文件会让"删 1 个文件 + 1 个空目录"在只剩 1 个文件时被判成"要删的比索引还多"（Reject）。
                var liveEntries = 0;
                foreach (var file in local.Files)
                {
                    if (!file.Row.Deleted)
                    {
                        liveEntries++;
                    }
                }

                foreach (var dir in local.Directories)
                {
                    if (!dir.Row.Deleted)
                    {
                        liveEntries++;
                    }
                }

                var guard = new DeleteGuard();
                if (request.AllowDeletes)
                {
                    // 显式放行 = 用户确认"这一批删这些"，批准随本轮消费掉。
                    guard.RecordApproval(folder.Id, deletions.Count);
                }

                deleteDecision = guard.Check(folder.Id, deletions.Count, liveEntries);
                var dryRun = deleteDecision != DeleteDecision.Allow;
                var deleter = new DeleteExecutor(
                    new DeleteOptions(target, identity.Id.Short, VersioningPolicy.Resolve(config.Versioning)));
                deleteReport = await deleter.ExecuteAsync(folder.Id, deletions, dryRun, ct).ConfigureAwait(false);

                if (dryRun)
                {
                    ConsoleOut.Error(
                        $"删除被保护拦住（{deleteDecision}）：待删 {deletions.Count} / 索引 {liveEntries} 条。" +
                        "确认无误后加 --allow-deletes 再跑一次。");
                }
            }

            // 落库：目录全部写（空目录也是内容），文件只写提交成功的那些，墓碑写"确实删掉的 + 已经不存在的"。
            var writes = new List<RemoteEntryWrite>(
                dirs.Count + report.CommittedCount + deleteReport.Items.Count + conflictCopies.Count);
            foreach (var dir in dirs)
            {
                writes.Add(new RemoteEntryWrite(dir.Path, EntryType.Directory, 0, dir.MtimeUtcTicks, dir.VersionBytes, false, []));
            }

            // 冲突副本与"胜方落到原路径"在同一个事务里提交：只落一半会让下一轮以为副本不存在。
            foreach (var (_, write) in conflictCopies)
            {
                writes.Add(write);
            }

            foreach (var outcome in report.Files)
            {
                if (!outcome.Committed)
                {
                    continue;
                }

                writes.Add(new RemoteEntryWrite(
                    outcome.Item.Path,
                    EntryType.File,
                    outcome.Item.Size,
                    outcome.Item.MtimeUtcTicks,
                    outcome.Item.VersionBytes,
                    false,
                    outcome.Item.Blocks));
            }

            var tombstonesWritten = 0;
            foreach (var outcome in deleteReport.Items)
            {
                // 只落"真删了"与"本来就没有"的：Deferred（目录非空）与 Failed 的条目**必须保持活行**，
                // 否则索引说它没了、磁盘上还在，下一轮就会把它当"新增"再推回去。
                if (outcome.Status is not (DeleteStatus.Deleted or DeleteStatus.Missing))
                {
                    continue;
                }

                if (!tombstoneWrites.TryGetValue(outcome.Path, out var tombstone))
                {
                    continue;
                }

                writes.Add(new RemoteEntryWrite(outcome.Path, tombstone.Type, 0, 0, tombstone.Version, true, []));
                tombstonesWritten++;
            }

            var applied = await store.ApplyRemoteAsync(folder.Id, folder.RootEntryId, writes, ct).ConfigureAwait(false);

            // 冲突行在索引事务之后写：宁可少一条 UI 记录，也不要出现"记了冲突但副本没入库"。
            var conflictsRecorded = 0;
            var conflictIds = new List<long>(conflictCopies.Count);
            foreach (var (outcome, _) in conflictCopies)
            {
                try
                {
                    conflictIds.Add(await coordinator.RecordAsync(outcome, ct).ConfigureAwait(false));
                    conflictsRecorded++;
                }
                catch (StorageException ex)
                {
                    conflictsFailed++;
                    ConsoleOut.Error($"冲突记录失败：{outcome.Path}（{ex.Message}）");
                }
            }

            // 传完就关：读循环的循环条件是"连接 Active"，不主动关就要一直等对端先断。
            await connection.DisposeAsync().ConfigureAwait(false);
            await loop.ConfigureAwait(false);

            foreach (var failure in report.Failures)
            {
                ConsoleOut.Error($"失败：{failure.Path}（{failure.Status}）{failure.Detail}");
            }

            foreach (var failure in deleteReport.Failures)
            {
                ConsoleOut.Error($"取消失败：{failure.Path}（{failure.Status}）{failure.Detail}");
            }

            if (request.Json)
            {
                var backedUp = 0;
                foreach (var item in deleteReport.Items)
                {
                    if (item.BackupPath is not null)
                    {
                        backedUp++;
                    }
                }

                var blockedDeletes = deleteDecision == DeleteDecision.Allow ? 0 : deletions.Count;

                ConsoleOut.Line(
                    $"{{\"peer\":\"{Esc(connection.PeerId.ToBase32())}\",\"folder\":\"{Esc(folder.Id)}\"," +
                    $"\"remote\":{liveRemoteFiles},\"remoteDirs\":{dirs.Count},\"tombstones\":{remoteTombstones}," +
                    $"\"need\":{selection.Tally.All + selection.Tally.Partial},\"none\":{selection.Tally.None}," +
                    $"\"conflicts\":{selection.Conflicts.Count},\"conflictCopies\":{conflictCopies.Count}," +
                    $"\"conflictDeferred\":{conflictsDeferred},\"conflictRolledBack\":{conflictsRolledBack}," +
                    $"\"conflictRecords\":{conflictsRecorded},\"conflictFailed\":{conflictsFailed}," +
                    $"\"conflictIds\":[{string.Join(',', conflictIds)}]," +
                    $"\"files\":{report.CommittedCount},\"blocks\":{report.Blocks},\"bytes\":{report.Bytes},\"dirs\":{dirsCreated}," +
                    $"\"failed\":{report.Failures.Count}," +
                    $"\"added\":{applied.Added},\"updated\":{applied.Updated},\"unchanged\":{applied.Unchanged}," +
                    $"\"deleted\":{deleteReport.Deleted},\"wouldDelete\":{deleteReport.WouldDelete}," +
                    $"\"blockedDeletes\":{blockedDeletes},\"backedUp\":{backedUp},\"deferred\":{deleteReport.Deferred}," +
                    $"\"tombstonesWritten\":{tombstonesWritten}," +
                    $"\"transferMs\":{transferMs},\"cpuMs\":{transferCpuMs}," +
                    $"\"flushMs\":{executor.FlushMs},\"allocMb\":{allocMb},\"gen2\":{gen2}}}");
                return report.Failures.Count == 0 && deleteReport.Failed == 0 && conflictsFailed == 0 ? 0 : 7;
            }

            ConsoleOut.Line($"传输：文件 {report.CommittedCount}，块 {report.Blocks}，字节 {report.Bytes}，失败 {report.Failures.Count}");
            ConsoleOut.Line($"耗时：{transferMs} ms（CPU {transferCpuMs} ms）");
            ConsoleOut.Line($"落库：新增 {applied.Added}，更新 {applied.Updated}，未变 {applied.Unchanged}");
            if (selection.Conflicts.Count > 0)
            {
                ConsoleOut.Line(
                    $"冲突：检测 {selection.Conflicts.Count}，保留副本 {conflictCopies.Count}，" +
                    $"记录 {conflictsRecorded}，挂起 {conflictsDeferred}，回滚 {conflictsRolledBack}，失败 {conflictsFailed}");
            }

            if (deletions.Count > 0)
            {
                ConsoleOut.Line(
                    $"删除：已删 {deleteReport.Deleted}，预演 {deleteReport.WouldDelete}，挂起 {deleteReport.Deferred}，" +
                    $"失败 {deleteReport.Failed}，墓碑入库 {tombstonesWritten}");
            }

            return report.Failures.Count == 0 && deleteReport.Failed == 0 && conflictsFailed == 0 ? 0 : 7;
        }
        catch (StorageException ex)
        {
            ConsoleOut.Error($"索引失败：{ex.Message}");
            return 4;
        }
    }

    /// <summary>
    /// 把"用户确认这个路径已删除"写成墓碑（<c>--delete</c>）。
    ///
    /// 与扫描的分工：扫描**永远不写墓碑** —— 全量扫描分不清"真删了"和"这个子目录没读权限"，
    /// 一次 ACL 故障就会变成"全盘删除同步到所有设备"。所以删除意图必须由显式动作确认：
    /// 本命令（CLI）、UI 的"解决冲突/确认删除"、或 USN（`SCAN-M02`，可靠来源）。
    ///
    /// 它要求**磁盘上确实已经没有这个路径**：还在就拒绝。反过来（磁盘有、索引没有）才是"新增"，
    /// 应该走扫描。两条路混在一起，会出现"我把文件误删了"和"我误把索引删了"分不清的局面。
    /// </summary>
    public static async Task<int> DeleteAsync(PeerDeleteRequest request, CancellationToken ct)
    {
        Span<char> scratch = stackalloc char[PathGuard.MaxTotalChars];
        if (!PathGuard.TryNormalize(request.RelativePath, scratch, out var written) || written == 0)
        {
            ConsoleOut.Error($"路径非法：{PathGuard.SanitizeForLog(request.RelativePath)}");
            return 2;
        }

        var relative = scratch[..written].ToString();

        var (db, config, code) = await TryOpenStoreAsync(request.DbPath, request.ConfigPath).ConfigureAwait(false);
        if (code != 0)
        {
            return code;
        }

        try
        {
            using var store = IndexStore.Open(db);
            store.Migrate();

            var folder = await ResolveFolderAsync(store, config, request.FolderId, request.Path).ConfigureAwait(false);
            if (folder is null)
            {
                ConsoleOut.Error("找不到同步根：给 --folder <id> 或 --path <目录>");
                return 2;
            }

            // receiveOnly 的本地删除只影响本机视图，写墓碑等于把"镜像副本删了文件"当成事实外传。
            // 拒绝写墓碑的同时不改磁盘：用户仍可本地删，下一轮同步会按源恢复。
            var mode = ResolveMode(config, folder.Id);
            if (!mode.AllowsSend())
            {
                ConsoleOut.Error(
                    $"同步根 {folder.Id} 是 receiveOnly：删除意图不外传（--delete 已拒绝，未写墓碑）");
                return 2;
            }

            // 权威轴的同一道闸：mirror/backup 的从端不传播删除，防"本地误删被同步成事实"。
            // 与方向轴分开判，是为了让报错能说清是哪一条挡住的 —— 两者常常同时成立，但修法不同。
            var authority = ResolveAuthority(config, folder.Id);
            _ = Authority.TryParseDevice(config.Device.Id, out var selfDevice);
            if (!Authority.AllowDelete(authority, selfDevice))
            {
                ConsoleOut.Error(
                    $"同步根 {folder.Id} 的 authority={authority.ToConfigString()} 且本机不是主端：" +
                    "删除意图不外传（--delete 已拒绝，未写墓碑）");
                return 2;
            }

            var snapshot = await IndexSnapshot.BuildAsync(store, folder, provider: null, ct).ConfigureAwait(false);

            var full = PathGuard.Join(folder.LocalPath, relative);
            if (File.Exists(full) || Directory.Exists(full))
            {
                ConsoleOut.Error($"磁盘上仍然存在：{PathGuard.SanitizeForLog(relative)}（本命令只确认已经发生的删除）");
                return 8;
            }

            using var identity = DeviceIdentity.LoadOrCreate(IdentityPath(request.ConfigPath));

            long entryId;
            var kind = "file";
            var writtenCount = 0;

            if (snapshot.TryGetFile(relative, out var file))
            {
                entryId = file.Row.Id;
                var bumped = FileVersion.TryDecode(file.Row.Version, out var version)
                    ? FileVersion.Encode(new FileVersion(version.Vector.Increment(identity.Id.Short), version.MtimeUtcTicks))
                    : FileVersion.Encode(new FileVersion(VersionVector.Empty, 0));

                if (!await store.MarkDeletedAsync(entryId, bumped, ct).ConfigureAwait(false))
                {
                    ConsoleOut.Error("这条已经是墓碑（幂等：没有新墓碑要写）");
                    return 0;
                }

                writtenCount = 1;
            }
            else if (snapshot.TryGetDirectory(relative, out var dir))
            {
                // 目录必须整棵子树写墓碑：只写目录行的话，子行还"活着"，
                // 下一轮会被当成"新增"推回来 —— 表现成删除的目录里文件一个个自己长回来。
                entryId = dir.Row.Id;
                kind = "dir";
                writtenCount = await store.MarkDeletedSubtreeAsync(entryId, identity.Id.Short, ct).ConfigureAwait(false);
            }
            else
            {
                ConsoleOut.Error($"索引里没有这条：{PathGuard.SanitizeForLog(relative)}");
                return 3;
            }

            var tombstones = await store.CountTombstonesAsync(folder.Id, ct).ConfigureAwait(false);

            if (request.Json)
            {
                ConsoleOut.Line(
                    $"{{\"folder\":\"{Esc(folder.Id)}\",\"path\":\"{Esc(relative)}\",\"kind\":\"{kind}\"," +
                    $"\"written\":{writtenCount},\"tombstones\":{tombstones}}}");
            }
            else
            {
                ConsoleOut.Line($"已写墓碑：{relative}（{kind}×{writtenCount}）；文件夹 {folder.Id} 现有墓碑 {tombstones} 条");
            }

            return 0;
        }
        catch (StorageException ex)
        {
            ConsoleOut.Error($"索引失败：{ex.Message}");
            return 4;
        }
    }

    /// <summary>
    /// 冲突裁决（<c>--resolve-conflict</c>）：只走 CLI（PR3-04），Web/IPC 不暴露写入口。
    /// 冲突不存在或已裁决 → exit 3（"状态已变，请刷新"，不是"参数错"）。
    /// </summary>
    public static async Task<int> ResolveConflictAsync(PeerResolveRequest request, CancellationToken ct)
    {
        var choice = request.Choice.ToLowerInvariant() switch
        {
            "local" => ConflictChoice.KeepLocal,
            "remote" => ConflictChoice.KeepRemote,
            "both" => ConflictChoice.KeepBoth,
            _ => (ConflictChoice?)null,
        };

        if (choice is null)
        {
            ConsoleOut.Error($"--choice 只能是 local / remote / both，实得：{request.Choice}");
            return 2;
        }

        var (db, config, code) = await TryOpenStoreAsync(request.DbPath, request.ConfigPath).ConfigureAwait(false);
        if (code != 0)
        {
            return code;
        }

        try
        {
            using var store = IndexStore.Open(db);
            store.Migrate();
            using var identity = DeviceIdentity.LoadOrCreate(IdentityPath(request.ConfigPath));

            var commands = new ConflictCommands(
                store,
                identity.Id.Short,
                versionStrategy: VersioningPolicy.Resolve(config.Versioning));
            var resolved = await commands.ResolveAsync(request.ConflictId, choice.Value, ct).ConfigureAwait(false);

            if (request.Json)
            {
                ConsoleOut.Line(
                    $"{{\"id\":{request.ConflictId},\"choice\":\"{Esc(choice.Value.ToString())}\"," +
                    $"\"resolved\":{(resolved ? "true" : "false")}}}");
            }
            else
            {
                ConsoleOut.Line(resolved
                    ? $"冲突 {request.ConflictId} 已按 {choice.Value} 裁决"
                    : $"冲突 {request.ConflictId} 不存在或已裁决（状态已变，请刷新）");
            }

            return resolved ? 0 : 3;
        }
        catch (StorageException ex)
        {
            ConsoleOut.Error($"索引失败：{ex.Message}");
            return 4;
        }
    }

    /// <summary>
    /// 一次块请求的应答。**<see cref="Payload"/> 的所有权随返回值交出**：
    /// 调用方把它交给 <c>PeerConnection.SendBlockAsync</c>，自己不再 Dispose。
    /// 给不出数据时 <see cref="Payload"/> 为 <c>null</c>，此时帧里只有 44 B 前缀 + 版本。
    /// </summary>
    private readonly record struct BlockReply(BlockFrameHeader Header, BlockPayload? Payload);

    /// <summary>应答一个块请求。任何"给不出"都转成 <c>Status=Unavailable</c> + 当前版本，绝不抛。</summary>
    private static async ValueTask<BlockReply> HandleBlockAsync(
        IndexSnapshot snapshot,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        BlockRequest request;
        try
        {
            request = BlockRequest.Parser.ParseFrom(payload.Span);
        }
        catch (InvalidProtocolBufferException)
        {
            return ErrorBlock(0, default);
        }

        if (!snapshot.TryGetFile(request.Path, out var file))
        {
            return UnavailableBlock(request.Id, default);
        }

        var version = (ReadOnlyMemory<byte>)file.Row.Version;

        if (file.Map.IsMissing || file.Map.IsLocked)
        {
            // 文件现在读不到（被独占/刚被删）：这不是"索引过期"，但也不能假装成功。
            if (HostDiagnostics.Log.IsEnabled(LogLevel.Warn))
            {
                HostDiagnostics.Log.Log(
                    LogEvents.BlockLocked,
                    LogLevel.Warn,
                    $"块 #{request.BlockIdx} 现在读不到（{(file.Map.IsMissing ? "已消失" : "被独占")}），回「暂不可提供」",
                    [
                        new LogField("relPathHash", FileSync.Core.Diagnostics.Redaction.HashPath(request.Path)),
                        new LogField("blockIndex", request.BlockIdx),
                        new LogField("reason", file.Map.IsMissing ? "missing" : "locked"),
                    ]);
            }

            return ErrorBlock(request.Id, version);
        }

        if (request.BlockIdx < 0 || request.BlockIdx >= file.Map.Blocks.Count)
        {
            return UnavailableBlock(request.Id, version);
        }

        var block = file.Map.Blocks[request.BlockIdx];
        if (request.Hash.Length == BlockHash.SizeBytes && BlockHash.From(request.Hash.Span) != block.Hash)
        {
            // 请求方按它手里的块表要块，而我们的块表已经不是那张 → 让它重取索引。
            return UnavailableBlock(request.Id, version);
        }

        BlockReadResult read;
        try
        {
            read = await BlockReader
                .ReadAsync(snapshot.GetFullPath(file), block.Offset, block.Size, block.Hash, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 文件刚被删/被独占/磁盘出错：回"这块现在给不了"让对端重取索引，
            // 不能让异常冒到读循环把整条连接断掉、拖垮整轮传输。
            return ErrorBlock(request.Id, version);
        }

        switch (read.Status)
        {
            case BlockReadStatus.Ok:
                var blockPayload = read.Payload!;
                try
                {
                    // 这里没有任何复制机：header 是值类型，数据仍归 blockPayload 的池化数组。
                    // 复制发生在写泵的 "读盘缓冲 → 管道段" 那一次，而不是这里。
                    return new BlockReply(
                        new BlockFrameHeader
                        {
                            RequestId = request.Id,
                            Hash = block.Hash,
                            Size = blockPayload.Length,
                            Status = BlockFrameStatus.Ok,
                            LastOfFile = request.BlockIdx == file.Map.Blocks.Count - 1,
                        },
                        blockPayload);
                }
                catch
                {
                    // 构造 header 抛异常时所有权还没交出去，必须由这里归还 ——
                    // 但**不能用 finally**：成功路径的所有权已经转移到返回值上了。
                    blockPayload.Dispose();
                    throw;
                }

            case BlockReadStatus.Mismatch:
            case BlockReadStatus.OutOfRange:
                return UnavailableBlock(request.Id, version);

            default:
                return ErrorBlock(request.Id, version);
        }
    }

    private static BlockReply UnavailableBlock(uint id, ReadOnlyMemory<byte> version) =>
        new(new BlockFrameHeader
        {
            RequestId = id,
            Status = BlockFrameStatus.Unavailable,
            CurrentVersion = version,
        }, null);

    private static BlockReply ErrorBlock(uint id, ReadOnlyMemory<byte> version) =>
        new(new BlockFrameHeader
        {
            RequestId = id,
            Status = BlockFrameStatus.Error,
            CurrentVersion = version,
        }, null);

    private static async ValueTask<int> SendIndexAsync(
        PeerConnection connection,
        IndexSnapshot snapshot,
        ulong snapshotSeq,
        CancellationToken ct)
    {
        var total = snapshot.Directories.Count + snapshot.Files.Count;

        // 两趟：切批按字节，但 batch_count 必须先写进每一批的帧头，所以"切几批"必须在发第一帧之前定下来。
        // 尺寸一律问 protobuf 的 CalculateSize()，不自己估 —— 估算就是"按条数切"的老问题。
        //
        // 第 1 趟**只量尺寸，构造完立即丢弃**：峰值内存从"全部条目"降到"一条"。
        // 100 万文件时这不是优化，是"能不能跑"的区别（全量物化是数百 MB）。
        // 代价是构造两遍（纯 CPU、不碰磁盘），换来内存与规模解耦。
        var sizes = new int[total];
        var degraded = 0;
        for (var i = 0; i < total; i++)
        {
            sizes[i] = BuildEntry(snapshot, i, ref degraded).CalculateSize();
        }

        if (degraded > 0)
        {
            // 不静默：对端只会看到这些条目 Invalid（当成"暂时给不了数据"），
            // 根因（单条块表超过预算）只有这里能解释。
            ConsoleOut.Error(
                $"索引：{degraded} 个条目单条超过 {MaxIndexBatchBytes} B，已降级为\"无块表 + Invalid\"");
        }

        var spans = PlanBatches(sizes, MaxIndexBatchBytes, MaxEntriesPerBatch);
        var indexId = ByteString.CopyFrom(snapshot.FolderId.Length == 0 ? [] : System.Text.Encoding.UTF8.GetBytes(snapshot.FolderId));

        for (var batch = 0; batch < spans.Count; batch++)
        {
            var (from, count) = spans[batch];
            var message = new IndexMessage
            {
                Folder = snapshot.FolderId,
                IndexId = indexId,
                Full = true,
                Batch = (uint)batch,
                BatchCount = (uint)spans.Count,
                SnapshotSeq = snapshotSeq,
            };

            // 第 2 趟：只构造这一批，发完就丢。降级计数在第 1 趟已经报过，这里不再重复。
            var ignored = 0;
            for (var i = from; i < from + count; i++)
            {
                message.Entries.Add(BuildEntry(snapshot, i, ref ignored));
            }

            if (!await connection.SendAsync(message, ct).ConfigureAwait(false))
            {
                return batch;
            }
        }

        return spans.Count;
    }

    /// <summary>
    /// 构造第 <paramref name="index"/> 条线上条目：**目录在前、文件在后**（接收侧按父先于子的顺序落库）。
    /// 单条超预算时**降级这一条**（摘块表 + 标 Invalid），而不是让它独占一批 ——
    /// 独占一批仍然装不进帧，等于换一种方式拖垮整个索引。
    /// </summary>
    private static WireFileEntry BuildEntry(IndexSnapshot snapshot, int index, ref int degraded)
    {
        var entry = index < snapshot.Directories.Count
            ? ToWireEntry(snapshot.Directories[index])
            : ToWireEntry(snapshot.Files[index - snapshot.Directories.Count]);

        if (entry.CalculateSize() > MaxIndexBatchBytes)
        {
            ShrinkEntry(entry);
            degraded++;
        }

        return entry;
    }

    /// <summary>
    /// 把每条的字节数切成若干批：累计到 <paramref name="byteBudget"/>（或条数上限）就断开。
    /// **空输入也返回一批**（<c>(0,0)</c>）：接收方按 <c>batch_count</c> 等齐，发 0 批会让它一直等。
    /// </summary>
    internal static List<(int From, int Count)> PlanBatches(IReadOnlyList<int> sizes, int byteBudget, int maxEntries)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteBudget);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);

        var spans = new List<(int From, int Count)>();
        var from = 0;
        var bytes = 0;
        var count = 0;

        for (var i = 0; i < sizes.Count; i++)
        {
            if (count > 0 && (bytes + sizes[i] > byteBudget || count >= maxEntries))
            {
                spans.Add((from, count));
                from = i;
                bytes = 0;
                count = 0;
            }

            bytes += sizes[i];
            count++;
        }

        spans.Add((from, count));
        return spans;
    }

    /// <summary>摘掉块表并标 Invalid，让对端按"暂时给不了数据"处理。墓碑不动（它本来就没有块表）。</summary>
    internal static void ShrinkEntry(WireFileEntry entry)
    {
        entry.Blocks.Clear();
        if (!entry.Deleted)
        {
            entry.BlockSize = 0;
            entry.Invalid = true;
        }
    }

    private static WireFileEntry ToWireEntry(SnapshotDir dir) => new()
    {
        Path = dir.Path,
        Type = EntryType.Directory,
        Version = ByteString.CopyFrom(dir.Row.Version),
        MtimeUtc = ToUnixSeconds(dir.Row.MtimeUtc),
        MtimeNs = ToNanos(dir.Row.MtimeUtc),
        BlockSize = (uint)Math.Max(0, dir.Row.BlockSize),
        Deleted = dir.Row.Deleted,
    };

    private static WireFileEntry ToWireEntry(SnapshotFile file)
    {
        var proto = new WireFileEntry
        {
            Path = file.Path,
            Type = EntryType.File,
            Size = file.Row.Size,
            Version = ByteString.CopyFrom(file.Row.Version),
            MtimeUtc = ToUnixSeconds(file.Row.MtimeUtc),
            MtimeNs = ToNanos(file.Row.MtimeUtc),

            // 墓碑既没有块表也不"不可读"：把墓碑标成 Invalid 会让对端按"暂不可提供数据"处理，
            // 于是删除被降级成 DEFER，永远走不到删除那一步。
            //
            // Changing（读的过程中被改）也必须算 Invalid：它有 Size 但没有块表，
            // 不标 Invalid 就等于告诉对端"这个文件是空的"，对端会拉 0 块并提交空文件。
            Invalid = !file.Row.Deleted && file.Map.IsUnusable,
            BlockSize = file.Row.Deleted ? 0 : (uint)Math.Max(0, file.Map.CdcVersion),
            FileId = file.Row.FsFileId is { Length: FsFileIdCodec.Size } raw ? FsFileIdCodec.Unpack(raw) : 0,
            Deleted = file.Row.Deleted,
        };

        foreach (var block in file.Map.Blocks)
        {
            proto.Blocks.Add(new Block
            {
                Offset = block.Offset,
                Size = block.Size,
                Hash = ByteString.CopyFrom(ToArray(block.Hash)),
            });
        }

        return proto;
    }

    /// <summary>
    /// 把索引快照折成需求计算用的只读视图。共享给同步计划（<c>DaemonData.PlanAsync</c>）——
    /// 两份实现迟早漂移，而漂移的后果是"计划说要拉、实际判定成跳过"。
    ///
    /// <c>Unreadable</c> 恒为 false：它是扫描期的状态，不落库。所以计划看不出"暂时读不到"，
    /// 那一层由失败项表负责（UI 上是另一栏），不要在这里假装知道。
    /// </summary>
    internal static LocalIndexView BuildLocalView(IndexSnapshot local)
    {
        var entries = new Dictionary<string, LocalEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in local.Files)
        {
            if (!FileVersion.TryDecode(file.Row.Version, out var version))
            {
                continue;
            }

            entries[file.Path] = new LocalEntry(version, file.Row.Deleted, Unreadable: false, []);
        }

        return new LocalIndexView(entries, new HashSet<BlockHash>());
    }

    /// <summary>把 --folder / --path 解析成一个同步根；库里没有就按配置补建根条目。</summary>
    internal static async ValueTask<FolderRow?> ResolveFolderAsync(
        IndexStore store,
        AppConfig config,
        string? folderId,
        string? path)
    {
        var folders = new FolderStore(store);
        var byId = string.IsNullOrWhiteSpace(folderId) ? null : FirstNonEmpty(folderId);
        var byPath = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);

        foreach (var row in await folders.ListAsync(CancellationToken.None).ConfigureAwait(false))
        {
            if (byId is not null && string.Equals(row.Id, byId, StringComparison.OrdinalIgnoreCase))
            {
                return row;
            }

            if (byPath is not null && PathsEqual(row.LocalPath, byPath))
            {
                return row;
            }
        }

        // 配置里有、库里还没有（没扫过）→ 现在补建根条目，让 --serve 能先于 --scan 使用。
        var section = config.Folders.FirstOrDefault(f =>
            (byId is not null && string.Equals(f.Id, byId, StringComparison.OrdinalIgnoreCase))
            || (byPath is not null && PathsEqual(f.Path, byPath)));

        if (section is null)
        {
            return null;
        }

        return await folders.UpsertAsync(
            section.Id,
            string.IsNullOrWhiteSpace(section.Label) ? section.Id : section.Label,
            Path.GetFullPath(section.Path),
            type: 0,
            blockPolicy: 0,
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>读配置 + 解析索引库路径。配置坏了就返回退出码 5，不在这里抛。</summary>
    internal static async ValueTask<(string Db, AppConfig Config, int ExitCode)> TryOpenStoreAsync(
        string? dbPath,
        string? configPath)
    {
        try
        {
            var path = string.IsNullOrWhiteSpace(configPath) ? ConfigLoader.DefaultPath : configPath;
            var config = await ConfigLoader.LoadAsync(path, CancellationToken.None).ConfigureAwait(false);
            var db = string.IsNullOrWhiteSpace(dbPath) ? ConfigLoader.ResolveDbPath(config, path) : Path.GetFullPath(dbPath);
            var directory = Path.GetDirectoryName(db);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            return (db, config, 0);
        }
        catch (ConfigException ex)
        {
            ConsoleOut.Error($"配置无效（{ex.Code}）：{ex.Message}");
            return (string.Empty, ConfigLoader.CreateDefault(), 5);
        }
    }

    /// <summary>
    /// 解析 <c>--bind</c>。空 = 回环（默认）。
    ///
    /// **写错的地址必须报错，不能静默回落回环**：以前 <c>--bind 0.0.0.0.0</c>（多打一段）
    /// 会被当成回环，于是"以为发布了、其实只有本机能连"，排查时没人会想到是 bind 写错。
    /// </summary>
    private static bool TryParseBind(string? bind, out IPAddress address, out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(bind))
        {
            address = IPAddress.Loopback;
            return true;
        }

        if (IPAddress.TryParse(bind, out var parsed))
        {
            address = parsed;
            return true;
        }

        address = IPAddress.Loopback;
        error = $"无法解析 --bind 地址：{bind}（要一个 IP，例如 127.0.0.1 / 0.0.0.0 / 192.168.1.10）";
        return false;
    }

    private static bool TryParsePeer(string text, out DeviceId id) => DeviceId.TryParse(text, out id);

    /// <summary>
    /// 解析对端回的 <c>Close</c>。解析失败也照样算"被拒了"——拒绝这件事已经成立，
    /// 不该因为理由取不到就退化成"超时"。返回一条 Code=0 的占位并说清情况。
    /// </summary>
    private static Close TryParseClose(ReadOnlySpan<byte> payload)
    {
        try
        {
            return Close.Parser.ParseFrom(payload);
        }
        catch (InvalidProtocolBufferException)
        {
            return new Close { Code = 0, Reason = "对端拒绝，但拒绝原因无法解析" };
        }
    }

    /// <summary>
    /// 设备私钥/证书的落盘位置：**跟着配置文件走**，而不是全局固定一个。
    /// 理由是同一台机器上跑两个"设备"（门禁用例、演示）时必须有两份身份 ——
    /// 共用一份会让两个进程的 <c>DeviceId</c> 相同，版本向量的键就退化成"我和我自己"。
    /// </summary>
    internal static string IdentityPath(string? configPath)
    {
        var directory = string.IsNullOrWhiteSpace(configPath)
            ? ConfigLoader.DefaultDirectory
            : Path.GetDirectoryName(Path.GetFullPath(configPath));

        return Path.Combine(string.IsNullOrEmpty(directory) ? ConfigLoader.DefaultDirectory : directory, "device.pfx");
    }

    internal static byte[] ToArray(BlockHash hash)
    {
        var bytes = new byte[BlockHash.SizeBytes];
        hash.WriteTo(bytes);
        return bytes;
    }

    private static long ToUnixSeconds(long utcTicks) => (utcTicks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond;

    private static int ToNanos(long utcTicks) =>
        (int)(((utcTicks - DateTime.UnixEpoch.Ticks) % TimeSpan.TicksPerSecond) * 100);

    internal static long ToTicks(long unixSeconds, int nanos) =>
        DateTime.UnixEpoch.Ticks + (unixSeconds * TimeSpan.TicksPerSecond) + (nanos / 100);

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd('\\', '/'),
                Path.GetFullPath(right).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// 配置里找不到同步根时按 sendReceive：临时目录 / <c>--pull</c> 首次建立的根没有配置条目，
    /// 不能因此把通道关死。配置里写了非法值则走不到这里（ConfigLoader 已经判错）。
    /// </summary>
    private static FolderMode ResolveMode(AppConfig config, string folderId) =>
        config.Folders.FirstOrDefault(f => string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase)) is { } section
        && FolderModes.TryParse(section.Mode, out var mode)
            ? mode
            : FolderMode.SendReceive;

    /// <summary>
    /// 读同步根的权威策略（与 <see cref="ResolveMode"/> 是两条轴，ADR-023）。
    /// <see cref="ConfigLoader.Normalize"/> 已经判过合法性，这里只做取值；
    /// 取不到（没有该 folder / 老配置没有该字段）就是 <c>peer</c> —— 与"默认无主"一致。
    /// </summary>
    private static AuthorityPolicy ResolveAuthority(AppConfig config, string folderId)
    {
        if (config.Folders.FirstOrDefault(f => string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase)) is not { } section)
        {
            return AuthorityPolicy.Peer;
        }

        return Authority.Parse(section.Authority, section.Primary, out var policy) ? policy : AuthorityPolicy.Peer;
    }

    // 共享策略的解析只有一份：ServeAccess.Resolve（启动与热重载共用）。
    // 这里原本有一份私有拷贝，两份写法迟早漂移成"启动时按一份算、重载后按另一份算"。

    /// <summary>
    /// 拒绝一次连接：先回一条 <c>Close</c>，再让调用方关掉它。
    ///
    /// 必须回帧 —— 不回的话对端要等满 15 秒索引超时，然后显示"对端没有推送索引
    /// （文件夹为空，或对端未运行 --serve）"，这句话会把用户引到完全错误的方向上。
    /// </summary>
    private static async Task DenyShareAsync(
        PeerConnection connection,
        string folderId,
        ShareDecision decision,
        CancellationToken ct)
    {
        var peer = connection.PeerId.ToBase32();
        var shortId = peer.Length >= 16 ? peer[..16] : peer;

        try
        {
            await connection.SendAsync(
                new Close { Code = DenyCloseCode, Reason = decision.ReasonText },
                ct).ConfigureAwait(false);
        }
        catch
        {
            // 对端可能在收到 Close 前就断了：拒绝这件事已经成立，不能因为发不出去就改判。
        }

        // 终端/日志说真话：ReasonText 对 NotInWhitelist 与 NoTrustedDevices 都说"没共享"
        // （不给对端反推白名单的口子），但本机必须能区分"关掉了"与"配了却没人可授权"。
        ConsoleOut.Line($"拒绝 {shortId}…：{decision.LocalReasonText}");

        // 本机也要留下证词：安全事件只在对面显示是不够的，事后无从回溯"谁试过看什么"。
        if (HostDiagnostics.Log.IsEnabled(LogLevel.Warn))
        {
            HostDiagnostics.Log.Log(
                LogEvents.ShareDenied,
                LogLevel.Warn,
                $"共享授权拒绝：设备 {shortId} 访问 {folderId} 被拒（{decision.Reason}）",
                [
                    new LogField("peer", shortId),
                    new LogField("folder", folderId),
                    new LogField("reason", decision.Reason.ToString()),
                ]);
        }
    }

    /// <summary>
    /// 把"这个目录以什么权限开放"告诉对端（<c>ClusterConfig</c> 帧，在索引之前发）。
    /// 对端不需要这个帧也能工作（旧版本会忽略它），但有了它，界面才能显示
    /// "只读（对端授权）"而不是让用户猜自己能做什么。
    /// </summary>
    private static async Task AdvertiseShareAsync(
        PeerConnection connection,
        FolderRow folder,
        ShareDecision decision,
        DeviceIdentity identity,
        CancellationToken ct)
    {
        var advertised = new ClusterConfig { DeviceId = identity.DisplayId };
        advertised.Folders.Add(new FolderConfig
        {
            Folder = folder.Id,
            Label = string.IsNullOrWhiteSpace(folder.Label) ? folder.Id : folder.Label,
            Access = (uint)decision.Level,
        });

        await connection.SendAsync(advertised, ct).ConfigureAwait(false);
    }

    /// <summary>拒绝连接时用的 <c>Close.code</c>。协议里它只是"连接级原因"，与 HTTP 无关，
    /// 取 403 纯粹是好认。</summary>
    private const uint DenyCloseCode = 403;

    private static string DeriveFolderId(string fullPath)
    {
        var trimmed = fullPath.TrimEnd('\\', '/');
        var leaf = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(leaf))
        {
            leaf = trimmed.Length >= 2 ? trimmed[..2] : "root";
        }

        var chars = leaf.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? char.ToLowerInvariant(c) : '-').ToArray();
        return "folder-" + new string(chars).Trim('-');
    }

    private static string Esc(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>路径深度 = '/' 的个数。删除排序用它把子项排在父目录之前。</summary>
    private static int Depth(string path)
    {
        var depth = 0;
        foreach (var c in path)
        {
            if (c == '/')
            {
                depth++;
            }
        }

        return depth;
    }

    /// <summary>取相对路径的最后一段；两侧必须是同一逻辑文件的同一个名字。</summary>
    private static string LastSegment(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }
}

/// <summary>`--serve` 的参数。</summary>
internal sealed record PeerServeRequest(
    string? DbPath,
    string? ConfigPath,
    string? FolderId,
    string? Path,
    int Port,
    string? Bind,
    string? IdFile,
    bool Once,

    /// <summary>
    /// 显式允许未配对设备读取（等价于配置里的 <c>share.allowUnpaired=true</c>）。
    /// 只有临时发布与门禁会打开它；默认关闭是安全默认。
    /// </summary>
    bool AllowUnpaired = false,

    /// <summary>
    /// 第二把锁：<c>--bind</c> 非回环 **且** 允许未配对设备时，必须再加这一个开关。
    ///
    /// 两个开关单独都能解释（"在局域网上发布给我朋友的机器" / "临时不校验设备"），
    /// 叠在一起却是"任何能连上这个端口的人都能读整个目录"。这种组合不能靠
    /// 用户在脑子里推演，必须再要一次明确的"我知道后果"。
    /// </summary>
    bool AllowPublic = false);

/// <summary>`--pull` 的参数。</summary>
internal sealed record PeerPullRequest(
    string Host,
    int Port,
    string PeerId,
    string Into,
    string? FolderId,
    string? Label,
    string? DbPath,
    string? ConfigPath,
    int LimitKbps,
    bool Json,
    bool AllowDeletes = false,
    bool Watch = false,
    int IntervalSeconds = 2);

/// <summary>`--delete` 的参数：把"用户确认这个路径已删除"变成一条墓碑。</summary>
internal sealed record PeerDeleteRequest(
    string RelativePath,
    string? FolderId,
    string? Path,
    string? DbPath,
    string? ConfigPath,
    bool Json);

/// <summary>`--resolve-conflict` 的参数。选择用字符串接住，非法值在命令层统一报参数错。</summary>
internal sealed record PeerResolveRequest(
    long ConflictId,
    string Choice,
    string? DbPath,
    string? ConfigPath,
    bool Json);

/// <summary>
/// 收索引的收件箱：按 <c>batch_count</c> 收齐才放行。
/// 少一批也不能算完 —— "少一批"和"那些文件不存在"在下游看起来完全一样。
/// </summary>
internal sealed class IndexInbox
{
    /// <summary>
    /// 一次索引交换默认最多收多少字节。
    ///
    /// 这不是"安全上限"，而是**把 OOM 换成一句人能看懂的话**：对端是已配对设备，但
    /// "已配对"不等于"不会推一份坏索引"——对端有 bug、误共享了整个盘、索引里有几百万条，
    /// 都会让这里无限累积。1 GiB 约等于 500 万条中等条目，正常库连 100 MiB 都到不了。
    /// </summary>
    private const long DefaultMaxBytes = 1L << 30;

    private readonly Dictionary<uint, IndexMessage> _batches = [];
    private readonly long _maxBytes;
    private uint _expected = 1;
    private long _receivedBytes;
    private bool _overflowed;

    /// <summary><paramref name="maxBytes"/> 只给自检用：真实调用一律用默认值。</summary>
    public IndexInbox(long maxBytes = DefaultMaxBytes)
    {
        _maxBytes = maxBytes;
    }

    public TaskCompletionSource<IndexMessage[]> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 这批索引对应的快照序号（服务端 v0.2 起才有；老服务端一直是 0）。
    /// 调用方拿它当"我拉到的是这一版"的凭据交给索引变化通知 —— 没有它，拉取与建通知之间的
    /// 远端改动会被当成基线，那一轮改动永远收不到通知（Automation 环境下必现）。
    /// </summary>
    public ulong SnapshotSeq { get; private set; }

    /// <summary>收一批。返回 true 表示"同一批换了内容"（对端重推），调用方据此作废在途请求。</summary>
    public bool Accept(IndexMessage message)
    {
        if (_overflowed)
        {
            return false;
        }

        // 按"解出来的大小"记账，不按帧长：一帧 8 MiB 可以展开成远超 8 MiB 的对象图。
        _receivedBytes += message.CalculateSize();
        if (_receivedBytes > _maxBytes)
        {
            _overflowed = true;

            // 先把已收的丢掉再报错：留着它们等于"报完错还占着那份内存"。
            _batches.Clear();
            Completion.TrySetException(new ProtocolException(
                $"对端索引超过 {_maxBytes >> 20} MiB（已收 {_receivedBytes >> 20} MiB，"
                + $"批 {message.Batch}/{message.BatchCount}）：拒绝继续接收，避免把本机内存吃满"));
            return false;
        }

        if (message.BatchCount > 0)
        {
            _expected = message.BatchCount;
        }

        if (message.SnapshotSeq != 0)
        {
            SnapshotSeq = message.SnapshotSeq;
        }

        var replaced = _batches.ContainsKey(message.Batch);
        _batches[message.Batch] = message;

        if (_batches.Count >= _expected && _batches.Count > 0)
        {
            var ordered = new IndexMessage[_expected];
            for (var i = 0u; i < _expected; i++)
            {
                if (!_batches.TryGetValue(i, out var batch))
                {
                    return replaced;
                }

                ordered[i] = batch;
            }

            Completion.TrySetResult(ordered);
        }

        return replaced;
    }

    /// <summary>
    /// 把索引批展开成引擎类型：文件（带块表）+ 目录 + **文件墓碑**。
    ///
    /// 墓碑以前在这里被直接丢掉，后果是"删除永远传不出去"：本地视图看不到对端的墓碑，
    /// 只会把它当成"那边没有这个文件"，于是下一次又把它拉回来 —— 表现成文件删了又长出来。
    /// 墓碑一律带空块表：<c>NeedCalculator</c> 把"已删除却仍有块"当作索引自相矛盾并抛异常。
    /// </summary>
    public static IReadOnlyList<RemoteFile> ToRemote(
        IReadOnlyList<IndexMessage> batches,
        out IReadOnlyList<RemoteDir> dirs,
        out IReadOnlyList<RemoteDir> dirTombstones,
        out int entryCount)
    {
        var files = new List<RemoteFile>();
        var directories = new List<RemoteDir>();
        var goneDirs = new List<RemoteDir>();
        var total = 0;

        foreach (var batch in batches)
        {
            foreach (var entry in batch.Entries)
            {
                total++;

                if (!FileVersion.TryDecode(entry.Version.Span, out var version))
                {
                    continue;
                }

                if (entry.Type == EntryType.Directory)
                {
                    if (entry.Deleted)
                    {
                        // 目录墓碑**不能**进 dirs：那会被 EnsureDirectories 当成"要建的目录"。
                        // 它的去处是删除清单（删空之后才真删，见 DeleteExecutor）。
                        goneDirs.Add(new RemoteDir(entry.Path, ToTicks(entry.MtimeUtc, entry.MtimeNs), ToArray(entry.Version)));
                        continue;
                    }

                    directories.Add(new RemoteDir(entry.Path, ToTicks(entry.MtimeUtc, entry.MtimeNs), ToArray(entry.Version)));
                    continue;
                }

                if (entry.Type != EntryType.File)
                {
                    continue;
                }

                if (entry.Deleted)
                {
                    files.Add(new RemoteFile(
                        new FileSync.Engine.FileEntry(entry.Path, version, Deleted: true, entry.Invalid, []),
                        0,
                        []));
                    continue;
                }

                var blocks = new BlockRef[entry.Blocks.Count];
                var valid = true;
                for (var i = 0; i < blocks.Length; i++)
                {
                    var block = entry.Blocks[i];
                    if (block.Hash.Length != BlockHash.SizeBytes || block.Size <= 0 || block.Offset < 0)
                    {
                        // 坏块表比没有块表更危险：它会让我们按错的区间拼文件。整条丢弃而不是跳过这一块。
                        valid = false;
                        break;
                    }

                    blocks[i] = new BlockRef(block.Offset, block.Size, BlockHash.From(block.Hash.Span));
                }

                if (!valid)
                {
                    continue;
                }

                var hashes = new BlockHash[blocks.Length];
                for (var i = 0; i < blocks.Length; i++)
                {
                    hashes[i] = blocks[i].Hash;
                }

                files.Add(new RemoteFile(
                    new FileSync.Engine.FileEntry(entry.Path, version, entry.Deleted, entry.Invalid, hashes),
                    ToTicks(entry.MtimeUtc, entry.MtimeNs),
                    blocks));
            }
        }

        dirs = directories;
        dirTombstones = goneDirs;
        entryCount = total;
        return files;
    }

    private static byte[] ToArray(ByteString bytes) => bytes.Length == 0 ? [] : bytes.ToByteArray();

    private static long ToTicks(long unixSeconds, int nanos) =>
        DateTime.UnixEpoch.Ticks + (unixSeconds * TimeSpan.TicksPerSecond) + (nanos / 100);
}

/// <summary>远端目录（沿路径 + 版本原样）。空目录也要落库，否则对端会以为它不存在。</summary>
internal sealed record RemoteDir(string Path, long MtimeUtcTicks, byte[] VersionBytes);

/// <summary>把 <see cref="BlockPipeline"/> 适配成引擎的 <see cref="IBlockSource"/>。</summary>
internal sealed class PipelineBlockSource(DeviceId device, BlockPipeline pipeline) : IBlockSource
{
    public DeviceId Device { get; } = device;

    public ValueTask<BlockFetchResult> FetchAsync(
        string folderId,
        string path,
        int blockIndex,
        BlockHash expected,
        CancellationToken ct) =>
        pipeline.RequestAsync(
            new BlockRequest
            {
                Folder = folderId,
                Path = path,
                BlockIdx = blockIndex,
                Hash = ByteString.CopyFrom(PeerCommand.ToArray(expected)),
            },
            ct);
}
