using System.Diagnostics;
using FileSync.Core;
using FileSync.Storage;

namespace FileSync.Host;

/// <summary>
/// 失败项的人工出口（离线命令）：<c>--failures</c> 看，<c>--repair</c> 修。
///
/// 为什么这两条一起做：<c>FailureStore.ResolveAsync</c> 早就写在库里，但**没有任何调用点** ——
/// 也就是说"修复一条失败记录"这件事从来没有被任何入口触发过，记录只增不减
/// （<c>SweepAsync</c> 只清 <c>Resolved</c>，而这个状态同样没人写）。一条只在测试里被调用的
/// 业务方法，和一张只在 DDL 里出现的表，是同一种失败：**代码在，功能不在**。
///
/// <c>--repair</c> 不是"把失败行删掉"（那是掩盖），它按 R3 的语义做一遍真实复检：
/// 重新读盘建块表 → 可读才算修好（落块表 + 清失败记录 + 清 stale）；仍被独占就再加一次
/// attempts 并如实报告"还剩几条"。退出码 6 表示"跑完了但仍有失败项"，让脚本能判红。
/// </summary>
internal static class RepairCommand
{
    /// <summary>一次最多处理多少条失败记录。超过就先修这些，再跑一次 —— 不做无界循环。</summary>
    private const int MaxRows = 5000;

    /// <summary>退出码：0 全部回归；2 参数/找不到同步根；3 目录不存在；4 存储；5 配置；6 仍有失败项。</summary>
    public static async Task<int> RunAsync(RepairRequest request, CancellationToken ct)
    {
        var (db, config, code) = await PeerCommand
            .TryOpenStoreAsync(request.DbPath, request.ConfigPath)
            .ConfigureAwait(false);
        if (code != 0)
        {
            return code;
        }

        if (request.RelPath is { } rel && PathGuard.Check(rel) != PathCheck.Ok)
        {
            Console.Error.WriteLine($"--rel 必须是安全相对路径（不含 ..、不是绝对路径）：{rel}");
            return 2;
        }

        try
        {
            using var store = IndexStore.Open(db);
            store.Migrate();

            var folder = await PickFolderAsync(store, config, request.FolderId).ConfigureAwait(false);
            if (folder is null)
            {
                return 2;
            }

            if (!Directory.Exists(folder.LocalPath))
            {
                Console.Error.WriteLine($"同步根不存在：{folder.LocalPath}");
                return 3;
            }

            var failures = new FailureStore(store);
            var rows = await failures.ListAsync(folder.Id, state: null, MaxRows, ct).ConfigureAwait(false);

            var targets = request.RelPath is { } only
                ? rows.Where(r => string.Equals(r.RelPath, only, StringComparison.Ordinal)).ToArray()
                : [.. rows];

            var provider = new BlockMapProvider(store);
            var started = Stopwatch.StartNew();
            var repaired = 0;
            var cleared = 0;
            var remaining = 0;

            foreach (var row in targets)
            {
                ct.ThrowIfCancellationRequested();

                // 路径 → 条目：这一步以前查 path_cache（没有写入点，恒查不到），
                // 所以"清 stale"从来没有真正发生过。现在是逐段下探。
                var entry = await store.ResolvePathAsync(folder.Id, row.RelPath, ct).ConfigureAwait(false);

                if (entry is null)
                {
                    // 条目已不在索引里（目录被删/改名）：没有可修的对象，记录本身也该走。
                    // 这不是"修复成功"，单列一个 cleared 计数，免得把两件事混成一个好看的数字。
                    _ = await failures.ResolveAsync(folder.Id, row.RelPath, ct).ConfigureAwait(false);
                    cleared++;
                    continue;
                }

                var map = await provider
                    .BuildAsync(PathGuard.Join(folder.LocalPath, row.RelPath), ct)
                    .ConfigureAwait(false);

                if (map.IsLocked)
                {
                    // 还锁着：如实加一次 attempts，并保持 stale。
                    _ = await failures
                        .RecordUnreadableAsync(
                            new FileFailure(
                                folder.Id,
                                row.RelPath,
                                ErrorCode.SharingViolation,
                                FailurePhase.Hash,
                                row.Attempts,
                                Detail: "repair 复检：文件仍被独占"),
                            entry.Id,
                            ct)
                        .ConfigureAwait(false);
                    remaining++;
                    continue;
                }

                if (map.IsMissing)
                {
                    // 文件已经不在磁盘上：这不再是"读不到"，是待删除。
                    // 清掉失败记录，留给扫描/删除通路去处理墓碑 —— repair 不替它做决定。
                    _ = await failures.ResolveAsync(folder.Id, row.RelPath, ct).ConfigureAwait(false);
                    cleared++;
                    continue;
                }

                // 可读：先落块表（顺带把 stale 清掉），再删失败记录 + 清 blocked。
                await provider.PersistAsync(entry.Id, map, ct).ConfigureAwait(false);
                _ = await failures.ResolveAsync(folder.Id, row.RelPath, ct).ConfigureAwait(false);
                repaired++;
            }

            started.Stop();
            var stale = await store.CountStaleAsync(folder.Id, ct).ConfigureAwait(false);

            if (request.Json)
            {
                Console.WriteLine(
                    $"{{\"db\":\"{IndexerCommand.Esc(db)}\",\"folder\":\"{IndexerCommand.Esc(folder.Id)}\"," +
                    $"\"examined\":{targets.Length},\"repaired\":{repaired},\"cleared\":{cleared}," +
                    $"\"remaining\":{remaining},\"stale\":{stale},\"elapsedMs\":{started.ElapsedMilliseconds}}}");
            }
            else
            {
                Console.WriteLine($"索引库：{db}");
                Console.WriteLine($"文件夹：{folder.Id} → {folder.LocalPath}");
                Console.WriteLine(
                    $"回归：检查 {targets.Length} 条失败记录 → 修复 {repaired}，清除 {cleared}，" +
                    $"仍失败 {remaining}，不可读条目 {stale}，耗时 {started.ElapsedMilliseconds} ms");
            }

            return remaining == 0 ? 0 : 6;
        }
        catch (StorageException ex)
        {
            Console.Error.WriteLine($"回归失败：{ex.Message}");
            return 4;
        }
    }

