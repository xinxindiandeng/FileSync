using FileSync.Core;
using FileSync.Transport;

namespace FileSync.Engine;

/// <summary>
/// 对端索引里的一条文件（含块表）。这是 <see cref="FileEntry"/> 的"可执行版本"：
/// <see cref="FileEntry"/> 只有块哈希（用于判定需求），这里多了偏移/长度（用于真正取块）。
/// </summary>
public sealed record RemoteFile(FileEntry Entry, long MtimeUtcTicks, IReadOnlyList<BlockRef> Blocks)
{
    public string Path => Entry.Path;

    public long Size => Blocks.Count == 0 ? 0 : Blocks[^1].Offset + Blocks[^1].Size;
}

/// <summary>
/// 一个对端的可用容量。M1 只用得上 <see cref="Device"/>：把文件摊到"负载最轻的对端"。
/// 速率与在途上限留给多源并行（<c>ENGN-M04</c> 的下一轮），现在填了也没人读 ——
/// 但字段先有，免得将来改签名把所有调用点翻一遍。
/// </summary>
public readonly record struct PeerCapacity(DeviceId Device, long BytesPerSecond = 0, int MaxInFlight = 0);

/// <summary>
/// 一个待传文件。<see cref="Wanted"/> 是**要取的块下标**：整份拉取时是全下标，
/// 将来做"本地复用"（CDC 的红利）时只留缺失的那几个。
///
/// <see cref="VersionBytes"/> 与 <see cref="Version"/> 是同一份数据的两种形态：
/// 前者原样落库（不能重新编码，编码差异会让版本比较永远不相等），后者用于比较。
/// </summary>
public sealed record TransferItem(
    string Path,
    long Size,
    long MtimeUtcTicks,
    byte[] VersionBytes,
    FileVersion Version,
    IReadOnlyList<BlockRef> Blocks,
    int[] Wanted);

/// <summary>计划里的一条：文件 + 从哪个对端取。</summary>
public sealed record PlannedFile(TransferItem Item, DeviceId Source);

/// <summary>
/// 传输计划（ENGN-M04）。空计划是合法结果（没有需求/没有可用对端），不是错误。
/// <see cref="ReindexPaths"/> 是"这一轮别传了，先重取索引"的清单（<c>Unavailable</c> 的产物）。
/// </summary>
public sealed record TransferPlan(
    string FolderId,
    IReadOnlyList<PlannedFile> Files,
    IReadOnlyList<string> ReindexPaths)
{
    public static TransferPlan Empty(string folderId) => new(folderId, [], []);

    public bool IsEmpty => Files.Count == 0;

    public long TotalBytes
    {
        get
        {
            var total = 0L;
            foreach (var file in Files)
            {
                total += file.Item.Size;
            }

            return total;
        }
    }

    public int TotalBlocks
    {
        get
        {
            var total = 0;
            foreach (var file in Files)
            {
                total += file.Item.Wanted.Length;
            }

            return total;
        }
    }
}

/// <summary>需求分类计数。<c>None</c> 与"跳过"分开记，是为了让"第二次拉取 0 传输"可断言。</summary>
public readonly record struct NeedTally(int All, int Partial, int None, int Conflict, int Push, int Deleted, int Unreadable)
{
    public int Total => All + Partial + None + Conflict + Push + Deleted + Unreadable;
}

/// <summary>一个并发条目：对端文件 + 本地一侧的版本。冲突编排需要两者都在手上。</summary>
public sealed record ConflictCandidate(RemoteFile File, LocalEntry Local);

