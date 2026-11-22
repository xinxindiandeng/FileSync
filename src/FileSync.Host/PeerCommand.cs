using System.Net;
using FileSync.Core;
using FileSync.Engine;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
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
/// 身份的信任模型没有放松：<c>--pull</c> 必须给出对端指纹（<c>--peer-id</c>），
/// TLS 回调里做完整 32 字节比对。<c>--serve</c> 接受任意对端证书，但**只绑回环**
/// （默认 <c>127.0.0.1</c>），所以"任意对端"实际上是"本机任意进程"。
/// 绑 <c>0.0.0.0</c> 需要显式 <c>--bind</c>，那是用户在承担风险，不是默认值。
/// </summary>
internal static class PeerCommand
{
    /// <summary>一批索引最多多少条。20000 × 约 200 B ≈ 4 MB，安全落在 8 MiB 帧上限内。</summary>
    private const int MaxEntriesPerBatch = 20_000;

    private static readonly TimeSpan IndexTimeout = TimeSpan.FromSeconds(60);

    /// <summary>退出码：0 成功；2 参数；3 路径不存在；4 存储；5 配置；6 连接失败；7 协议/超时。</summary>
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

            var folder = await ResolveFolderAsync(store, config, request).ConfigureAwait(false);
            if (folder is null)
            {
                Console.Error.WriteLine("找不到要服务的同步根：给 --folder <id>，或先跑一次 --scan <目录>");
                return 2;
            }

            if (!Directory.Exists(folder.LocalPath))
            {
                Console.Error.WriteLine($"同步根不存在：{folder.LocalPath}");
                return 3;
            }

            Console.WriteLine($"构建索引快照：{folder.Id} → {folder.LocalPath}（首次会按需计算块哈希）");
            var started = DateTimeOffset.Now;
            var snapshot = await IndexSnapshot
                .BuildAsync(store, folder, new BlockMapProvider(store), ct)
                .ConfigureAwait(false);

            var blocked = 0;
            foreach (var file in snapshot.Files)
            {
                if (file.Map.IsMissing || file.Map.IsLocked)
                {
                    blocked++;
                }
            }

            Console.WriteLine(
                $"快照：文件 {snapshot.Files.Count}，目录 {snapshot.Directories.Count}，字节 {snapshot.TotalBytes}，" +
                $"不可读 {blocked}，耗时 {(DateTimeOffset.Now - started).TotalMilliseconds:F0} ms");

            using var identity = DeviceIdentity.LoadOrCreate(IdentityPath(request.ConfigPath));
            var listen = new IPEndPoint(ParseBind(request.Bind), request.Port);
            var capabilities = CapabilitySet.Parse(["cdc-v1", "versions"]);

            using var connector = new PeerConnector(identity, capabilities, listen, deviceName: config.Device.Name);

            Console.WriteLine($"peer-id: {identity.DisplayId}");
            Console.WriteLine($"endpoint: {connector.ListenEndPoint}");
            if (!string.IsNullOrWhiteSpace(request.IdFile))
            {
                await File.WriteAllTextAsync(Path.GetFullPath(request.IdFile), identity.DisplayId, ct).ConfigureAwait(false);
            }

            Console.Out.Flush();

