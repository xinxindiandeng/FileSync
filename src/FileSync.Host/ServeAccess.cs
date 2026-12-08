using System.Diagnostics;
using FileSync.Core;

namespace FileSync.Host;

/// <summary>
/// 一次 <c>--serve</c> 的**当前**授权状态：准入（谁能握手）+ 共享（谁能读）。
///
/// <para>
/// 为什么需要一个可变持有者，而不是启动时算两个不可变局部变量：**撤销权限不该等到重启**。
/// 以前是启动时读一次 <c>peers</c> / <c>share</c>，于是"把设备从列表里删掉"在进程重启前
/// 完全不生效 —— 用户以为已经收回了，对方其实还能一直读。这类"看起来已经撤销"的假象
/// 比"根本没提供撤销"更危险，因为它让人不再检查。
/// </para>
///
/// <para>
/// 刷新时机选在**每次握手判定的那一刻**（<see cref="Accepts"/>）：一次 <c>stat</c> 是每个
/// 握手都付得起的代价，而真正读整份配置只在文件确实变过时发生。不用后台轮询、不用
/// <c>FileSystemWatcher</c> —— 那些要么带来"最多晚 N 秒"的窗口，要么在容器/网络盘上行为不一样。
/// </para>
///
/// <para>
/// 失败的配置**不能让服务退回旧值**：那等于"改坏了配置 = 权限维持原样"，而用户以为改了。
/// 所以解析失败一律 <b>暂停接受新连接</b>（fail-closed），并在日志里说明"修复后自动恢复"。
/// </para>
/// </summary>
internal sealed class ServeAccess
{
    private readonly string _configPath;
    private readonly string _folderId;
    private readonly bool _allowUnpaired;

    /// <summary>启动时同步根的绝对路径：路径被改过就必须重启，不能拿旧快照当新路径用。</summary>
    private readonly string _initialPath;

    /// <summary>启动时配置里到底有没有这个同步根：临时根（<c>--path</c>）本来就没有条目。</summary>
    private readonly bool _hadSection;

    /// <summary>
    /// 串行 accept 循环实际上不会并发调用这里，但"当前"两字一旦被并发读到就会出
    /// 半新半旧的状态（准入换了、共享没换），所以照旧加锁 —— 成本是一次握手一次。
    /// </summary>
    private readonly object _sync = new();

    private PeerAdmission _admission;
    private SharePolicy _share;
    private string _blocked = string.Empty;
    private int _version;

    /// <summary>
    /// 上一次读到的配置原文（读不到时是 null）。
    ///
    /// 为什么比对内容而不是 <c>mtime</c> + 长度：文件系统的时间戳粒度差别很大
    /// （FAT 是 2 秒、部分网络盘更粗），"同一秒里保存了两份等长的配置"会被判成没变 ——
    /// 那正是"我明明删了设备，它还能连"的一种成因。配置只有几 KB，读一次比一次错误的
    /// 授权便宜得多。
    /// </summary>
    private string? _lastText;

    /// <summary>
    /// 上一次"请求路径刷新"的单调时刻（<see cref="Stopwatch.GetTimestamp"/>）。
    ///
    /// 为什么需要它：一次连接里会有成百上千次块请求，每次 stat 一遍配置是白付的 I/O。
    /// 但共享策略只在 TLS 握手（<see cref="Accepts"/>）刷新，复用连接后就不会再变了 ——
    /// 于是"会话寿命"会把吊销窗口从"下一次连接"拉长到"会话结束"。这里用 1 秒 TTL
    /// 在请求路径上补一次刷新，把窗口钉回"≤1 s + 一个在途请求"。
    /// </summary>
    private long _lastRefreshTicks;

    private ServeAccess(
        AppConfig config,
        string configPath,
        string folderId,
        bool allowUnpaired,
        string initialPath,
        bool hadSection,
        string? initialText)
    {
        _configPath = configPath;
        _folderId = folderId;
        _allowUnpaired = allowUnpaired;
        _initialPath = initialPath;
        _hadSection = hadSection;
        _lastText = initialText;

        _share = Resolve(config, folderId, allowUnpaired);
        _admission = PeerAdmission.FromConfig(
            [.. config.Peers.Select(p => p.DeviceId)],
            _share.AllowUnpaired);
        _blocked = BlockReasonOf(config);
        _lastRefreshTicks = Stopwatch.GetTimestamp();
    }

    public static ServeAccess Create(AppConfig config, string? configPath, string folderId, bool allowUnpaired)
    {
        var path = string.IsNullOrWhiteSpace(configPath) ? ConfigLoader.DefaultPath : Path.GetFullPath(configPath);
        var section = FindSection(config, folderId);
        var initialPath = section is null ? string.Empty : Path.GetFullPath(section.Path);

        return new ServeAccess(
            config,
            path,
            folderId,
            allowUnpaired,
            initialPath,
            hadSection: section is not null,
            ReadText(path));
    }

