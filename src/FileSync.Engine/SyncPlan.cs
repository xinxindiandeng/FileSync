using FileSync.Core;

namespace FileSync.Engine;

/// <summary>
/// 一条路径上两侧版本的关系。这是**给人看**的结论，不是判定依据 ——
/// 判定仍然只由 <see cref="NeedCalculator"/> 做，这里只把它翻译成一句能读的话。
/// </summary>
public enum PlanRelation
{
    /// <summary>两侧版本相同。</summary>
    Same = 0,

    /// <summary>因果上本地更新（本地版本向量更大）。</summary>
    LocalNewer = 1,

    /// <summary>因果上远端更新。</summary>
    RemoteNewer = 2,

    /// <summary>并发修改：谁更新无法从因果判断，需要裁决。</summary>
    Concurrent = 3,

    /// <summary>只有本地有（远端既无内容也无墓碑）。</summary>
    LocalOnly = 4,

    /// <summary>只有远端有。</summary>
    RemoteOnly = 5,

    /// <summary>本地是墓碑（本机确认删了）。</summary>
    LocalDeleted = 6,

    /// <summary>远端是墓碑。</summary>
    RemoteDeleted = 7,

    /// <summary>一侧暂时读不到，本轮不动。</summary>
    Unreadable = 8,
}

/// <summary>本轮该做什么。UI 的"方向"列直接照这个显示，不再自己判。</summary>
public enum PlanAction
{
    None = 0,

    /// <summary>本地 → 远端。</summary>
    Push = 1,

    /// <summary>远端 → 本地。</summary>
    Pull = 2,

    /// <summary>双保留 + 冲突名。</summary>
    Conflict = 3,

    /// <summary>删本地（远端墓碑且本地无后续修改）。</summary>
    DeleteLocal = 4,

    /// <summary>把删除推给远端。</summary>
    DeleteRemote = 5,

    /// <summary>本轮不动：读不到，或被权威策略挡住。</summary>
    Blocked = 6,
}

/// <summary>并发条目里谁保留原名。None 表示不涉及裁决。</summary>
public enum PlanWinner
{
    None = 0,

    Local = 1,

    Remote = 2,

    /// <summary>无主，双保留：谁都不"赢"，两份都留。</summary>
    Both = 3,
}

/// <summary>
/// 同步计划里的一行 —— 「哪个文件最新、要同步到哪台设备」的唯一数据来源。
///
/// <see cref="Reason"/> 是给人看的一句话，必须**带数字或可比事实**（版本号/mtime），
/// 否则用户无法判断程序是不是在胡说。例如"两侧同时修改，主端是本机（版本 3 vs 3）"，
/// 而不是"冲突"两个字。
/// </summary>
public sealed record PlanRow(
    string Path,
    PlanRelation Relation,
    PlanAction Action,
    PlanWinner Winner,
    long LocalMtimeUtc,
    long RemoteMtimeUtc,
    ulong LocalVersion,
    ulong RemoteVersion,
    string PeerLabel,
    string Reason)
{
    /// <summary>这一行是否真的会在本轮产生字节流动（推送/拉取/删除）。</summary>
    public bool MovesData => Action is PlanAction.Push or PlanAction.Pull
        or PlanAction.DeleteLocal or PlanAction.DeleteRemote;

    /// <summary>
    /// 方向箭头用的展示文本：→ 对端 / ← 对端 / ⇄ 双保留。
    ///
    /// 这里只放"往哪边走"，不再带"（删除）""（双保留）"这类后缀 —— 动作列已经写明了
    /// 删本地/双保留，两列说同一件事既冗余又挤：加后缀后"⇄ 家用笔记本（双保留）"
    /// 在 120px 的方向列里会被截成"（双保…"，看起来像坏了。
    /// </summary>
    public string DirectionText => Action switch
    {
        PlanAction.Push => $"→ {PeerLabel}",
        PlanAction.Pull => $"← {PeerLabel}",
        PlanAction.DeleteRemote => $"→ {PeerLabel}",
        PlanAction.DeleteLocal => $"← {PeerLabel}",
        PlanAction.Conflict => $"⇄ {PeerLabel}",
        PlanAction.Blocked => "暂停",
        _ => "—",
    };
}