/// <summary>
/// 选择结果：要传的条目 + 分类计数 + 要删的路径。
/// <see cref="Deletions"/> 只包含 **<c>RemoteDeleted</c>** 的路径 —— 即"对端有墓碑、本地有内容且本地没有更新"。
/// 本地墓碑压过远端内容（<c>DeletePropagate</c>）不进这里：那是"把删除推出去"，属于推送通路，
/// 与"删本地"是两件不同的事，混在一个列表里迟早会把方向搞反。
///
/// <see cref="Conflicts"/> 是并发条目，**不进传送计划**：先由 <c>ConflictCoordinator</c> 把败方改名，
/// 再由上层把胜方作为普通拉取项加入计划。混进 <see cref="Items"/> 会直接覆盖本地未同步的修改。
/// </summary>
public sealed record TransferSelection(IReadOnlyList<TransferItem> Items, NeedTally Tally)
{
    /// <summary>本轮应删除的本地相对路径（升序）。</summary>
    public IReadOnlyList<string> Deletions { get; init; } = [];

    /// <summary>本轮需要做冲突编排的条目。</summary>
    public IReadOnlyList<ConflictCandidate> Conflicts { get; init; } = [];
}

/// <summary>
/// 传输编排的两半之一（ENGN-M04）：**决定传什么、从谁那里传**。
/// 另一半是 <see cref="TransferExecutor"/>（真正搬字节）。
///
/// 拆开的理由：计划是纯函数（输入需求 + 容量，输出计划），可以用假对端穷举；
/// 执行要碰磁盘与网络，只能在集成测试里验证。混在一起会让"计划错了"和"I/O 失败了"
/// 变成同一种报错。
/// </summary>
public static class TransferPlanner
{
    /// <summary>
    /// 把远端快照 + 本地视图变成"要传什么"。判定完全交给 <see cref="NeedCalculator"/>，
    /// 这里只负责：把 <see cref="NeedKind"/> 翻译成"取哪些块"，并把不归本模块处理的需求计入 tally。
    ///
    /// **M1 的诚实边界**：<see cref="NeedKind.Partial"/> 也按整份拉取（<see cref="TransferItem.Wanted"/>
    /// 是全下标）。真正的"本地复用"要先在临时文件里把已有块从旧文件复制过来，那是
    /// <c>STOR-M06</c> 的下一项；现在这样做不会出错，只是多传了本来可以不传的块。
    /// </summary>
    public static TransferSelection Select(IReadOnlyList<RemoteFile> remote, LocalIndexView local)
    {
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(local);

        if (remote.Count == 0)
        {
            return new TransferSelection([], default);
        }

        var entries = new FileEntry[remote.Count];
        for (var i = 0; i < remote.Count; i++)
        {
            entries[i] = remote[i].Entry;
        }

        var needs = NeedCalculator.CalculateAll(local, entries);

        // CalculateAll 按路径排序后返回，不能按下标与 remote 对齐 —— 否则路径顺序一变就会把 A 的需求
        // 用到 B 上（"冲突"被当成"整份拉取"，直接覆盖本地未同步的修改）。
        var needsByPath = new Dictionary<string, Need>(needs.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in needs)
        {
            needsByPath[item.Path] = item.Need;
        }

        var items = new List<TransferItem>();
        var conflicts = new List<ConflictCandidate>();
        var deletions = new List<string>();
        var all = 0;
        var partial = 0;
        var none = 0;
        var conflict = 0;
        var push = 0;
        var deleted = 0;
        var unreadable = 0;

        foreach (var file in remote)
        {
            var need = needsByPath.TryGetValue(file.Path, out var found) ? found : Need.None;

            switch (need.Kind)
            {
                case NeedKind.All:
                case NeedKind.Partial:
                    if (ToTransferItem(file) is not { } item)
                    {
                        // 对端索引里没有块表（它也没构建）：这一条无法用块请求表达。
                        // 计为 Unreadable 而不是"成功传了 0 字节"。
                        unreadable++;
                        continue;
                    }

                    items.Add(item);

                    if (need.Kind == NeedKind.All)
                    {
                        all++;
                    }
                    else
                    {
                        partial++;
                    }

                    break;

                case NeedKind.None:
                    none++;
                    break;

                case NeedKind.Conflict:
                    conflict++;
                    if (local.Entries.TryGetValue(file.Path, out var mine))
                    {
                        conflicts.Add(new ConflictCandidate(file, mine));
                    }

                    break;

                case NeedKind.PushToPeer:
                case NeedKind.DeletePropagate:
                    push++;
                    break;

                case NeedKind.RemoteDeleted:
                    deleted++;
                    deletions.Add(file.Path);
                    break;

                default:
                    unreadable++;
                    break;
            }
        }

        deletions.Sort(StringComparer.Ordinal);
        return new TransferSelection(
            items,
            new NeedTally(all, partial, none, conflict, push, deleted, unreadable))
        {
            Deletions = deletions,
            Conflicts = conflicts,
        };
    }