            while (!ct.IsCancellationRequested)
            {
                var accepted = await connector.AcceptAsync(isTrusted: null, ct).ConfigureAwait(false);
                if (!accepted.IsConnected)
                {
                    Console.Error.WriteLine($"接受连接失败：{accepted.Outcome}");
                    return 6;
                }

                await using var connection = accepted.Connection!;
                Console.WriteLine($"已连接：{connection.PeerId.ToBase32()[..16]}…");

                var sent = await SendIndexAsync(connection, snapshot, ct).ConfigureAwait(false);
                Console.WriteLine($"索引已发送：{sent} 批 / {snapshot.Files.Count + snapshot.Directories.Count} 条");

                var served = 0;
                var failed = 0;

                var result = await connection.RunReceiveLoopAsync(
                    async (type, payload) =>
                    {
                        switch (type)
                        {
                            case FrameType.Request:
                                var response = await HandleBlockAsync(snapshot, payload, ct).ConfigureAwait(false);
                                if (response.Status == 0)
                                {
                                    served++;
                                }
                                else
                                {
                                    failed++;
                                }

                                await connection.SendAsync(response, ct).ConfigureAwait(false);
                                break;

                            case FrameType.Ping:
                                var ping = Ping.Parser.ParseFrom(payload.Span);
                                await connection.SendAsync(new Ping { Nonce = ping.Nonce }, ct).ConfigureAwait(false);
                                break;

                            default:
                                // Index/Progress/Close 在 M1 的服务端没有语义：收到就忽略，不猜。
                                break;
                        }
                    },
                    ct).ConfigureAwait(false);

                Console.WriteLine($"连接结束（{result}）：应答块 {served}，拒绝 {failed}");
                Console.Out.Flush();

                if (request.Once)
                {
                    return result == FrameReadResult.Eof ? 0 : 7;
                }
            }