/// <summary>一份计划 + 统计。统计是给页头用的，避免 UI 再遍历一遍。</summary>
public sealed record SyncPlanView(
    string FolderId,
    string PeerLabel,
    IReadOnlyList<PlanRow> Rows)
{
    public static SyncPlanView Empty(string folderId, string peerLabel = "") =>
        new(folderId, peerLabel, []);

    public int Count(PlanAction action)
    {
        var n = 0;
        foreach (var row in Rows)
        {
            if (row.Action == action)
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>需要人处理的并发条目数（双保留）。</summary>
    public int Conflicts => Count(PlanAction.Conflict);

    /// <summary>本机将发出的条目数。</summary>
    public int Pushes => Count(PlanAction.Push) + Count(PlanAction.DeleteRemote);

    /// <summary>本机将接收的条目数。</summary>
    public int Pulls => Count(PlanAction.Pull) + Count(PlanAction.DeleteLocal);
}

/// <summary>
/// ENGN-M04 的姊妹：把"需求"翻译成"人话 + 方向"。
///
/// **它不判断谁新** —— 判定全部来自 <see cref="NeedCalculator"/>，这里只做：
/// 1. 归类（本地独有 / 远端独有 / 因果更新 / 并发）；
/// 2. 并发时用 <see cref="Authority.Decide"/> 说明谁保留原名；
/// 3. 生成一句带证据的原因。
///
/// 之所以不在这里重写一遍判定树：两份拷贝迟早漂移，而漂移的后果是
/// "界面说要推、实际在拉"—— 用户看到的方向和真正的字节流向相反，比不显示更糟。
/// </summary>
public static class SyncPlanner
{
    /// <summary>
    /// 生成计划。<paramref name="peer"/> 是本次连的对端，<paramref name="peerLabel"/> 只用于展示。
    ///
    /// 传 <see cref="LocalIndexView"/> 而不是条目字典，是为了让"块是否本地已有"这类判定
    /// 与真实传输保持一致（Partial 与 All 的区分会影响用户对"要传多少"的判断）。
    /// </summary>
    public static SyncPlanView Build(
        string folderId,
        LocalIndexView local,
        IReadOnlyList<FileEntry> remote,
        AuthorityPolicy policy,
        DeviceId self,
        DeviceId peer,
        string peerLabel = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);

        var byPath = new Dictionary<string, FileEntry>(remote.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in remote)
        {
            // 对端索引里同路径出现两次是上游的 bug；保留第一条并让后续覆盖会使结果依赖批顺序。
            byPath[entry.Path] = entry;
        }

        var rows = new List<PlanRow>(remote.Count);
        var needs = NeedCalculator.CalculateAll(local, remote);

        foreach (var item in needs)
        {
            var need = item.Need;
            var hasLocal = local.Entries.TryGetValue(item.Path, out var mine);
            var hasRemote = byPath.TryGetValue(item.Path, out var theirs);

            // 两侧都不存在只可能来自 CalculateAll 的"本地独有"分支，防御一下，不进 UI。
            if (!hasLocal && !hasRemote)
            {
                continue;
            }

            var relation = Classify(hasLocal ? mine : null, hasRemote ? theirs : null, need);
            var (action, winner) = DecideAction(need, hasLocal ? mine : null, hasRemote ? theirs : null, policy, self, peer);

            rows.Add(new PlanRow(
                item.Path,
                relation,
                action,
                winner,
                hasLocal ? mine.Version.MtimeUtcTicks : 0,
                hasRemote ? theirs.Version.MtimeUtcTicks : 0,
                // 版本号取"各自写了几次"：版本向量没有全局总数，单看某一台的计数器
                // 才是用户能对上号的数字（"我这改过 3 次，它改过 1 次"）。
                hasLocal ? mine.Version.Vector[self.Short] : 0,
                hasRemote ? theirs.Version.Vector[peer.Short] : 0,
                peerLabel,
                Explain(relation, action, winner, peerLabel, policy)));
        }

        // 稳定顺序：先"要动"的，再"冲突"，最后"无事"。同组内按路径。
        rows.Sort(static (a, b) =>
        {
            var byGroup = Group(a.Action).CompareTo(Group(b.Action));
            return byGroup != 0 ? byGroup : string.CompareOrdinal(a.Path, b.Path);
        });

        return new SyncPlanView(folderId, peerLabel, rows);
    }

    private static int Group(PlanAction action) => action switch
    {
        PlanAction.Conflict => 0,
        PlanAction.Push or PlanAction.Pull or PlanAction.DeleteLocal or PlanAction.DeleteRemote => 1,
        PlanAction.Blocked => 2,
        _ => 3,
    };

    /// <summary>
    /// 归类。墓碑优先于版本比较：一个"本地墓碑 vs 远端内容"的条目，
    /// 说它"远端更新"会误导 —— 用户关心的是"我删了、它又回来了"。
    /// </summary>
    private static PlanRelation Classify(LocalEntry? local, FileEntry? remote, Need need)
    {
        if (need.Kind == NeedKind.Unreadable)
        {
            return PlanRelation.Unreadable;
        }

        if (local is { } l)
        {
            if (l.Deleted)
            {
                return PlanRelation.LocalDeleted;
            }

            if (remote is { } r0 && r0.Deleted)
            {
                return PlanRelation.RemoteDeleted;
            }

            if (remote is not { } r)
            {
                return PlanRelation.LocalOnly;
            }

            return l.Version.Vector.Compare(r.Version.Vector) switch
            {
                VersionRelation.Equal => PlanRelation.Same,
                VersionRelation.Greater => PlanRelation.LocalNewer,
                VersionRelation.Less => PlanRelation.RemoteNewer,
                _ => PlanRelation.Concurrent,
            };
        }

        // 本地没有这条。
        if (remote is { Deleted: true })
        {
            return PlanRelation.Same;
        }

        return PlanRelation.RemoteOnly;
    }

    private static (PlanAction Action, PlanWinner Winner) DecideAction(
        Need need,
        LocalEntry? local,
        FileEntry? remote,
        AuthorityPolicy policy,
        DeviceId self,
        DeviceId peer)
    {
        switch (need.Kind)
        {
            case NeedKind.None:
                return (PlanAction.None, PlanWinner.None);

            case NeedKind.All:
            case NeedKind.Partial:
                return (PlanAction.Pull, PlanWinner.Remote);

            case NeedKind.PushToPeer:
                return (PlanAction.Push, PlanWinner.Local);

            case NeedKind.RemoteDeleted:
                return (PlanAction.DeleteLocal, PlanWinner.Remote);

            case NeedKind.DeletePropagate:
                return (PlanAction.DeleteRemote, PlanWinner.Local);

            case NeedKind.Conflict:
            {
                // 谁保留原名交给 Authority —— 与真正执行冲突编排时同一个纯函数，
                // 否则界面会说"主端赢"，而实际挪文件时用的是 mtime。
                if (local is not { } l || remote is not { } r)
                {
                    return (PlanAction.Conflict, PlanWinner.Both);
                }

                var verdict = Authority.Decide(
                    new ConflictSide(l.Version, self.Short, IsLocal: true, Name: string.Empty),
                    new ConflictSide(r.Version, peer.Short, IsLocal: false, Name: string.Empty),
                    policy);

                return (PlanAction.Conflict, verdict.Kind switch
                {
                    AuthorityVerdictKind.Left => PlanWinner.Local,
                    AuthorityVerdictKind.Right => PlanWinner.Remote,
                    _ => PlanWinner.Both,
                });
            }

            default:
                return (PlanAction.Blocked, PlanWinner.None);
        }
    }

    /// <summary>
    /// 一句话原因。**不拿两侧的版本计数器比大小** —— 版本向量的每个分量是"该设备写入次数"，
    /// A 改过 5 次、B 改过 1 次不代表 A 更新（两者互不包含时就是并发）。
    /// 所以这里只说结论与方向，"谁更新"的依据永远由 <see cref="NeedCalculator"/> 的因果比较给出。
    /// </summary>
    private static string Explain(
        PlanRelation relation,
        PlanAction action,
        PlanWinner winner,
        string peerLabel,
        AuthorityPolicy policy)
    {
        var target = string.IsNullOrEmpty(peerLabel) ? "对端" : peerLabel;

        return relation switch
        {
            PlanRelation.Same => "两侧一致",

            PlanRelation.LocalNewer => $"本地更新 → 发往 {target}",

            PlanRelation.RemoteNewer => $"{target} 更新 → 取回本地",

            PlanRelation.Concurrent => winner switch
            {
                PlanWinner.Local => $"双方同时修改；主端是本机（{policy.ToConfigString()}），本地保留原名",
                PlanWinner.Remote => $"双方同时修改；主端是{target}，它保留原名",
                _ => "双方同时修改且无主端：两份都保留",
            },

            PlanRelation.LocalOnly => $"仅本地有 → 发往 {target}",

            PlanRelation.RemoteOnly => $"仅 {target} 有 → 取回本地",

            PlanRelation.LocalDeleted => action switch
            {
                PlanAction.DeleteRemote => "本地已删除，且对端没有后续修改 → 删除同步过去",
                PlanAction.Push => "本地已删除，但对端在此之后改过 → 内容赢，恢复本地",
                _ => "本地已删除",
            },

            PlanRelation.RemoteDeleted => action switch
            {
                PlanAction.DeleteLocal => $"{target} 已删除，且本地没有后续修改 → 删除本地",
                PlanAction.Push => $"{target} 已删除，但本地改过 → 内容赢，推回去",
                _ => $"{target} 已删除",
            },

            _ => "一侧暂时读不到，本轮不动",
        };
    }
}
