using FileSync.Core;
using FileSync.Engine;
using FileSync.Scanner;
using FileSync.Storage;

namespace FileSync.Host;

/// <summary>
/// 落库命令族（HOST-M01-F2 的一支 + HOST-M03 的消费方）：
///
/// | 命令 | 作用 |
/// |---|---|
/// | <c>--scan &lt;目录&gt;</c> | 注册（可选）并扫描一个目录，打印实测计数 |
/// | <c>--scan-all</c> | 扫描配置里的全部同步根 |
/// | <c>--folders</c> | 列出配置里的同步根 + 各自的索引统计 |
///
/// 存在的理由：在 Engine 的同步循环跑起来之前，这是唯一一条"从磁盘到数据库"的完整通路。
/// 它让下面四件事可以被命令行验证，而不是靠单元测试自说自话：
///   1. 首次扫描新增了多少条；2. 立刻重扫是否 0 新增（id 稳定性）；
///   3. 索引库在进程退出后仍然可读；4. 每个文件夹的数字只算自己（ADR-016）。
///
/// 不做的事：不建 journal、不算块哈希、不联网。这三件都属于 M3/M4，混进来会让这个命令
/// 从"可验证的落库"变成"半个引擎"，失败时也说不清是哪一段坏的。
///
/// **配置是否被触碰**由调用方式决定：显式给了 <c>--db</c> 但没给 <c>--config</c> 时，这条命令
/// 视为"离线探针"，只读写那个库，绝不改动用户目录下的 fsync.json —— 门禁脚本每天跑几十次，
/// 不该在开发机上留下同步根。
/// </summary>
internal static class IndexerCommand
{
    /// <summary>默认索引库位置。与配置文件同目录，备份/迁移只有一个根。</summary>
    public static string DefaultDbPath => Path.Combine(ConfigLoader.DefaultDirectory, "index.db");

