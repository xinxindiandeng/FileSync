using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FileSync.Core;

namespace FileSync.Host;

/// <summary>
/// 配置错误。带 <see cref="ErrorCode"/> 是为了让上层（CLI 退出码 / IPC 状态）不必再判字符串：
/// 语法错与"端口被占"对用户的处置完全不同，混成一个异常会让提示只能写成"配置有问题"。
/// </summary>
public sealed class ConfigException(string message, ErrorCode code, Exception? inner = null)
    : Exception(message, inner)
{
    public ErrorCode Code { get; } = code;
}

/// <summary>
/// HOST-M03：<c>fsync.json</c> 的读写、默认值生成、端口解析。
///
/// 三个方法都是静态的。文档原来把 <see cref="SaveAsync"/> 写成实例方法，但配置必须在
/// **组合根之前**就能读写（组合根要靠它才知道索引库在哪），为一个无状态对象先 new 一次
/// 只会让调用点更容易写错；这里按实际依赖改成静态，并回写文档。
///
/// 文件位置：<c>%LOCALAPPDATA%\FSync\fsync.json</c>（ADR-017）。
/// 不用 Roaming：配置里全是本机绝对路径与设备身份，跟着域账户漫游到另一台机器
/// 只会让那台机器去同步一个不存在的目录。
/// </summary>
public static class ConfigLoader
{
    /// <summary>程序支持的配置结构版本。</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>端口顺延的上限。16 个够用，再多说明不是"撞了一下"而是有别的东西在占。</summary>
    private const int PortProbeRange = 16;

    /// <summary>
    /// 写配置用的选项：在源生成上下文的基础上只改编码器。
    ///
    /// 默认编码器会把非 ASCII 转成 <c>\uXXXX</c>，于是中文路径在配置文件里变成
    /// <c>G:\\\u5B66\u4E60demo</c> —— 可读性和 diff 双双报废，而这份文件的设计前提就是"人能改"。
    /// 这里不涉及 HTML 上下文，不转义是安全的（Relaxed 那个"Unsafe"指的是它会放过
    /// <c>&lt; &gt; &amp;</c>，对本地配置文件正是想要的）。
    /// </summary>
    private static readonly JsonSerializerOptions WriteOptions = new(AppConfigJsonContext.Default.Options)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>数据目录。与索引库、日志同处一地，备份/迁移只有一个根。</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FSync");

    /// <summary>默认配置文件路径。</summary>
    public static string DefaultPath => Path.Combine(DefaultDirectory, "fsync.json");

