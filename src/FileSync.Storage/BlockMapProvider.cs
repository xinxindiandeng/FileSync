using FileSync.Core;

namespace FileSync.Storage;

/// <summary>
/// 块表的按需构建与缓存（STOR-M12 / STOR-M06 的 <c>BuildChangedAsync</c>）。
///
/// 为什么"按需"而不是"扫描时算"：扫描是 stat 级（100 万文件几秒），算块哈希要读全文件字节
/// （100 万文件是几小时）。把它们合成一步，扫描就不再是"随时可以跑"的东西，
/// 而"索引落后于磁盘"恰恰是同步系统最常见的故障源。
///
/// 缓存判据只看两件事：<c>entry.block_size</c>（块表由哪档 CDC 参数算出）与块长之和是否等于
/// <c>entry.size</c>。不引入额外代数，因为**条目一改内容就换 size/mtime**，
/// 而扫描会把 block_size 重置为策略值 0（见 <c>ScanIngestor</c>），两条路都能让缓存失效 ——
/// 失效是自愈的，不需要谁来"记得清缓存"。
///
/// **三段接口而不是一个 <c>GetOrBuildAsync</c>**：冷启动要的是"一批一起"，
/// 而这批里有的命中缓存、有的要读盘、有的读不到。把"取缓存 / 构建 / 落库"分开，
/// 调用方才能先批量查缓存、再并发构建未命中的、最后**一个事务**把整批写回去。
/// 单文件入口仍然保留，语义与拆分前完全一致。
/// </summary>
public sealed class BlockMapProvider
{
    private readonly IndexStore _store;

    public BlockMapProvider(IndexStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>
    /// 拿一个文件的块表：命中缓存就返回，否则读盘构建并落库。
    ///
    /// 文件在读到一半消失 → <see cref="BlockMap.Missing"/>；被独占 → <see cref="BlockMap.Locked"/>。
    /// 两者都**不落库**：把一次临时占用写成"这个文件没有块"，等于让对端以为文件是空的。
    /// </summary>
    public async ValueTask<BlockMap> GetOrBuildAsync(string fullPath, EntryRow entry, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        ArgumentNullException.ThrowIfNull(entry);

        var cached = await TryGetCachedAsync(entry, ct).ConfigureAwait(false);
        if (cached is not null)
        {
            return cached;
        }

        var fresh = await BuildAsync(fullPath, ct).ConfigureAwait(false);
        if (fresh.IsUnusable)
        {
            // 消失 / 被独占 / 正在被改：都不落库。写下去等于把一次瞬时状态当成长期事实 ——
            // 前两者会让对端以为文件是空的，后者会让读侧按错误的块边界取数据。
            return fresh;
        }

        await PersistAsync(new (long, BlockMap)[] { (entry.Id, fresh) }, ct).ConfigureAwait(false);
        return fresh;
    }

    /// <summary>
    /// 只查缓存，**不读盘**。命中返回块表，未命中返回 <c>null</c>。
    /// 版本位不对（CDC 参数换档）或块长合计与 size 不符，都算未命中 —— 前者是旧表，
    /// 后者是被截断过的表，两者读出来都会让"写完临时文件"永远等不到完成。
    /// </summary>
    public async ValueTask<BlockMap?> TryGetCachedAsync(EntryRow entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var expectedVersion = CdcParams.ForFileSize(entry.Size).Version;
        if (entry.BlockSize != expectedVersion)
        {
            return null;
        }

        var cached = await _store.GetBlocksAsync(entry.Id, ct).ConfigureAwait(false);
        return IsConsistent(cached, entry.Size)
            ? new BlockMap { Blocks = cached, CdcVersion = expectedVersion, Size = entry.Size }
            : null;
    }

    /// <summary>
    /// 一次查一批条目的缓存（冷启动用）。**只返回命中的那些**，未命中的不出现在结果里。
    /// 空块表 + 非空文件 = 未命中；空块表 + 空文件 = 命中（合法空文件）。
    /// </summary>
    public async ValueTask<Dictionary<long, BlockMap>> GetCachedBatchAsync(
        IReadOnlyList<EntryRow> entries,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var hits = new Dictionary<long, BlockMap>(entries.Count);
        var candidates = new List<EntryRow>(entries.Count);
        var ids = new List<long>(entries.Count);

        foreach (var entry in entries)
        {
            // 版本位不对的条目连查都不用查：块表是上一档参数算出来的，读出来也不能用。
            var expectedVersion = CdcParams.ForFileSize(entry.Size).Version;
            if (entry.BlockSize != expectedVersion)
            {
                continue;
            }

            candidates.Add(entry);
            ids.Add(entry.Id);
        }

        if (candidates.Count == 0)
        {
            return hits;
        }

        var rows = await _store.GetBlocksManyAsync(ids, ct).ConfigureAwait(false);
        foreach (var entry in candidates)
        {
            if (rows.TryGetValue(entry.Id, out var cached))
            {
                if (!IsConsistent(cached, entry.Size))
                {
                    continue;
                }
            }
            else if (entry.Size != 0)
            {
                // 没有块行 + 非空文件 = 缓存未命中。
                continue;
            }
            else
            {
                // 没有块行 + 空文件 = **命中**：空文件的块表本来就是空的。
                // 少了这一支，空文件每轮都会被当成未命中重新读盘、重新写库（而且写的是同一张空表）。
                cached = [];
            }

            hits[entry.Id] = new BlockMap
            {
                Blocks = cached,
                CdcVersion = entry.BlockSize,
                Size = entry.Size,
            };
        }

        return hits;
    }

    /// <summary>
    /// 读盘构建一张块表，**不落库**。什么时候写、和谁一起提交由调用方决定 ——
    /// 冷启动是"凑够 200 个文件再提交一次"，单文件路径是"算完立刻提交"。
    /// </summary>
    public ValueTask<BlockMap> BuildAsync(string fullPath, CancellationToken ct) =>
        BlockMapBuilder.BuildAsync(fullPath, ct);

    /// <summary>一张块表落库（单文件路径的收尾）。语义同 <see cref="IndexStore.ReplaceBlocksAsync"/>。</summary>
    public async ValueTask PersistAsync(long entryId, BlockMap map, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(map);
        await _store.ReplaceBlocksAsync(entryId, map.Blocks, map.CdcVersion, ct).ConfigureAwait(false);
    }

    /// <summary>一批块表在**一个事务**里落库。整批一次提交，是冷启动时间的主要来源。</summary>
    public ValueTask<int> PersistAsync(
        IReadOnlyList<(long EntryId, BlockMap Map)> items,
        CancellationToken ct) => _store.ReplaceBlocksBatchAsync(items, ct);

    /// <summary>块长之和必须等于条目大小。少一块就会让"接收侧写满临时文件"永远等不到完成。</summary>
    private static bool IsConsistent(IReadOnlyList<BlockRef> blocks, long size)
    {
        var total = 0L;
        foreach (var block in blocks)
        {
            if (block.Size <= 0 || block.Offset < 0)
            {
                return false;
            }

            total += block.Size;
        }

        // 空块表 + 空文件 → 0 == 0，是合法的空文件；空块表 + 非空文件 → 未命中。
        return total == size;
    }
}
