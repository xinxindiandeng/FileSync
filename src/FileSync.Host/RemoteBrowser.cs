using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FileSync.Core;
using FileSync.Engine;
using FileSync.Ipc;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
using FileSync.Transport;

namespace FileSync.Host;

/// <summary>
/// 远端浏览（文件页的"远程"一侧）：拨号到已配对设备的 <c>--serve</c>，
/// 收一份索引做目录树，按块取文本做预览。**不落库、不写磁盘** —— 远端是只读视图，
/// 真正同步仍走 <c>--pull</c> 那条已经有冲突裁决/版本库的链路。
///
/// 协议复用现有对端通道（TLS 固定指纹 + Index 帧 + BlockRequest），所以对端不需要任何新命令。
/// </summary>
internal static class RemoteBrowser
{
    /// <summary>目录树最多回多少条：够浏览，又不至于把几十万条索引塞进一帧 IPC。</summary>
    private const int ListLimit = 2000;

    private static readonly TimeSpan IndexTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 解析 <c>host[:port]</c>（也接受 <c>[ipv6]:port</c>）。端口缺省 22000。
    /// 非法输入返回 null，由调用方转成一条可展示的失败。
    /// </summary>
    internal static (string Host, int Port)? ParseAddress(string? address)
    {
        var text = address?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var port = PeerConnector.DefaultPort;
        string host;

        if (text.StartsWith('['))
        {
            var end = text.IndexOf(']');
            if (end < 0)
            {
                return null;
            }

            host = text[1..end];
            var rest = text[(end + 1)..];
            if (rest.Length > 0)
            {
                if (!rest.StartsWith(':') || !TryPort(rest[1..], out port))
                {
                    return null;
                }
            }
        }
        else
        {
            var first = text.IndexOf(':');
            var last = text.LastIndexOf(':');
            if (first >= 0 && first == last)
            {
                host = text[..first];
                if (!TryPort(text[(first + 1)..], out port))
                {
                    return null;
                }
            }
            else
            {
                // 多个冒号 = 裸 IPv6 字面量，没有端口。
                host = text;
            }
        }

        return string.IsNullOrWhiteSpace(host) ? null : (host, port);
    }

    private static bool TryPort(string text, out int port) =>
        int.TryParse(text, out port) && port is > 0 and <= 65535;