    /// <summary>当前的准入门槛。<b>每次都读最新值</b>，不要把它存进局部变量跨连接复用。</summary>
    public PeerAdmission Admission
    {
        get { lock (_sync) { return _admission; } }
    }

    /// <summary>
    /// 当前的共享策略。
    ///
    /// <b>刷新的触发点是 <see cref="Accepts"/></b>（每次 TLS 握手），不是读这个属性时。
    /// 这是有意的：块请求的出口闸也读它，而一次连接里会有成百上千次块请求 ——
    /// 在那里顺手读一次配置文件是白付的 I/O。真实链路上"先握手、再谈权限"是必然顺序，
    /// 所以策略在每次连接开始时一定是新的；而连接建立之后保持不变量，
    /// 正是"已建立的连接不受配置改动影响"这个语义的来源。
    /// </summary>
    public SharePolicy Share
    {
        get { lock (_sync) { return _share; } }
    }

    public bool OpenToAnyone
    {
        get { lock (_sync) { return _admission.OpenToAnyone; } }
    }

    /// <summary>非空 = 暂停服务，值就是给人看的原因（配置坏了 / 不再共享 / 路径变了 …）。</summary>
    public string Blocked
    {
        get { lock (_sync) { return _blocked; } }
    }

    /// <summary>策略版本号：每成功重载一次 +1。启动是 0。</summary>
    public int Version
    {
        get { lock (_sync) { return _version; } }
    }

    /// <summary>
    /// TLS 回调里的准入判定，同时是**热重载的触发点**：配置变了就在这次握手前重读。
    ///
    /// 拒绝的三种来源在这一层无法区分（都表现为握手失败），但调用方用
    /// <see cref="Blocked"/> 就能把"未配对"和"服务已暂停"分开 —— 这两种状态的
    /// 修法完全不同，日志里混成一句会让人去查网线。
    /// </summary>
    public bool Accepts(DeviceId candidate)
    {
        EnsureFresh();

        lock (_sync)
        {
            if (_blocked.Length > 0)
            {
                return false;
            }

            return _admission.Accepts(candidate);
        }
    }

    /// <summary>
    /// 请求路径上的惰性刷新：最多每 1 秒重读一次配置。
    ///
    /// 调用点在块请求出口（<c>PeerCommand</c> 服务循环），与 <see cref="Accepts"/> 共用
    /// 同一个 <see cref="EnsureFresh"/>。**只做限流，不改变授权语义** —— 判定仍然由
    /// 调用方各自 <c>Share.Decide</c> 现场做，不在这里缓存任何决定。
    /// </summary>
    public void RefreshIfStale()
    {
        var now = Stopwatch.GetTimestamp();
        var last = Volatile.Read(ref _lastRefreshTicks);
        if (now - last < Stopwatch.Frequency)
        {
            return;
        }

        // 多个连接可能同时到点：只让一个去读文件，其余的继续用手上的策略。
        if (Interlocked.CompareExchange(ref _lastRefreshTicks, now, last) != last)
        {
            return;
        }

        EnsureFresh();
    }

    /// <summary>启动与"配置已变更"时打印的一行，让"现在到底是什么状态"在日志里可核对。</summary>
    public string Describe()
    {
        lock (_sync)
        {
            return DescribeLocked();
        }
    }

    /// <summary>
    /// 共享策略的唯一解析入口（启动与热重载共用）。白名单留空 = 收窄到已配对设备；
    /// 连一台都没配对时才需要 <c>allowUnpaired</c> 显式放开。
    /// </summary>
    public static SharePolicy Resolve(AppConfig config, string folderId, bool allowUnpairedOverride)
    {
        var section = FindSection(config, folderId);
        var share = section?.Share;

        // 没有配置条目（临时根）：--serve 是显式发布动作，但**不因此放开设备限制** ——
        // 缺配置就"谁都能读"正是修掉的洞，临时根同样要显式 allowUnpaired。
        return SharePolicy.FromConfig(
            share?.Access ?? ShareAccesses.Read,
            share?.With ?? [],
            [.. config.Peers.Select(p => p.DeviceId)],

            // 命令行与配置是"或"关系：任何一个显式开启都算数（命令行用于门禁与临时发布）。
            (share?.AllowUnpaired ?? false) || allowUnpairedOverride);
    }