    /// <summary>
    /// 把一条远端文件变成"整份拉取"的传输项。块表缺失（大小 &gt; 0 却没有块）返回 null：
    /// 这种条目无法用块请求表达，硬发会变成"成功传了 0 字节"。
    /// </summary>
    public static TransferItem? ToTransferItem(RemoteFile file)
    {
        ArgumentNullException.ThrowIfNull(file);

        if (file.Blocks.Count == 0 && file.Size > 0)
        {
            return null;
        }

        var wanted = new int[file.Blocks.Count];
        for (var b = 0; b < wanted.Length; b++)
        {
            wanted[b] = b;
        }

        return new TransferItem(
            file.Path,
            file.Size,
            file.MtimeUtcTicks,
            FileVersion.Encode(file.Entry.Version),
            file.Entry.Version,
            file.Blocks,
            wanted);
    }

    /// <summary>
    /// 分配下载源。策略是**贪心摊派**：按当前已分到的字节数最少者优先。
    /// 不用轮转 —— 轮转会让"一个 4 GB 文件后面跟着 100 个小文件"这种混合负载把大文件全压在一个 peer 上。
    ///
    /// <paramref name="peers"/> 为空 → 空计划（不是错误：连不上任何对端时，UI 该显示"等待对端"）。
    /// </summary>
    public static TransferPlan Plan(string folderId, IReadOnlyList<TransferItem> items, IReadOnlyList<PeerCapacity> peers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(peers);

        if (items.Count == 0 || peers.Count == 0)
        {
            return TransferPlan.Empty(folderId);
        }

        var load = new long[peers.Count];
        var planned = new List<PlannedFile>(items.Count);

        foreach (var item in items)
        {
            var pick = 0;
            for (var i = 1; i < load.Length; i++)
            {
                if (load[i] < load[pick])
                {
                    pick = i;
                }
            }

            load[pick] += item.Size;
            planned.Add(new PlannedFile(item, peers[pick].Device));
        }

        return new TransferPlan(folderId, planned, []);
    }

    /// <summary>
    /// 按失败结果修正计划（评审 P0-3）。
    ///
    /// <c>Unavailable</c> 的语义不是"重试"，而是"**索引过期了**"：这块在对方那里已经不存在。
    /// 所以这一条要从计划里摘掉并记进 <see cref="TransferPlan.ReindexPaths"/>，
    /// 让上层重新取该条目的最新 <see cref="FileEntry"/> 再算需求 —— 盲目重试只会得到同一个答案。
    ///
    /// 其余失败（超时/对端错误）保留在计划里，由执行器的换源逻辑处理。
    /// </summary>
    public static TransferPlan Repair(TransferPlan plan, string path, BlockFetchStatus status)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (status != BlockFetchStatus.Unavailable)
        {
            return plan;
        }

        var kept = new List<PlannedFile>(plan.Files.Count);
        foreach (var file in plan.Files)
        {
            if (!string.Equals(file.Item.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                kept.Add(file);
            }
        }

        var reindex = new List<string>(plan.ReindexPaths) { path };
        return plan with { Files = kept, ReindexPaths = reindex };
    }
}