            return 0;
        }
        catch (StorageException ex)
        {
            Console.Error.WriteLine($"索引失败：{ex.Message}");
            return 4;
        }
    }

    public static async Task<int> PullAsync(PeerPullRequest request, CancellationToken ct)
    {
        var target = Path.GetFullPath(request.Into);
        if (!Directory.Exists(target))
        {
            Directory.CreateDirectory(target);
        }

        if (!TryParsePeer(request.PeerId, out var peerId))
        {
            Console.Error.WriteLine($"对端指纹无效（要 Base32 的 56 字符）：{request.PeerId}");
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

            var folders = new FolderStore(store);
            var folderId = FirstNonEmpty(request.FolderId, DeriveFolderId(target))!;
            var label = FirstNonEmpty(request.Label, Path.GetFileName(target.TrimEnd('\\', '/')), folderId)!;
            var folder = await folders.UpsertAsync(folderId, label, target, type: 0, blockPolicy: 0, ct).ConfigureAwait(false);

            using var identity = DeviceIdentity.LoadOrCreate(IdentityPath(request.ConfigPath));
            var capabilities = CapabilitySet.Parse(["cdc-v1", "versions"]);

            // 拨号方只需要一个能用的本地端口；绑 0 让系统分配，避免与 --serve 抢 22000。
            using var connector = new PeerConnector(identity, capabilities, new IPEndPoint(IPAddress.Loopback, 0), config.Device.Name);

            if (!IPAddress.TryParse(request.Host, out var hostAddress))
            {
                hostAddress = (await Dns.GetHostAddressesAsync(request.Host, ct).ConfigureAwait(false)).FirstOrDefault()
                    ?? IPAddress.Loopback;
            }

            var endpoint = new IPEndPoint(hostAddress, request.Port);
            Console.WriteLine($"拨号 {endpoint} …");
            var dial = await connector.DialAsync(endpoint, peerId, ct).ConfigureAwait(false);
            if (!dial.IsConnected)
            {
                Console.Error.WriteLine($"连接失败：{dial.Outcome}");
                return 6;
            }

            await using var connection = dial.Connection!;
            Console.WriteLine($"已连接：{connection.PeerHello.DeviceName}（{connection.PeerId.ToBase32()[..16]}…）");

            TokenBucket? bucket = request.LimitKbps > 0
                ? new TokenBucket((long)request.LimitKbps * 1024 / 8)
                : null;

            using var pipeline = new BlockPipeline(connection, credits: 16, timeout: TimeSpan.FromSeconds(30), bucket: bucket);
            var inbox = new IndexInbox();

            var loop = connection.RunReceiveLoopAsync(
                (type, payload) =>
                {
                    switch (type)
                    {
                        case FrameType.Response:
                            pipeline.OnFrame(type, payload);
                            break;

                        case FrameType.Index:
                            var message = IndexMessage.Parser.ParseFrom(payload.Span);
                            inbox.Accept(message);
                            break;

                        case FrameType.Ping:
                            var ping = Ping.Parser.ParseFrom(payload.Span);
                            _ = connection.SendAsync(new Ping { Nonce = ping.Nonce }, CancellationToken.None);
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
                batches = await inbox.Completion.Task.WaitAsync(IndexTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Console.Error.WriteLine($"等索引超时（{IndexTimeout.TotalSeconds:F0} s）：对端没有推送索引");
                return 7;
            }

            var remote = IndexInbox.ToRemote(batches, out var dirs, out var remoteEntries);
            Console.WriteLine($"对端索引：批 {batches.Length}，条目 {remoteEntries}，其中文件 {remote.Count}，目录 {dirs.Count}");

            var local = await IndexSnapshot.BuildAsync(store, folder, provider: null, ct).ConfigureAwait(false);
            var view = BuildLocalView(local);

            var selection = TransferPlanner.Select(remote, view);
            var plan = TransferPlanner.Plan(folder.Id, selection.Items, [new PeerCapacity(connection.PeerId)]);
            Console.WriteLine(
                $"需求：整份 {selection.Tally.All}，缺块 {selection.Tally.Partial}，相同 {selection.Tally.None}，" +
                $"冲突 {selection.Tally.Conflict}，需推送 {selection.Tally.Push}，不可读 {selection.Tally.Unreadable}");
            Console.WriteLine($"计划：{plan.Files.Count} 个文件 / {plan.TotalBlocks} 块 / {plan.TotalBytes} 字节");

            var sources = new Dictionary<DeviceId, IBlockSource>
            {
                [connection.PeerId] = new PipelineBlockSource(connection.PeerId, pipeline),
            };

            var executor = new TransferExecutor(sources, new TransferOptions(target));

            // 空目录没有任何文件会顺带建出来，必须显式补（否则它只存在于索引里）。
            var dirsCreated = executor.EnsureDirectories(dirs.Select(d => d.Path));
            var report = await executor.ExecuteAsync(plan, ct).ConfigureAwait(false);

            // 落库：目录全部写（空目录也是内容），文件只写提交成功的那些。
            var writes = new List<RemoteEntryWrite>(dirs.Count + report.CommittedCount);
            foreach (var dir in dirs)
            {
                writes.Add(new RemoteEntryWrite(dir.Path, EntryType.Directory, 0, dir.MtimeUtcTicks, dir.VersionBytes, false, []));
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

            var applied = await store.ApplyRemoteAsync(folder.Id, folder.RootEntryId, writes, ct).ConfigureAwait(false);

            // 传完就关：读循环的循环条件是"连接 Active"，不主动关就要一直等对端先断。
            await connection.DisposeAsync().ConfigureAwait(false);
            await loop.ConfigureAwait(false);

            foreach (var failure in report.Failures)
            {
                Console.Error.WriteLine($"失败：{failure.Path}（{failure.Status}）{failure.Detail}");
            }

            if (request.Json)
            {
                Console.WriteLine(
                    $"{{\"peer\":\"{Esc(connection.PeerId.ToBase32())}\",\"folder\":\"{Esc(folder.Id)}\"," +
                    $"\"remote\":{remote.Count},\"remoteDirs\":{dirs.Count}," +
                    $"\"need\":{selection.Tally.All + selection.Tally.Partial},\"none\":{selection.Tally.None}," +
                    $"\"files\":{report.CommittedCount},\"blocks\":{report.Blocks},\"bytes\":{report.Bytes},\"dirs\":{dirsCreated}," +
                    $"\"failed\":{report.Failures.Count}," +
                    $"\"added\":{applied.Added},\"updated\":{applied.Updated},\"unchanged\":{applied.Unchanged}}}");
                return report.Failures.Count == 0 ? 0 : 7;
            }

            Console.WriteLine($"传输：文件 {report.CommittedCount}，块 {report.Blocks}，字节 {report.Bytes}，失败 {report.Failures.Count}");
            Console.WriteLine($"落库：新增 {applied.Added}，更新 {applied.Updated}，未变 {applied.Unchanged}");
            return report.Failures.Count == 0 ? 0 : 7;
        }
        catch (StorageException ex)
        {
            Console.Error.WriteLine($"索引失败：{ex.Message}");
            return 4;
        }
    }

    /// <summary>应答一个块请求。任何"给不出"都转成 <c>Status=Unavailable</c> + 当前版本，绝不抛。</summary>
    private static async ValueTask<BlockData> HandleBlockAsync(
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
            return new BlockData { Id = 0, Status = 2 };
        }

        if (!snapshot.TryGetFile(request.Path, out var file))
        {
            return Unavailable(request.Id, null);
        }

        var version = ByteString.CopyFrom(file.Row.Version);

        if (file.Map.IsMissing || file.Map.IsLocked)
        {
            // 文件现在读不到（被独占/刚被删）：这不是"索引过期"，但也不能假装成功。
            return new BlockData { Id = request.Id, Status = 2, CurrentVersion = version };
        }

        if (request.BlockIdx < 0 || request.BlockIdx >= file.Map.Blocks.Count)
        {
            return Unavailable(request.Id, version);
        }

        var block = file.Map.Blocks[request.BlockIdx];
        if (request.Hash.Length == BlockHash.SizeBytes && BlockHash.From(request.Hash.Span) != block.Hash)
        {
            // 请求方按它手里的块表要块，而我们的块表已经不是那张 → 让它重取索引。
            return Unavailable(request.Id, version);
        }

        var read = await BlockReader
            .ReadAsync(snapshot.GetFullPath(file), block.Offset, block.Size, block.Hash, ct)
            .ConfigureAwait(false);

        switch (read.Status)
        {
            case BlockReadStatus.Ok:
                var blockPayload = read.Payload!;
                try
                {
                    return new BlockData
                    {
                        Id = request.Id,
                        Hash = ByteString.CopyFrom(ToArray(block.Hash)),
                        Size = (uint)blockPayload.Length,
                        Data = ByteString.CopyFrom(blockPayload.Data.Span),
                        LastOfFile = request.BlockIdx == file.Map.Blocks.Count - 1,
                    };
                }
                finally
                {
                    blockPayload.Dispose();
                }

            case BlockReadStatus.Mismatch:
            case BlockReadStatus.OutOfRange:
                return Unavailable(request.Id, version);

            default:
                return new BlockData { Id = request.Id, Status = 2, CurrentVersion = version };
        }
    }

    private static BlockData Unavailable(uint id, ByteString? version) =>
        new() { Id = id, Status = 1, CurrentVersion = version ?? ByteString.Empty };

    private static async ValueTask<int> SendIndexAsync(PeerConnection connection, IndexSnapshot snapshot, CancellationToken ct)
    {
        var entries = new List<WireFileEntry>(snapshot.Directories.Count + snapshot.Files.Count);

        foreach (var dir in snapshot.Directories)
        {
            entries.Add(new WireFileEntry
            {
                Path = dir.Path,
                Type = EntryType.Directory,
                Version = ByteString.CopyFrom(dir.Row.Version),
                MtimeUtc = ToUnixSeconds(dir.Row.MtimeUtc),
                MtimeNs = ToNanos(dir.Row.MtimeUtc),
                BlockSize = (uint)Math.Max(0, dir.Row.BlockSize),
            });
        }

        foreach (var file in snapshot.Files)
        {
            var proto = new WireFileEntry
            {
                Path = file.Path,
                Type = EntryType.File,
                Size = file.Row.Size,
                Version = ByteString.CopyFrom(file.Row.Version),
                MtimeUtc = ToUnixSeconds(file.Row.MtimeUtc),
                MtimeNs = ToNanos(file.Row.MtimeUtc),
                Invalid = file.Map.IsMissing || file.Map.IsLocked,
                BlockSize = (uint)Math.Max(0, file.Map.CdcVersion),
                FileId = file.Row.FsFileId is { Length: FsFileIdCodec.Size } raw ? FsFileIdCodec.Unpack(raw) : 0,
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

            entries.Add(proto);
        }

        var batchCount = Math.Max(1, (entries.Count + MaxEntriesPerBatch - 1) / MaxEntriesPerBatch);
        var indexId = ByteString.CopyFrom(snapshot.FolderId.Length == 0 ? [] : System.Text.Encoding.UTF8.GetBytes(snapshot.FolderId));

        for (var batch = 0; batch < batchCount; batch++)
        {
            var message = new IndexMessage
            {
                Folder = snapshot.FolderId,
                IndexId = indexId,
                Full = true,
                Batch = (uint)batch,
                BatchCount = (uint)batchCount,
            };

            var from = batch * MaxEntriesPerBatch;
            var to = Math.Min(entries.Count, from + MaxEntriesPerBatch);
            for (var i = from; i < to; i++)
            {
                message.Entries.Add(entries[i]);
            }

            if (!await connection.SendAsync(message, ct).ConfigureAwait(false))
            {
                return batch;
            }
        }

        return batchCount;
    }

    private static LocalIndexView BuildLocalView(IndexSnapshot local)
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

    private static async ValueTask<FolderRow?> ResolveFolderAsync(
        IndexStore store,
        AppConfig config,
        PeerServeRequest request)
    {
        var folders = new FolderStore(store);
        var byId = string.IsNullOrWhiteSpace(request.FolderId) ? null : FirstNonEmpty(request.FolderId);
        var byPath = string.IsNullOrWhiteSpace(request.Path) ? null : Path.GetFullPath(request.Path);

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
    private static async ValueTask<(string Db, AppConfig Config, int ExitCode)> TryOpenStoreAsync(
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
            Console.Error.WriteLine($"配置无效（{ex.Code}）：{ex.Message}");
            return (string.Empty, ConfigLoader.CreateDefault(), 5);
        }
    }

    private static IPAddress ParseBind(string? bind) =>
        string.IsNullOrWhiteSpace(bind) || !IPAddress.TryParse(bind, out var address)
            ? IPAddress.Loopback
            : address;

    private static bool TryParsePeer(string text, out DeviceId id) => DeviceId.TryParse(text, out id);

    /// <summary>
    /// 设备私钥/证书的落盘位置：**跟着配置文件走**，而不是全局固定一个。
    /// 理由是同一台机器上跑两个"设备"（门禁用例、演示）时必须有两份身份 ——
    /// 共用一份会让两个进程的 <c>DeviceId</c> 相同，版本向量的键就退化成"我和我自己"。
    /// </summary>
    private static string IdentityPath(string? configPath)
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
    bool Once);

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
    bool Json);

/// <summary>
/// 收索引的收件箱：按 <c>batch_count</c> 收齐才放行。
/// 少一批也不能算完 —— "少一批"和"那些文件不存在"在下游看起来完全一样。
/// </summary>
internal sealed class IndexInbox
{
    private readonly Dictionary<uint, IndexMessage> _batches = [];
    private uint _expected = 1;

    public TaskCompletionSource<IndexMessage[]> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>收一批。返回 true 表示"同一批换了内容"（对端重推），调用方据此作废在途请求。</summary>
    public bool Accept(IndexMessage message)
    {
        if (message.BatchCount > 0)
        {
            _expected = message.BatchCount;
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

    /// <summary>把索引批展开成引擎类型：文件（带块表）+ 目录。</summary>
    public static IReadOnlyList<RemoteFile> ToRemote(
        IReadOnlyList<IndexMessage> batches,
        out IReadOnlyList<RemoteDir> dirs,
        out int entryCount)
    {
        var files = new List<RemoteFile>();
        var directories = new List<RemoteDir>();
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
                    directories.Add(new RemoteDir(entry.Path, ToTicks(entry.MtimeUtc, entry.MtimeNs), ToArray(entry.Version)));
                    continue;
                }

                if (entry.Type != EntryType.File || entry.Deleted)
                {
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