    /// <summary>退出码：0 成功；2 参数错误；3 目录不存在；4 存储失败；5 配置失败。</summary>
    public static async Task<int> ScanAsync(ScanRequest request, CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(request.Path);
        if (!Directory.Exists(fullPath))
        {
            Console.Error.WriteLine($"目录不存在：{fullPath}");
            return 3;
        }

        // 显式 --db 且没给 --config：离线模式，不读也不写配置。
        var useConfig = request.ConfigPath is not null || request.DbPath is null;
        AppConfig? config = null;
        if (useConfig)
        {
            var loaded = await TryLoadConfigAsync(request.ConfigPath, ct).ConfigureAwait(false);
            if (loaded.Config is null)
            {
                return loaded.ExitCode;
            }

            config = loaded.Config;
        }

        var db = string.IsNullOrWhiteSpace(request.DbPath)
            ? (config is null ? DefaultDbPath : ConfigLoader.ResolveDbPath(config, request.ConfigPath ?? ConfigLoader.DefaultPath))
            : Path.GetFullPath(request.DbPath);

        var directory = Path.GetDirectoryName(db);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 文件夹 id 必须跨次运行稳定，否则每次都会新建一棵树、把上一棵变成孤儿。
        // 优先级：命令行 > 配置里同路径的那条 > 从路径派生。
        var id = FirstNonEmpty(
            request.FolderId,
            config?.Folders.FirstOrDefault(f => PathsEqual(f.Path, fullPath))?.Id,
            DeriveFolderId(fullPath))!;

        var label = config?.Folders.FirstOrDefault(f => f.Id == id)?.Label;
        if (string.IsNullOrWhiteSpace(label))
        {
            label = Path.GetFileName(fullPath.TrimEnd('\\', '/'));
            if (string.IsNullOrWhiteSpace(label))
            {
                label = id;
            }
        }

        try
        {
            using var store = IndexStore.Open(db);
            store.Migrate();

            var folders = new FolderStore(store);
            var folder = await folders.UpsertAsync(id, label, fullPath, type: 0, blockPolicy: 0, ct).ConfigureAwait(false);

            var writer = new EntryBatchWriter(store, folder.Id);
            var ingestor = new ScanIngestor(store, writer, folder.RootEntryId, device: LocalDeviceId(config));
            var scanner = new FullScanner();

            var started = DateTimeOffset.Now;
            var summary = await scanner.ScanAsync(fullPath, ingestor, ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
            var elapsed = DateTimeOffset.Now - started;

            var stats = ingestor.Stats;
            var scoped = await store.GetStatsAsync(folder.Id, ct).ConfigureAwait(false);
            var global = await store.GetStatsAsync(ct).ConfigureAwait(false);

            // 配置写回放在扫描之后：扫描失败时不该先污染配置，让用户以为"已经加进去了"。
            var registered = false;
            if (config is not null)
            {
                var updated = RegisterFolder(config, folder, fullPath);
                if (!ReferenceEquals(updated, config))
                {
                    await ConfigLoader.SaveAsync(updated, request.ConfigPath ?? ConfigLoader.DefaultPath, ct).ConfigureAwait(false);
                    registered = true;
                }
            }

            if (request.Json)
            {
                Console.WriteLine(
                    $"{{\"db\":\"{Esc(db)}\",\"folder\":\"{Esc(folder.Id)}\",\"root\":{folder.RootEntryId}," +
                    $"\"files\":{summary.Files},\"directories\":{summary.Directories},\"skipped\":{summary.SkippedDirectories}," +
                    $"\"added\":{stats.Added},\"updated\":{stats.Updated},\"moved\":{stats.Moved}," +
                    $"\"unchanged\":{stats.Unchanged},\"skippedEntries\":{stats.Skipped}," +
                    $"\"folderFiles\":{scoped.Files},\"folderBytes\":{scoped.TotalBytes}," +
                    $"\"indexFiles\":{global.Files},\"tombstones\":{global.DeletedFiles},\"bytes\":{global.TotalBytes}," +
                    $"\"registered\":{(registered ? "true" : "false")}," +
                    $"\"elapsedMs\":{(long)elapsed.TotalMilliseconds}}}");
                return 0;
            }

            Console.WriteLine($"索引库：{db}");
            Console.WriteLine($"文件夹：{folder.Id} → {folder.LocalPath}（根条目 {folder.RootEntryId}）");
            Console.WriteLine($"扫描：文件 {summary.Files}，目录 {summary.Directories}，跳过 {summary.SkippedDirectories}，耗时 {elapsed.TotalMilliseconds:F0} ms");
            Console.WriteLine($"落库：新增 {stats.Added}，更新 {stats.Updated}，移动 {stats.Moved}，未变 {stats.Unchanged}，跳过 {stats.Skipped}");
            Console.WriteLine($"本文件夹：文件 {scoped.Files}，字节 {scoped.TotalBytes}");
            Console.WriteLine($"索引（全库）：文件 {global.Files}，墓碑 {global.DeletedFiles}，字节 {global.TotalBytes}");
            if (registered)
            {
                Console.WriteLine($"已写入配置：{request.ConfigPath ?? ConfigLoader.DefaultPath}");
            }

            return 0;
        }
        catch (StorageException ex)
        {
            Console.Error.WriteLine($"索引失败：{ex.Message}");
            return 4;
        }
    }

    /// <summary>扫描配置里的全部同步根。暂停的跳过 —— 暂停的语义就是"别调度它"。</summary>
    public static async Task<int> ScanAllAsync(string? configPath, string? dbPath, bool json, CancellationToken ct)
    {
        var loaded = await TryLoadConfigAsync(configPath, ct).ConfigureAwait(false);
        if (loaded.Config is null)
        {
            return loaded.ExitCode;
        }

        var config = loaded.Config;
        if (config.Folders.Length == 0)
        {
            Console.Error.WriteLine($"配置里没有同步根：{configPath ?? ConfigLoader.DefaultPath}");
            Console.Error.WriteLine("先跑一次：fsyncd --scan <目录>");
            return 2;
        }

        var active = config.Folders.Where(f => !f.Paused).ToArray();
        var results = new List<(string Id, int Exit)>();

        foreach (var folder in active)
        {
            // 顺序执行：单写连接下并发扫描只会互相等锁，没有收益。
            var request = new ScanRequest(folder.Path, dbPath, folder.Id, Json: false, configPath);
            var code = await ScanAsync(request, ct).ConfigureAwait(false);
            results.Add((folder.Id, code));
        }

        if (json)
        {
            var items = string.Join(',', results.Select(r =>
                $"{{\"id\":\"{Esc(r.Id)}\",\"exit\":{r.Exit}}}"));
            Console.WriteLine($"{{\"scanned\":{results.Count},\"failed\":{results.Count(r => r.Exit != 0)},\"folders\":[{items}]}}");
        }
        else
        {
            Console.WriteLine();
            Console.WriteLine($"共 {results.Count} 个同步根（跳过暂停的 {config.Folders.Length - active.Length} 个），失败 {results.Count(r => r.Exit != 0)} 个。");
        }

        return results.Any(r => r.Exit == 4) ? 4 : 0;
    }

    /// <summary>
    /// 列出配置里的同步根与各自的索引统计。**这是"按文件夹统计"的第一个真实消费者**：
    /// 两个文件夹的 Files 相加必须等于全库，而不是两个都等于全库。
    /// </summary>
    public static async Task<int> ListFoldersAsync(string? configPath, string? dbPath, bool json, CancellationToken ct)
    {
        var loaded = await TryLoadConfigAsync(configPath, ct).ConfigureAwait(false);
        if (loaded.Config is null)
        {
            return loaded.ExitCode;
        }

        var config = loaded.Config;
        var db = string.IsNullOrWhiteSpace(dbPath)
            ? ConfigLoader.ResolveDbPath(config, configPath ?? ConfigLoader.DefaultPath)
            : Path.GetFullPath(dbPath);

        try
        {
            using var store = IndexStore.Open(db);
            store.Migrate();

            var rows = new List<string>();
            var totalFiles = 0;
            long totalBytes = 0;

            foreach (var folder in config.Folders)
            {
                var stats = await store.GetStatsAsync(folder.Id, ct).ConfigureAwait(false);
                var pending = await store.CountPendingJournalAsync(folder.Id, ct).ConfigureAwait(false);
                var conflicts = await store.CountUnresolvedConflictsAsync(folder.Id, ct).ConfigureAwait(false);
                totalFiles += stats.Files;
                totalBytes += stats.TotalBytes;

                if (json)
                {
                    rows.Add(
                        $"{{\"id\":\"{Esc(folder.Id)}\",\"label\":\"{Esc(folder.Label)}\",\"path\":\"{Esc(folder.Path)}\"," +
                        $"\"paused\":{(folder.Paused ? "true" : "false")},\"files\":{stats.Files},\"bytes\":{stats.TotalBytes}," +
                        $"\"pending\":{pending},\"conflicts\":{conflicts}}}");
                }
                else
                {
                    rows.Add($"{folder.Id,-16} {folder.Label,-10} 文件 {stats.Files,7}  字节 {stats.TotalBytes,14}  待办 {pending,4}  冲突 {conflicts,3}  {(folder.Paused ? "已暂停" : "运行")}  {folder.Path}");
                }
            }

            if (json)
            {
                Console.WriteLine(
                    $"{{\"db\":\"{Esc(db)}\",\"count\":{config.Folders.Length},\"files\":{totalFiles},\"bytes\":{totalBytes}," +
                    $"\"folders\":[{string.Join(',', rows)}]}}");
                return 0;
            }

            Console.WriteLine($"索引库：{db}");
            Console.WriteLine($"同步根：{config.Folders.Length} 个（合计 文件 {totalFiles}，字节 {totalBytes}）");
            foreach (var row in rows)
            {
                Console.WriteLine(row);
            }

            return 0;
        }
        catch (StorageException ex)
        {
            Console.Error.WriteLine($"读取索引失败：{ex.Message}");
            return 4;
        }
    }

    /// <summary>
    /// 列出未解决的冲突及其两侧证据。只读：不裁决、不改文件。
    /// 这是"冲突证据"离开数据库的第一条通路，门禁与 UI 都能据此验证字段不是摆设。
    /// </summary>
    public static async Task<int> ListConflictsAsync(
        string? configPath,
        string? dbPath,
        string? folderId,
        bool json,
        CancellationToken ct)
    {
        var loaded = await TryLoadConfigAsync(configPath, ct).ConfigureAwait(false);
        if (loaded.Config is null)
        {
            return loaded.ExitCode;
        }

        var config = loaded.Config;
        var db = string.IsNullOrWhiteSpace(dbPath)
            ? ConfigLoader.ResolveDbPath(config, configPath ?? ConfigLoader.DefaultPath)
            : Path.GetFullPath(dbPath);

        try
        {
            using var store = IndexStore.Open(db);
            store.Migrate();

            var rows = await new ConflictStore(store).ListAsync(folderId, includeResolved: false, ct).ConfigureAwait(false);

            if (json)
            {
                var items = rows.Select(row =>
                    $"{{\"id\":{row.Id},\"folder\":\"{Esc(row.FolderId)}\",\"path\":\"{Esc(row.Path)}\"," +
                    $"\"loser\":\"{Esc(row.LoserPath)}\",\"detectedUtc\":{row.DetectedUtc}," +
                    $"\"localDevice\":\"{Esc(row.Local.Device)}\",\"localSize\":{row.Local.Size}," +
                    $"\"localMtimeUtc\":{row.Local.MtimeUtc},\"localHash\":{HashJson(row.Local.Hash)}," +
                    $"\"remoteDevice\":\"{Esc(row.Remote.Device)}\",\"remoteSize\":{row.Remote.Size}," +
                    $"\"remoteMtimeUtc\":{row.Remote.MtimeUtc},\"remoteHash\":{HashJson(row.Remote.Hash)}}}");

                Console.WriteLine(
                    $"{{\"db\":\"{Esc(db)}\",\"count\":{rows.Count},\"conflicts\":[{string.Join(',', items)}]}}");
                return 0;
            }

            Console.WriteLine($"索引库：{db}");
            Console.WriteLine($"未解决冲突：{rows.Count} 条");
            foreach (var row in rows)
            {
                Console.WriteLine(
                    $"#{row.Id} {row.Path} → {row.LoserPath}  本地 {row.Local.Device} {row.Local.Size} B " +
                    $"{HashText(row.Local.Hash)}  远端 {row.Remote.Device} {row.Remote.Size} B {HashText(row.Remote.Hash)}");
            }

            return 0;
        }
        catch (StorageException ex)
        {
            Console.Error.WriteLine($"读取冲突失败：{ex.Message}");
            return 4;
        }
    }

    private static string HashJson(byte[]? hash) =>
        hash is null ? "null" : $"\"{Convert.ToHexString(hash).ToLowerInvariant()}\"";

    private static string HashText(byte[]? hash) =>
        hash is null ? "(无哈希)" : Convert.ToHexString(hash).ToLowerInvariant();

    /// <summary>
    /// 把刚扫过的文件夹写进配置。**幂等**：已经存在且路径没变就返回原对象
    /// （调用方据此判断"要不要落盘"，避免每次扫描都重写一次配置）。
    /// </summary>
    private static AppConfig RegisterFolder(AppConfig config, FolderRow folder, string fullPath)
    {
        var existing = config.Folders.FirstOrDefault(f => f.Id == folder.Id);
        if (existing is not null
            && PathsEqual(existing.Path, fullPath)
            && existing.Label == folder.Label)
        {
            return config;
        }

        var next = existing is null
            ? new FolderSection { Id = folder.Id, Label = folder.Label, Path = fullPath }
            : existing with { Label = folder.Label, Path = fullPath };

        var folders = existing is null
            ? [.. config.Folders, next]
            : config.Folders.Select(f => f.Id == folder.Id ? next : f).ToArray();

        return config with { Folders = folders };
    }

    private static async ValueTask<(AppConfig? Config, int ExitCode)> TryLoadConfigAsync(
        string? configPath, CancellationToken ct)
    {
        try
        {
            var path = string.IsNullOrWhiteSpace(configPath) ? ConfigLoader.DefaultPath : configPath;
            return (await ConfigLoader.LoadAsync(path, ct).ConfigureAwait(false), 0);
        }
        catch (ConfigException ex)
        {
            Console.Error.WriteLine($"配置无效（{ex.Code}）：{ex.Message}");
            return (null, 5);
        }
    }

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
            // 配置里的路径可能带非法字符：当作"不相等"，不在这里抛。
            return false;
        }
    }

    /// <summary>
    /// 从路径派生稳定的文件夹 id。用叶子名而不是哈希：人能看懂，也方便 `--folder` 覆盖。
    /// 冲突（两个不同路径同名叶子）由调用方显式给 `--folder` 解决，不在这里猜。
    /// </summary>
    private static string DeriveFolderId(string fullPath)
    {
        var trimmed = fullPath.TrimEnd('\\', '/');
        var leaf = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(leaf))
        {
            // 盘根（D:\）没有叶子名，退回盘符。
            leaf = trimmed.Length >= 2 ? trimmed[..2] : "root";
        }

        var chars = leaf.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? char.ToLowerInvariant(c) : '-').ToArray();
        return "folder-" + new string(chars).Trim('-');
    }

    /// <summary>JSON 字符串转义：只要路径里出现反斜杠（Windows 必然出现）就必须做，否则输出不是合法 JSON。</summary>
    internal static string Esc(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>
    /// 本机设备号（版本向量的键）。取配置里设备身份的 <c>Short</c>：
    /// v0.4 之前是常量 1，那让"两台机器都用 1"变成必然——冲突裁决与因果比较都会因此退化。
    /// 配置缺失或指纹损坏时退回 1，并在调用方能看到的地方保持行为不变（不静默换身份）。
    /// </summary>
    private static ulong LocalDeviceId(AppConfig? config) =>
        config is not null && DeviceId.TryParse(config.Device.Id, out var id) ? id.Short : 1;
}

/// <summary>`--scan` 的参数集合。用记录而不是长参数表：调用方有三个（单目录/全部/门禁）时会立刻分不清顺序。</summary>
internal sealed record ScanRequest(string Path, string? DbPath, string? FolderId, bool Json, string? ConfigPath);