    public static async Task<(Session? Session, string? Error)> OpenAsync(
        PeerSection peer,
        AppConfig config,
        string? configPath,
        CancellationToken ct)
    {
        var parsed = ParseAddress(peer.Address);
        if (parsed is null)
        {
            return (null, "设备没有可用地址（到「设备」页填写 host[:port]）");
        }

        if (!DeviceId.TryParse(peer.DeviceId, out var expected))
        {
            return (null, $"设备 ID 不合法：{peer.DeviceId}");
        }

        var endpoint = await ResolveAsync(parsed.Value.Host, parsed.Value.Port, ct).ConfigureAwait(false);
        if (endpoint is null)
        {
            return (null, $"无法解析地址：{peer.Address}");
        }

        var identity = DeviceIdentity.LoadOrCreate(PeerCommand.IdentityPath(configPath));
        var connector = new PeerConnector(
            identity,
            CapabilitySet.Parse(["cdc-v1", "versions", "session-revalidate"]),
            new IPEndPoint(IPAddress.Loopback, 0),
            config.Device.Name);

        var dial = await connector.DialAsync(endpoint, expected, ct).ConfigureAwait(false);
        if (!dial.IsConnected)
        {
            connector.Dispose();
            identity.Dispose();
            return (null, $"连接失败：{dial.Outcome}");
        }

        var connection = dial.Connection!;
        var pipeline = new BlockPipeline(connection, credits: 16, timeout: TimeSpan.FromSeconds(30));
        // 远端预览仍是"整份返回"，所以只能取单页预算：配置里的 maxBytes 现在是总量，
        // 直接拿来当缓冲上限会让 16 MiB 的配置把响应撑爆一帧（远端分页尚未接，见 docs 记录）。
        var session = new Session(identity, connector, connection, pipeline,
            Math.Min(config.Preview.MaxBytes, PreviewPager.MaxPageBytes));

        try
        {
            var error = await session.LoadIndexAsync(ct).ConfigureAwait(false);
            if (error is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return (null, error);
            }

            return (session, null);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<IPEndPoint?> ResolveAsync(string host, int port, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            return new IPEndPoint(address, port);
        }

        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        return addresses.Length == 0 ? null : new IPEndPoint(addresses[0], port);
    }

    internal sealed class Session : IAsyncDisposable
    {
        private readonly DeviceIdentity _identity;
        private readonly PeerConnector _connector;
        private readonly PeerConnection _connection;
        private readonly BlockPipeline _pipeline;

        /// <summary>
        /// 会话自己的生命周期。**不能**把调用方的 <c>CancellationToken</c> 传给读循环：
        /// 第一次预览/建树的请求结束就会取消它，连接随之断掉，会话根本没得复用。
        /// </summary>
        private readonly CancellationTokenSource _lifetime = new();

        /// <summary>对端在会话中途发来的 Close 原因（通常是共享授权被撤销）。</summary>
        private string? _closeReason;

        private int _disposed;

        /// <summary>预览读取上限（<c>preview.maxBytes</c>），与本地预览共用同一个配置值。</summary>
        private readonly int _previewMaxBytes;

        public Session(
            DeviceIdentity identity,
            PeerConnector connector,
            PeerConnection connection,
            BlockPipeline pipeline,
            int previewMaxBytes)
        {
            _identity = identity;
            _connector = connector;
            _connection = connection;
            _pipeline = pipeline;
            _previewMaxBytes = previewMaxBytes;

            // 两端都声明才复用：老对端只在握手时判一次共享权限，长连接会把吊销窗口
            // 拉长到会话寿命。缺这一位就退回"每次重拨"，语义与旧版完全一致。
            CanReuse = connection.Capabilities.Contains(Capability.SessionRevalidate);
        }

        /// <summary>对端是否承诺在每次块请求上复核授权。false = 这次用完就断，不要缓存。</summary>
        public bool CanReuse { get; }

        /// <summary>连接是否还能用：已释放，或对端明确关掉了（例如撤销授权）。</summary>
        public bool IsAlive => Volatile.Read(ref _disposed) == 0 && !_lifetime.IsCancellationRequested;

        /// <summary>对端索引里的文件夹 ID；为空表示还没收到索引。</summary>
        public string? Folder { get; private set; }

        /// <summary>对端对该目录的展示名（来自 <c>ClusterConfig</c>；旧版对端不发则为空）。</summary>
        public string SharedLabel { get; private set; } = string.Empty;

        /// <summary>对端授予的访问级别。默认按最小权限理解：没收到广告就当"只读"以外一律不信。</summary>
        public ShareAccess ShareLevel { get; private set; } = ShareAccess.None;

        public IReadOnlyList<RemoteFile> Files { get; private set; } = [];

        public IReadOnlyList<RemoteDir> Directories { get; private set; } = [];

        /// <summary>
        /// 对端在索引之前发来的共享清单。一个 <c>--serve</c> 实例只服务一个目录，取第一条即可。
        /// 收不到也不影响读数据（旧版对端不发这个帧），只是界面上不能显示"只读（对端授权）"。
        /// </summary>
        private void AcceptClusterConfig(ClusterConfig message)
        {
            foreach (var folder in message.Folders)
            {
                SharedLabel = string.IsNullOrWhiteSpace(folder.Label) ? folder.Folder : folder.Label;
                ShareLevel = folder.Access switch
                {
                    1 => ShareAccess.Read,
                    _ => ShareAccess.None,
                };
                return;
            }
        }

        /// <summary>收索引。返回 null 表示成功，否则是可展示的失败原因。</summary>
        public async Task<string?> LoadIndexAsync(CancellationToken ct)
        {
            var inbox = new IndexInbox();

            // 对端可以在索引之前回一条 Close（共享授权被拒）。
            // 必须有这条分支：否则界面要等满 15 秒，然后显示"对端没有推送索引
            // （文件夹为空，或对端未运行 --serve）"—— 把"没权限"说成"没开服务"，
            // 用户会去查网络和进程，方向全错。
            var refusal = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            _ = RunReceiveLoopAsync();

            async Task RunReceiveLoopAsync()
            {
                try
                {
                    await _connection.RunReceiveLoopAsync(
                        (type, flags, payload) =>
                        {
                            switch (type)
                            {
                                case FrameType.Response:
                                    _pipeline.OnFrame(type, flags, payload);
                                    break;
                                case FrameType.Index:
                                    inbox.Accept(IndexMessage.Parser.ParseFrom(payload.Span));
                                    break;
                                case FrameType.ClusterConfig:
                                    AcceptClusterConfig(ClusterConfig.Parser.ParseFrom(payload.Span));
                                    break;
                                case FrameType.Close:
                                    var close = Close.Parser.ParseFrom(payload.Span);
                                    _closeReason = string.IsNullOrWhiteSpace(close.Reason)
                                        ? "对端关闭了连接"
                                        : $"对端拒绝访问：{close.Reason}";
                                    refusal.TrySetResult(_closeReason);

                                    // 会话中途被撤销时对端就发这一帧。取消生命周期会让读循环退出、
                                    // 在途的块请求立刻以"已关闭"失败 —— 而不是各自等满 30 秒超时。
                                    CancelLifetime();
                                    break;
                                case FrameType.Ping:
                                    var ping = Ping.Parser.ParseFrom(payload.Span);
                                    _ = _connection.SendAsync(new Ping { Nonce = ping.Nonce }, CancellationToken.None);
                                    break;
                                default:
                                    break;
                            }

                            return ValueTask.CompletedTask;
                        },
                        _lifetime.Token).ConfigureAwait(false);
                }
                finally
                {
                    // 读循环结束 = 这条会话不能再用了（对端关闭/网络断/本地释放）。
                    // 不标死的话，下一次预览会拿着一条死连接继续等块超时。
                    CancelLifetime();
                }
            }

            IndexMessage[] batches;
            try
            {
                var first = await Task.WhenAny(inbox.Completion.Task, refusal.Task)
                    .WaitAsync(IndexTimeout, ct)
                    .ConfigureAwait(false);

                if (ReferenceEquals(first, refusal.Task))
                {
                    return await refusal.Task.ConfigureAwait(false);
                }

                batches = await inbox.Completion.Task.ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // 空文件夹与"对端根本不在 --serve"在协议上都表现为"没有索引帧"，无法区分。
                return "对端没有推送索引（文件夹为空，或对端未运行 --serve）";
            }
            catch (ProtocolException ex)
            {
                // 索引规模超出收件箱上限：原样把话说清楚，不要变成一句"读取失败"。
                return ex.Message;
            }

            Folder = batches.Length == 0
                ? string.Empty
                : batches.FirstOrDefault(b => b.Folder.Length > 0)?.Folder ?? string.Empty;

            var files = IndexInbox.ToRemote(batches, out var directories, out _, out _);
            Files = files;
            Directories = directories;
            return null;
        }

        public RemoteTreeDto ToTree()
        {
            var items = new List<RemoteTreeItemDto>(Math.Min(ListLimit, Directories.Count + Files.Count));
            var truncated = false;

            foreach (var dir in Directories)
            {
                if (items.Count >= ListLimit)
                {
                    truncated = true;
                    break;
                }

                items.Add(new RemoteTreeItemDto(dir.Path, true, 0, FromTicks(dir.MtimeUtcTicks)));
            }

            if (!truncated)
            {
                foreach (var file in Files)
                {
                    if (file.Entry.Deleted)
                    {
                        continue;
                    }

                    if (items.Count >= ListLimit)
                    {
                        truncated = true;
                        break;
                    }

                    items.Add(new RemoteTreeItemDto(file.Path, false, file.Size, FromTicks(file.MtimeUtcTicks)));
                }
            }

            return new RemoteTreeDto(
                true,
                null,
                Folder ?? string.Empty,
                [.. items],
                truncated,
                SharedLabel,
                ShareLevel == ShareAccess.Read ? ShareAccesses.Read : ShareAccesses.None);
        }

        /// <summary>按块的顺序取前缀，最多 <see cref="_previewMaxBytes"/>（<c>preview.maxBytes</c>）；含 NUL 判二进制。</summary>
        public async ValueTask<FilePreviewDto> PreviewAsync(string relativePath, CancellationToken ct)
        {
            var rel = (relativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
            var file = Files.FirstOrDefault(f =>
                !f.Entry.Deleted && string.Equals(f.Path, rel, StringComparison.OrdinalIgnoreCase));
            if (file is null)
            {
                return new FilePreviewDto(rel, 0, DateTimeOffset.MinValue, null, false, false,
                    "远端索引里没有这个文件（刷新后重试）");
            }

            var modified = FromTicks(file.MtimeUtcTicks);

            if (!IsAlive)
            {
                return new FilePreviewDto(rel, file.Size, modified, null, false, false,
                    _closeReason ?? "连接已关闭（重新打开远端目录后再试）");
            }

            // 读循环归会话所有，单次请求还要能被调用方取消：取链接，任一触发都立刻返回。
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);

            // 只分配"最多要显示这么多"。以前是无容量 MemoryStream 边取边涨：最后一块会把长度
            // 顶过上限（4 MiB 块 → 约 4.25 MiB），ToArray() 再复制一次、切片又是第三次 ——
            // 为了显示 256 KB 峰值要 8 MB 以上，而且次次进 LOH（M1-07）。
            // 现在按 size 精确预分配、写入时截断到剩余空间，全程只有一份缓冲。
            var capacity = (int)Math.Min(Math.Max(file.Size, 0), _previewMaxBytes);
            var bytes = new byte[capacity];
            var filled = 0;

            try
            {
                for (var i = 0; i < file.Blocks.Count && filled < bytes.Length; i++)
                {
                    var result = await _pipeline.RequestAsync(
                        new BlockRequest
                        {
                            Folder = Folder ?? string.Empty,
                            Path = file.Path,
                            BlockIdx = i,
                            Hash = Google.Protobuf.ByteString.CopyFrom(PeerCommand.ToArray(file.Blocks[i].Hash)),
                        },
                        linked.Token).ConfigureAwait(false);

                    if (!result.IsOk)
                    {
                        return new FilePreviewDto(rel, file.Size, modified, null, false, false,
                            $"取块失败：{result.Status}");
                    }

                    var payload = result.Payload!;
                    try
                    {
                        // 块比剩余空间大时只取前缀：预览本来就是"前 maxBytes 字节"，不承诺块边界。
                        var take = Math.Min(payload.Data.Length, bytes.Length - filled);
                        payload.Data.Span[..take].CopyTo(bytes.AsSpan(filled));
                        filled += take;
                    }
                    finally
                    {
                        payload.Dispose();
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 会话被对端关闭（撤销授权）或本地释放：说清楚是哪一种，不要报成"操作已取消"。
                return new FilePreviewDto(rel, file.Size, modified, null, false, false,
                    _closeReason ?? "连接已关闭（重新打开远端目录后再试）");
            }

            var body = bytes.AsSpan(0, filled);
            var truncated = file.Size > filled;

            var binary = body[..Math.Min(body.Length, 8 * 1024)].IndexOf((byte)0) >= 0;
            var text = binary ? null : Encoding.UTF8.GetString(body);
            if (text is not null && text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text[1..];
            }

            return new FilePreviewDto(rel, file.Size, modified, text, binary, truncated, null);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            CancelLifetime();
            _pipeline.Dispose();
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connector.Dispose();
            _identity.Dispose();
            _lifetime.Dispose();
        }

        private void CancelLifetime()
        {
            try
            {
                _lifetime.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已经释放过了：没有可取消的东西。
            }
        }

        private static DateTimeOffset FromTicks(long ticks) =>
            ticks <= 0 || ticks > DateTime.MaxValue.Ticks
                ? DateTimeOffset.MinValue
                : new DateTimeOffset(new DateTime(ticks, DateTimeKind.Utc));
    }
}

/// <summary>
/// 远端预览会话的寿命上限。空闲 30 s 回收、绝对寿命 5 min。
///
/// 这两条都只是**资源**约束（不长期占着对端的连接/并发槽），与安全窗口无关 ——
/// 撤销能不能在会话中途生效由服务端每次块请求复判负责，客户端不靠超时兜安全。
/// </summary>
internal static class RemoteSessionPolicy
{
    public static readonly TimeSpan Idle = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Absolute = TimeSpan.FromMinutes(5);

    private static readonly long IdleTicks = (long)(Idle.TotalSeconds * Stopwatch.Frequency);
    private static readonly long AbsoluteTicks = (long)(Absolute.TotalSeconds * Stopwatch.Frequency);

    /// <summary>时间戳都来自 <see cref="Stopwatch.GetTimestamp"/>（单调，不受系统时钟调整影响）。</summary>
    public static bool Expired(long created, long lastUsed, long now) =>
        now - lastUsed >= IdleTicks || now - created >= AbsoluteTicks;
}
