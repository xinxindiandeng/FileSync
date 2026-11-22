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

        var expectedVersion = CdcParams.ForFileSize(entry.Size).Version;

        if (entry.BlockSize == expectedVersion)
        {
            var cached = await _store.GetBlocksAsync(entry.Id, ct).ConfigureAwait(false);
            if (!IsConsistent(cached, entry.Size))
            {
                // 版本对但长度合计不对：块表被截断过（迁移/外部写入）。当缓存未命中处理。
            }
            else if (cached.Count > 0 || entry.Size == 0)
            {
                return new BlockMap { Blocks = cached, CdcVersion = expectedVersion, Size = entry.Size };
            }
        }

        var fresh = await BlockMapBuilder.BuildAsync(fullPath, ct).ConfigureAwait(false);
        if (fresh.IsMissing || fresh.IsLocked)
        {
            return fresh;
        }

        await _store.ReplaceBlocksAsync(entry.Id, fresh.Blocks, fresh.CdcVersion, ct).ConfigureAwait(false);
        return fresh;
    }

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

        return total == size;
    }
}