    private static FolderSection? FindSection(AppConfig config, string folderId) =>
        config.Folders.FirstOrDefault(f => string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase));

    /// <summary>读配置原文。读不到返回 null（调用方据此 fail-closed）。</summary>
    private static string? ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private void EnsureFresh()
    {
        // 一次握手读一次几 KB 的配置：比"每 N 秒轮询"简单，也没有"最多晚 N 秒"的窗口。
        var text = ReadText(_configPath);

        lock (_sync)
        {
            if (string.Equals(text, _lastText, StringComparison.Ordinal))
            {
                return;
            }
        }

        Reload(text);
    }

    private void Reload(string? text)
    {
        string notice;

        lock (_sync)
        {
            // 抢到锁之后复核：另一个线程可能已经重载过同一份内容。
            if (string.Equals(text, _lastText, StringComparison.Ordinal))
            {
                return;
            }

            _lastText = text;

            if (text is null)
            {
                // 不调用 LoadAsync：它会"文件不存在就写一份默认配置"，
                // 而在这里写文件等于替用户撤销后又悄悄重建，是更坏的行为。
                _blocked = "配置文件已不存在或读不到（要恢复请把配置写回；不会自动重建默认配置）";
                notice = $"配置已变更：{_blocked}";
            }
            else
            {
                AppConfig? fresh = null;
                string? error = null;

                try
                {
                    // 解析**刚才比对过的那份文本**：不再走 LoadAsync（它会再读一次文件，
                    // 于是"比对的是 T1、解析的是 T2"，且同步等 ReadAllTextAsync 会占住
                    // TLS 回调线程）。握手回调本来就是同步的，这里只需要一个纯解析。
                    fresh = ConfigLoader.Parse(text);
                }
                catch (Exception ex)
                {
                    // fail-closed：改坏的配置**不等于**"维持原权限"。否则"改坏了"与"改成了"
                    // 在外部完全一样，而用户以为自己的修改已经生效。
                    error = ex is ConfigException config
                        ? $"配置文件无法解析（{config.Code}）：{config.Message}"
                        : $"重新读取配置失败：{ex.Message}";
                }

                if (fresh is null)
                {
                    _blocked = $"{error}（已暂停接受新连接；修复后自动恢复，无需重启）";
                    notice = $"配置已变更：{_blocked}";
                }
                else
                {
                    _share = Resolve(fresh, _folderId, _allowUnpaired);
                    _admission = PeerAdmission.FromConfig(
                        [.. fresh.Peers.Select(p => p.DeviceId)],
                        _share.AllowUnpaired);
                    _blocked = BlockReasonOf(fresh);
                    _version++;

                    notice = _blocked.Length > 0
                        ? $"配置已变更，暂停服务（{_blocked}）"
                        : $"配置已变更（v{_version}）：{DescribeLocked()}";
                }
            }
        }

        // 日志放在锁外：Console 写失败或阻塞不该拖住正在等准入的握手。
        ConsoleOut.Line(notice);
    }

    /// <summary>调用方必须已持锁。</summary>
    private string DescribeLocked()
    {
        if (_blocked.Length > 0)
        {
            return $"暂停服务（{_blocked}）";
        }

        var share = _share.IsOpenToAllPeers
            ? "只读共享（对未配对设备开放）"
            : $"只读共享（{_share.With.Length} 台设备）";

        return $"{_admission.Describe()}；{share}";
    }

    /// <summary>
    /// 这次变更之后还能不能服务。注意**路径变化也算暂停**：索引快照是按旧路径建的，
    /// 换路径继续发等于把 A 目录的索引套在 B 目录上 —— 数据没错，但对端会以为
    /// "这两个目录是同一个"，之后的差异/删除会按错误的基准算。
    /// </summary>
    private string BlockReasonOf(AppConfig config)
    {
        var section = FindSection(config, _folderId);

        if (section is null)
        {
            // 临时根（--path）本来就没有配置条目，缺它不是错误。
            return _hadSection
                ? $"同步根 {_folderId} 已从配置里移除（要重新发布请加回配置后新开 --serve）"
                : string.Empty;
        }

        var path = Path.GetFullPath(section.Path);
        if (!string.Equals(path, _initialPath, StringComparison.OrdinalIgnoreCase))
        {
            return $"同步根路径已从 {PathGuard.SanitizeForLog(_initialPath)} 改成 {PathGuard.SanitizeForLog(path)}" +
                "：索引是按旧路径建的，需重启 --serve";
        }

        if (!_share.IsShared)
        {
            return "share.access 已改为 none（这个目录不再共享）";
        }

        if (_share.HasNoAuthorizedDevice)
        {
            return "共享了但没有任何设备可被授权（peers 为空，且没开 allowUnpaired）";
        }

        return string.Empty;
    }
}