    /// <summary>
    /// 选同步根：给了 <c>--folder</c> 就按它；没给则要求"配置里只有一个" —— 多根时凭猜选一个，
    /// 等于让用户在一份没看过的文件夹上执行修复。配置库与索引库可能不同步（配了但没扫过），
    /// 所以这里也走 <see cref="PeerCommand.ResolveFolderAsync"/>，它会顺手补建根条目。
    /// </summary>
    private static async ValueTask<FolderRow?> PickFolderAsync(
        IndexStore store,
        AppConfig config,
        string? folderId)
    {
        if (!string.IsNullOrWhiteSpace(folderId))
        {
            var byId = await PeerCommand.ResolveFolderAsync(store, config, folderId, path: null).ConfigureAwait(false);
            if (byId is null)
            {
                Console.Error.WriteLine($"找不到同步根：{folderId}");
            }

            return byId;
        }

        // Folders 是 IEnumerable（配置里可以没有、可以多个），先数一次再分支：
        // 在 foreach 之前把 Count() 物化，避免同一份惰性序列被枚举两遍。
        var total = config.Folders.Count();

        if (total == 1)
        {
            return await PeerCommand
                .ResolveFolderAsync(store, config, config.Folders.First().Id, path: null)
                .ConfigureAwait(false);
        }

        if (total == 0)
        {
            Console.Error.WriteLine("配置里没有任何同步根：先 --scan <目录>，或显式给 --folder <id>");
            return null;
        }

        Console.Error.WriteLine($"配置里有 {total} 个同步根，请用 --folder <id> 指定其中之一：");
        foreach (var section in config.Folders)
        {
            Console.Error.WriteLine($"  {section.Id}  {section.Path}");
        }

        return null;
    }
}

/// <summary><c>--repair</c> 的参数集合。</summary>
internal sealed record RepairRequest(
    string? DbPath,
    string? ConfigPath,
    string? FolderId,
    string? RelPath,
    bool Json);

