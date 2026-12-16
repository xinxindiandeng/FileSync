using FileSync.Core;

namespace FileSync.Engine;

/// <summary>
/// ENGN-M02 需求计算。**纯函数**：无状态、无 I/O、无时间、无随机 —— 全系统最该被测透的一段。
///
/// 判定树严格照开发文档 §7.2，三条容易写错的约束：
/// 1. `local.Unreadable` 必须**先于**任何删除判断 —— 读不到不等于删了（§11.5）；
/// 2. `remote.Deleted` 时若本地版本更新或并发，**内容赢**，不是删除赢（§12.2 第 6 行）；
/// 3. 两侧版本 `Equal` 判决 `None`：hash 差异应在更早一步用 hash 判等（§12.3 第 1 步），
///    走到这里还不同 hash 属于"版本没前进的元数据变化"，不做块传输。
/// </summary>
public static class NeedCalculator
{
    /// <summary>单条需求。</summary>
    /// <exception cref="InvalidOperationException">输入自相矛盾：远端已删除却仍带块映射。</exception>
    public static Need Calculate(in LocalEntry? local, in FileEntry remote)
    {
        if (remote.Deleted && remote.Blocks.Length > 0)
        {
            throw new InvalidOperationException(
                $"对端条目自相矛盾：{remote.Path} 已删除但仍有 {remote.Blocks.Length} 个块");
        }

        // 不可读优先于一切，包括"本地没有这条"。顺序写反过一次，后果是**数据丢失**：
        // 对端把"读不到"的文件标成 Invalid（没有块表），本地又没有同名条目 → 走"整份拉" →
        // 拉到 0 块 → 提交一个 0 字节文件。对端明明只是暂时读不了，这边却把它变成了空文件。
        // 所以这一支必须在 local is null 之前（B5 的负向对照就是这么发现的）。
        if (remote.Unreadable)
        {
            return Need.Unreadable;
        }

        // 本地根本没有这条：远端活着就整份拉，远端是墓碑就无事可做。
        if (local is null)
        {
            return remote.Deleted ? Need.None : Need.All;
        }

        var l = local.Value;

        if (l.Unreadable)
        {
            return Need.Unreadable;
        }

        if (l.Deleted)
        {
            if (remote.Deleted)
            {
                return Need.None;
            }

            // 本地墓碑 vs 远端内容：远端在删除之后又改过（Greater）或与之并发（Concurrent）
            // → **修改赢**（§12.2 第 6 行）：把远端内容拉回来，本机删除被撤销。
            // 这里曾返回 Need.Push —— 但本地是墓碑、没有任何内容可推，推送通路只计数不动作，
            // 结果是"对端的新内容永远不回来"（审计 §66.2 / §67）。
            // 只有"远端不比墓碑新"才允许把删除传播出去。
            var relation = remote.Version.Vector.Compare(l.Version.Vector);
            return relation is VersionRelation.Greater or VersionRelation.Concurrent
                ? Need.All
                : Need.DeletePropagate;
        }

        if (remote.Deleted)
        {
            var relation = l.Version.Vector.Compare(remote.Version.Vector);
            return relation is VersionRelation.Greater or VersionRelation.Concurrent
                ? Need.Push
                : Need.RemoteDeleted;
        }

        var cmp = l.Version.Vector.Compare(remote.Version.Vector);
        return cmp switch
        {
            VersionRelation.Equal => Need.None,
            VersionRelation.Greater => Need.Push,
            VersionRelation.Less => Partial(l.Blocks, remote.Blocks),
            _ => new Need(NeedKind.Conflict, null, remote.Version),
        };
    }

    /// <summary>
    /// 批量计算。比逐条 <see cref="Calculate"/> 多两件事：
    /// 1. `Partial` 会用**全库**块集合复核 —— 别的文件里有同 hash 块时，这一块不必取；
    /// 2. 补上"只有本地有"的路径（远端列表里没有 → 需要推送，除非它是墓碑）。
    /// </summary>
    public static IReadOnlyList<FileNeed> CalculateAll(LocalIndexView local, IReadOnlyList<FileEntry> remote)
    {
        var results = new List<FileNeed>(remote.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in remote)
        {
            seen.Add(entry.Path);
            LocalEntry? mine = local.Entries.TryGetValue(entry.Path, out var found) ? found : null;
            var need = Calculate(mine, entry);

            // 用全库块集合再收窄一次：本地任一文件已有该 hash，就不算"缺块"。
            if (need.Kind == NeedKind.Partial && mine is not null)
            {
                var missing = new List<int>();
                for (var i = 0; i < entry.Blocks.Length; i++)
                {
                    if (!local.KnownBlocks.Contains(entry.Blocks[i]))
                    {
                        missing.Add(i);
                    }
                }

                need = new Need(NeedKind.Partial, missing.ToArray());
            }

            results.Add(new FileNeed(entry.Path, need));
        }

        foreach (var (path, entry) in local.Entries)
        {
            if (seen.Contains(path) || entry.Deleted)
            {
                continue;
            }

            results.Add(new FileNeed(path, entry.Unreadable ? Need.Unreadable : Need.Push));
        }

        results.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));
        return results;
    }

    /// <summary>
    /// 只算"本地没有该 hash"的块下标。
    /// 缓冲不足返回负的**需求量**（<c>count = -need</c>），调用方据此扩容重试，而不是被截断。
    /// </summary>
    public static void MissingBlocks(in LocalEntry local, in FileEntry remote, Span<int> dst, out int count)
    {
        var have = new HashSet<BlockHash>(local.Blocks);
        var needed = 0;

        for (var i = 0; i < remote.Blocks.Length; i++)
        {
            if (have.Contains(remote.Blocks[i]))
            {
                continue;
            }

            if (needed < dst.Length)
            {
                dst[needed] = i;
            }

            needed++;
        }

        count = needed <= dst.Length ? needed : -needed;
    }

    private static Need Partial(BlockHash[] localBlocks, BlockHash[] remoteBlocks)
    {
        var have = new HashSet<BlockHash>(localBlocks);
        var missing = new List<int>();

        for (var i = 0; i < remoteBlocks.Length; i++)
        {
            if (!have.Contains(remoteBlocks[i]))
            {
                missing.Add(i);
            }
        }

        return new Need(NeedKind.Partial, missing.ToArray());
    }
}