    /// <summary>
    /// 读配置。文件不存在 → **生成默认并落盘**再返回（首次启动不需要用户先手写 JSON）。
    /// 语法错 → <see cref="ConfigException"/>(<see cref="ErrorCode.ConfigInvalid"/>)，消息带行列号。
    ///
    /// 行列号不是装饰：手写 JSON 最常见的错是少一个逗号，没有位置就只能靠肉眼数括号。
    /// </summary>
    public static async ValueTask<AppConfig> LoadAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);

        if (!File.Exists(full))
        {
            var created = CreateDefault();
            await SaveAsync(created, full, ct).ConfigureAwait(false);
            return created;
        }

        string text;
        try
        {
            text = await File.ReadAllTextAsync(full, Encoding.UTF8, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new ConfigException($"读取配置失败：{PathGuard.SanitizeForLog(full)}", ErrorCode.IoFailure, ex);
        }

        return Parse(text);
    }

    /// <summary>
    /// 解析配置**文本**（已读到内存的那一份）。与 <see cref="LoadAsync"/> 共用同一套校验与文案 ——
    /// 热重载那条路径必须能"解析我刚比对过的那份文本"，而不是再读一次文件：
    /// 再读一次会引入"比对的是 T1、解析的是 T2"的窗口，且同步等待 <c>ReadAllTextAsync</c>
    /// 会占住 TLS 回调线程。纯函数也让"配置坏了"这件事能直接测。
    /// </summary>
    public static AppConfig Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        AppConfig? config;
        try
        {
            config = JsonSerializer.Deserialize(text, AppConfigJsonContext.Default.AppConfig);
        }
        catch (JsonException ex)
        {
            // JsonException 的 LineNumber/BytePositionInLine 从 0 开始；给人看要 +1。
            var line = (ex.LineNumber ?? 0) + 1;
            var column = (ex.BytePositionInLine ?? 0) + 1;
            throw new ConfigException(
                $"配置语法错误（第 {line} 行第 {column} 列）：{ex.Message}", ErrorCode.ConfigInvalid, ex);
        }

        if (config is null)
        {
            throw new ConfigException("配置内容为空（期望一个 JSON 对象）", ErrorCode.ConfigInvalid);
        }

        return Normalize(config);
    }

    /// <summary>
    /// 原子保存：同目录写临时文件 → <c>Flush(true)</c> 落盘 → 改名替换。
    /// 直接覆盖原文件时，进程在写一半被杀会留下一个**语法错**的配置，下次启动直接起不来；
    /// 改名替换则保证任何时刻读到的都是完整的一份（要么旧的、要么新的）。
    /// </summary>
    public static async ValueTask SaveAsync(AppConfig cfg, string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 走 GetTypeInfo 而不是 Serialize(value, Type, options)：后者的 IL2026/IL3050
        // 在 AOT 下是真警告（反射拿元数据），而本仓把"0 警告"当门禁。
        var json = JsonSerializer.Serialize(cfg, WriteOptions.GetTypeInfo(typeof(AppConfig)));
        var temp = full + ".tmp";

        try
        {
            await using (var stream = new FileStream(
                temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, full, overwrite: true);
        }
        catch (IOException ex)
        {
            throw new ConfigException($"保存配置失败：{PathGuard.SanitizeForLog(full)}", ErrorCode.IoFailure, ex);
        }
        finally
        {
            // 失败路径上别留半个临时文件：下次读的是正式文件，临时文件只会让人以为"配置有两份"。
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                    // 删不掉不影响正确性。
                }
            }
        }
    }

    /// <summary>
    /// 端口解析：从配置的端口开始顺延，找到第一个能绑上的就返回。
    /// 被占时**只返回可用端口，不在这里写回** —— 写回是调用方的决定
    /// （CLI 要打印提示、daemon 要落盘），把 IO 塞进一个判断函数里会让它变成半有状态的东西。
    ///
    /// 探针只绑 <see cref="IPAddress.Loopback"/>：绑定 0.0.0.0 会触发防火墙弹窗，
    /// 而"这个端口能不能用"在首版（默认只监听回环）下正是由回环决定的。
    /// 诚实边界：别的进程若恰好占着 0.0.0.0 而没占回环，这里会误判为可用。
    /// </summary>
    public static int ResolvePort(AppConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        var start = cfg.Server.Port is > 0 and <= 65535 ? cfg.Server.Port : ServerSection.DefaultPort;
        for (var port = start; port <= Math.Min(65535, start + PortProbeRange); port++)
        {
            if (IsLoopbackPortFree(port))
            {
                return port;
            }
        }

        throw new ConfigException(
            $"端口 {start}–{Math.Min(65535, start + PortProbeRange)} 都不可用", ErrorCode.PortInUse);
    }

    /// <summary>
    /// 索引库绝对路径。<c>Index.File</c> 是相对路径时按**配置所在目录**解析，而不是当前工作目录 ——
    /// 后者会让"从桌面双击启动"与"从服务启动"指向两个不同的库。
    /// </summary>
    public static string ResolveDbPath(AppConfig cfg, string configPath)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);

        var file = string.IsNullOrWhiteSpace(cfg.Index.File) ? "index.db" : cfg.Index.File;
        if (Path.IsPathRooted(file))
        {
            return Path.GetFullPath(file);
        }

        var baseDir = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? DefaultDirectory;
        return Path.GetFullPath(Path.Combine(baseDir, file));
    }

    /// <summary>
    /// 首次生成的默认配置。设备身份在这里诞生的唯一机会：
    /// 一旦落盘就不再重算，所以这里必须用密码学随机数，不能用时间或机器名派生。
    /// </summary>
    public static AppConfig CreateDefault()
    {
        Span<byte> fingerprint = stackalloc byte[DeviceId.SizeBytes];
        System.Security.Cryptography.RandomNumberGenerator.Fill(fingerprint);

        return new AppConfig
        {
            Device = new DeviceSection
            {
                Id = DeviceId.FromFingerprint(fingerprint).ToBase32(),
                Name = Environment.MachineName,
            },
        };
    }

    /// <summary>
    /// 反序列化后的收口：补 null、去空白、校验。**所有校验都在这里做一次**，
    /// 因为配置是唯一"人写的东西"，只在用到处校验等于把炸弹埋到 12 个调用点。
    /// </summary>
    private static AppConfig Normalize(AppConfig cfg)
    {
        if (cfg.SchemaVersion > CurrentSchemaVersion)
        {
            throw new ConfigException(
                $"配置结构版本 {cfg.SchemaVersion} 高于程序支持的 {CurrentSchemaVersion}，请升级程序",
                ErrorCode.ConfigInvalid);
        }

        var device = cfg.Device ?? new DeviceSection();
        var server = cfg.Server ?? new ServerSection();
        var index = cfg.Index ?? new IndexSection();
        var limits = cfg.Limits ?? new LimitSection();
        var preview = cfg.Preview ?? new PreviewSection();
        var versioning = cfg.Versioning ?? new VersioningSection();

        // 版本策略名以前只写在注释里，运行时既不校验也不生效（死配置）。这里收口到唯一清单，
        // 并规范回写，组合根按规范名映射到版本库枚举。
        var versionPolicy = (versioning.Policy ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "off" => "off",
            "staggered" => "staggered",
            "simple" => "simple",
            "keepall" => "keepAll",
            "trashcan" => "trashcan",
            _ => throw new ConfigException(
                $"versioning.policy 只能是 off / staggered / simple / keepAll / trashcan，实得：{versioning.Policy}",
                ErrorCode.ConfigInvalid),
        };
        if (versioning.Keep is < 0 or > 1000)
        {
            throw new ConfigException($"versioning.keep 不在 0–1000 之间：{versioning.Keep}", ErrorCode.ConfigInvalid);
        }

        versioning = versioning with { Policy = versionPolicy };

        // 数组在 JSON 里写 null 是合法的（"folders": null），非空类型拦不住；这里统一折成空数组。
        var folders = (cfg.Folders ?? []).Where(f => f is not null).ToArray();
        var peers = (cfg.Peers ?? []).Where(p => p is not null).ToArray();

        if (server.Port is <= 0 or > 65535)
        {
            throw new ConfigException($"端口 {server.Port} 不在 1–65535 之间", ErrorCode.ConfigInvalid);
        }

        if (limits.Connections is <= 0 or > 64)
        {
            throw new ConfigException($"并发连接数 {limits.Connections} 不在 1–64 之间", ErrorCode.ConfigInvalid);
        }

        if (preview.MaxBytes is < PreviewSection.MinBytes or > PreviewSection.TotalUpperBytes)
        {
            throw new ConfigException(
                $"预览上限 {preview.MaxBytes} 不在 {PreviewSection.MinBytes}–{PreviewSection.TotalUpperBytes} 之间"
                + "（这是**总量**：界面按页续取，单页受 IPC 帧约束自动切分）",
                ErrorCode.ConfigInvalid);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 主端只能指向"本机"或"已配对的对端"。允许未知 id 会让一个手写笔误变成
        // "永远判冲突"（primary 不在两侧）或"永远不推"（从端以为自己不是主端）——
        // 两种都是静默失效，而配置正是唯一该判死的地方。
        var knownDevices = new HashSet<ulong>();
        if (Authority.TryParseDevice(device.Id, out var selfDevice))
        {
            knownDevices.Add(selfDevice.Short);
        }

        foreach (var peer in peers)
        {
            if (Authority.TryParseDevice(peer.DeviceId, out var peerDevice))
            {
                knownDevices.Add(peerDevice.Short);
            }
        }

        for (var i = 0; i < folders.Length; i++)
        {
            var folder = folders[i];
            if (string.IsNullOrWhiteSpace(folder.Id))
            {
                throw new ConfigException($"第 {i + 1} 个同步根缺少 id", ErrorCode.ConfigInvalid);
            }

            if (!seen.Add(folder.Id))
            {
                throw new ConfigException($"同步根 id 重复：{folder.Id}", ErrorCode.ConfigInvalid);
            }

            if (string.IsNullOrWhiteSpace(folder.Path))
            {
                throw new ConfigException($"同步根 {folder.Id} 缺少 path", ErrorCode.ConfigInvalid);
            }

            // 相对路径要按"哪个目录"解析才有意义；配置里不猜，直接判错。
            if (!Path.IsPathRooted(folder.Path))
            {
                throw new ConfigException($"同步根 {folder.Id} 的 path 必须是绝对路径：{folder.Path}", ErrorCode.ConfigInvalid);
            }

            // mode 是用户手写的方向开关。未知值必须在这里判死：静默退回 sendReceive
            // 会让"我以为只收不发"变成"双向都开"，这是安全语义，不能猜。
            // 显式写 null/空白视为未配置（老配置没有这个字段），按默认双向处理。
            var modeText = string.IsNullOrWhiteSpace(folder.Mode) ? "sendReceive" : folder.Mode;
            if (!FolderModes.TryParse(modeText, out var mode))
            {
                throw new ConfigException(
                    $"同步根 {folder.Id} 的 mode 非法：{PathGuard.SanitizeForLog(folder.Mode)}" +
                    "（可选 sendReceive / sendOnly / receiveOnly）",
                    ErrorCode.ConfigInvalid);
            }

            // 权威轴（ADR-023）：与 mode 分开，非法值判死。
            // 静默退回 peer 最危险 —— "以为设了主端、其实还是无主"只在并发那一刻暴露，
            // 而那一刻用户已经认为有保护了。
            var authorityText = string.IsNullOrWhiteSpace(folder.Authority) ? "peer" : folder.Authority;
            if (!Authority.Parse(authorityText, folder.Primary ?? string.Empty, out var policy))
            {
                throw new ConfigException(
                    $"同步根 {folder.Id} 的 authority 非法：{PathGuard.SanitizeForLog(folder.Authority)}" +
                    "（可选 peer / primary / mirror / backup；主端写 primary 字段或 primary:<id>）",
                    ErrorCode.ConfigInvalid);
            }

            if (policy.Mode == AuthorityMode.Primary && !policy.HasPrimary)
            {
                throw new ConfigException(
                    $"同步根 {folder.Id} 的 authority=primary 但没有写主端 id" +
                    "（authority 写 primary:<id>，或单独写 primary 字段）",
                    ErrorCode.ConfigInvalid);
            }

            // peer 是"无主"；带主端是自相矛盾的配置，多半是 authority 写漏了一半。
            if (policy.Mode == AuthorityMode.Peer && policy.HasPrimary)
            {
                throw new ConfigException(
                    $"同步根 {folder.Id} 的 authority=peer 不应再写 primary（peer 表示无主）",
                    ErrorCode.ConfigInvalid);
            }

            if (policy.HasPrimary && !knownDevices.Contains(policy.Primary.Short))
            {
                throw new ConfigException(
                    $"同步根 {folder.Id} 的主端 {policy.PrimaryText} 既不是本机也不是已配对设备",
                    ErrorCode.ConfigInvalid);
            }

            // 共享轴：**谁能看见这个目录**。默认 none（最小权限）。
            // 非法值判死：静默退回 none 会让"我以为共享了"变成"对方什么也看不到"，
            // 而那种失败只在对面报"没有共享目录"时才暴露，排查方向完全不在这里。
            var share = folder.Share ?? new ShareSection();

            // 未写 = read：老配置（只有 path/mode）不该因为新增字段就突然"不共享"。
            // 注意 read 的含义已经收窄：可读的是**已配对设备**；一台都没配对时
            // 谁都读不到（要放开必须显式 allowUnpaired），见 SharePolicy。
            // 显式 none 才是关闭 —— 只有用户亲口说"别共享"才拒绝对端，不靠字段缺失去猜。
            var shareText = string.IsNullOrWhiteSpace(share.Access) ? ShareAccesses.Read : share.Access;
            if (!ShareAccesses.TryParse(shareText, out var shareAccess))
            {
                throw new ConfigException(
                    $"同步根 {folder.Id} 的 share.access 非法：{PathGuard.SanitizeForLog(share.Access)}" +
                    "（可选 none / read）",
                    ErrorCode.ConfigInvalid);
            }

            var whitelist = ImmutableArray.CreateBuilder<DeviceId>();
            foreach (var idText in share.With ?? [])
            {
                if (string.IsNullOrWhiteSpace(idText))
                {
                    throw new ConfigException($"同步根 {folder.Id} 的共享白名单里有空 id", ErrorCode.ConfigInvalid);
                }

                if (!Authority.TryParseDevice(idText, out var sharedWith))
                {
                    throw new ConfigException(
                        $"同步根 {folder.Id} 的共享白名单里有非法 id：{PathGuard.SanitizeForLog(idText)}",
                        ErrorCode.ConfigInvalid);
                }

                // 白名单只该写"别人"。写本机是把方向搞反了 —— 那不是授权，是误解。
                if (Authority.TryParseDevice(device.Id, out var self) && sharedWith.Short == self.Short)
                {
                    throw new ConfigException(
                        $"同步根 {folder.Id} 的共享白名单里写了本机 id：白名单写的是「谁能访问我」，不应包含自己",
                        ErrorCode.ConfigInvalid);
                }

                if (!knownDevices.Contains(sharedWith.Short))
                {
                    throw new ConfigException(
                        $"同步根 {folder.Id} 的共享白名单里有未配对的设备：{PathGuard.SanitizeForLog(idText)}" +
                        "（未配对的设备连不上，写进来只会让人以为已经授权）",
                        ErrorCode.ConfigInvalid);
                }

                // 去重：同一台设备写两遍不改变语义，但会让"白名单有几条"这个数字骗人。
                var duplicate = false;
                foreach (var existing in whitelist)
                {
                    if (existing.Short == sharedWith.Short)
                    {
                        duplicate = true;
                        break;
                    }
                }

                if (!duplicate)
                {
                    whitelist.Add(sharedWith);
                }
            }

            // 不共享却写了白名单：自相矛盾的配置，多半是 access 写漏了。
            if (shareAccess == ShareAccess.None && whitelist.Count > 0)
            {
                throw new ConfigException(
                    $"同步根 {folder.Id} 的 share.access=none 却写了共享白名单（要么改成 read，要么删掉白名单）",
                    ErrorCode.ConfigInvalid);
            }

            // allowUnpaired 只在"没有可授权设备"时才有意义。另外两种组合里它永远不生效，
            // 留着它等于给操作员一个"我已经打开了"的错觉 —— 与 access=none 带白名单同一类错误。
            if (share.AllowUnpaired && shareAccess == ShareAccess.None)
            {
                throw new ConfigException(
                    $"同步根 {folder.Id} 的 share.allowUnpaired=true 与 share.access=none 矛盾" +
                    "（要临时发布请把 access 改成 read，或删掉 allowUnpaired）",
                    ErrorCode.ConfigInvalid);
            }

            if (share.AllowUnpaired && whitelist.Count > 0)
            {
                throw new ConfigException(
                    $"同步根 {folder.Id} 的 share.allowUnpaired=true 与共享白名单冲突" +
                    "（白名单说的是「只给这几台」，两者同时写 allowUnpaired 永远不生效）",
                    ErrorCode.ConfigInvalid);
            }

            folders[i] = folder with
            {
                Path = Path.GetFullPath(folder.Path),
                Mode = mode.ToConfigString(),
                Authority = policy.ToConfigString(),
                Primary = policy.PrimaryText,
                Share = new ShareSection
                {
                    Access = new SharePolicy(shareAccess, [.. whitelist], share.AllowUnpaired).ToConfigString(),
                    With = [.. whitelist.Select(d => d.Short.ToString("x16", CultureInfo.InvariantCulture))],

                    // 必须原样写回：少写这一行，"改一次共享设置就把临时发布开关关掉"，
                    // 而且关了之后表现成"对端连不上"，没人会想到是这里丢的。
                    AllowUnpaired = share.AllowUnpaired,
                },
            };
        }

        foreach (var peer in peers)
        {
            if (string.IsNullOrWhiteSpace(peer.DeviceId))
            {
                throw new ConfigException("对端缺少 deviceId", ErrorCode.ConfigInvalid);
            }
        }

        return cfg with
        {
            Device = device,
            Server = server,
            Index = index,
            Limits = limits,
            Preview = preview,
            Versioning = versioning,
            Folders = folders,
            Peers = peers,
        };
    }

    private static bool IsLoopbackPortFree(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            listener.Stop();
        }
    }
}