/// <summary>
/// <c>--failures</c>：只读列出失败记录。
///
/// 与 <c>--repair</c> 分开而不是合成一条命令的 <c>--dry-run</c>：查询与修复的权限、
/// 退出码、幂等性都不同，合成一条会让"看一眼"也带上报错语义。
/// 不给 <c>--folder</c> 就跨所有同步根列出（人先要知道"坏在哪儿"才知道修哪个）。
/// </summary>
internal static class FailureListCommand
{
    private const int MaxRows = 500;

    public static async Task<int> RunAsync(FailureListRequest request, CancellationToken ct)
    {
        var (db, config, code) = await PeerCommand
            .TryOpenStoreAsync(request.DbPath, request.ConfigPath)
            .ConfigureAwait(false);
        if (code != 0)
        {
            return code;
        }

        try
        {
            using var store = IndexStore.Open(db);
            store.Migrate();

            var folderStore = new FolderStore(store);
            var folders = request.FolderId is { } only
                ? await ResolveOneAsync(store, config, only).ConfigureAwait(false)
                : await folderStore.ListAsync(ct).ConfigureAwait(false);
            if (folders is null)
            {
                return 2;
            }

            var failures = new FailureStore(store);
            var rows = new List<FailureView>();
            var stale = 0;

            foreach (var folder in folders)
            {
                rows.AddRange(await failures.ListAsync(folder.Id, state: null, MaxRows, ct).ConfigureAwait(false));
                stale += await store.CountStaleAsync(folder.Id, ct).ConfigureAwait(false);
            }

            if (request.Json)
            {
                var items = string.Join(',', rows.Select(ToJson));
                Console.WriteLine(
                    $"{{\"db\":\"{IndexerCommand.Esc(db)}\",\"stale\":{stale},\"count\":{rows.Count},\"rows\":[{items}]}}");
                return 0;
            }

            Console.WriteLine($"索引库：{db}");
            if (rows.Count == 0)
            {
                Console.WriteLine("没有失败记录。");
                return 0;
            }

            foreach (var row in rows)
            {
                Console.WriteLine(
                    $"{row.FolderId}\t{row.RelPath}\t{FailureStore.FormatCode(row.Code)}\t{row.Phase}\t" +
                    $"attempts={row.Attempts}\t{row.State}\t{row.Detail ?? "-"}");
            }

            Console.WriteLine($"共 {rows.Count} 条失败记录，不可读（stale=1）条目 {stale}。");
            return 0;
        }
        catch (StorageException ex)
        {
            Console.Error.WriteLine($"读取失败记录出错：{ex.Message}");
            return 4;
        }
    }

    /// <summary>一行失败记录 → JSON 对象。单独成方法只为让字段顺序一眼可读，不为了抽象。</summary>
    private static string ToJson(FailureView row)
    {
        var nextRetry = row.NextRetryUtc is { } value
            ? value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "null";
        var detail = row.Detail is null ? "null" : "\"" + IndexerCommand.Esc(row.Detail) + "\"";
        var code = FailureStore.FormatCode(row.Code);

        return $"{{\"folder\":\"{IndexerCommand.Esc(row.FolderId)}\"," +
               $"\"path\":\"{IndexerCommand.Esc(row.RelPath)}\"," +
               $"\"code\":\"{code}\",\"phase\":\"{row.Phase}\",\"attempts\":{row.Attempts}," +
               $"\"state\":\"{row.State}\",\"lastSeenUtc\":{row.LastSeenUtc}," +
               $"\"nextRetryUtc\":{nextRetry},\"detail\":{detail}}}";
    }

    /// <summary>把 <c>--folder</c> 解析成单元素序列；找不到返回 <c>null</c>（调用方判 2）。</summary>
    private static async ValueTask<IReadOnlyList<FolderRow>?> ResolveOneAsync(
        IndexStore store,
        AppConfig config,
        string folderId)
    {
        var folder = await PeerCommand.ResolveFolderAsync(store, config, folderId, path: null).ConfigureAwait(false);
        if (folder is not null)
        {
            return [folder];
        }

        Console.Error.WriteLine($"找不到同步根：{folderId}");
        return null;
    }
}

/// <summary><c>--failures</c> 的参数集合。</summary>
internal sealed record FailureListRequest(
    string? DbPath,
    string? ConfigPath,
    string? FolderId,
    bool Json);
