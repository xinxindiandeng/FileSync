using FileSync.Core;
using FileSync.Engine;
using FileSync.Scanner;
using FileSync.Storage;

namespace FileSync.Host;

/// <summary>
/// `fsyncd --scan &lt;目录&gt;`：把一条真实目录落进真实索引库，并打印**实测**计数。
///
/// 存在的理由：在 Engine 的同步循环跑起来之前，这是唯一一条"从磁盘到数据库"的完整通路。
/// 它让下面三件事可以被命令行验证，而不是靠单元测试自说自话：
///   1. 首次扫描新增了多少条；2. 立刻重扫是否 0 新增（id 稳定性）；
///   3. 索引库在进程退出后仍然可读（不像 DemoData 那样活在内存里）。
///
/// 不做的事：不建 journal、不算块哈希、不联网。这三件都属于 M3/M4，混进来会让这个命令
/// 从"可验证的落库"变成"半个引擎"，失败时也说不清是哪一段坏的。
/// </summary>
internal static class IndexerCommand
{
    /// <summary>默认索引库位置。与将来安装器的数据目录一致，先固定下来免得后面搬家。</summary>
    public static string DefaultDbPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FSync",
        "index.db");

    /// <summary>退出码：0 成功；2 参数错误；3 目录不存在；4 存储失败。</summary>
    public static async Task<int> RunAsync(
        string folderPath,
        string? dbPath,
        string? folderId,
        bool json,
        CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(folderPath);
        if (!Directory.Exists(fullPath))
        {
            Console.Error.WriteLine($"目录不存在：{fullPath}");
            return 3;
        }

        var db = string.IsNullOrWhiteSpace(dbPath) ? DefaultDbPath : Path.GetFullPath(dbPath);
        var directory = Path.GetDirectoryName(db);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 文件夹 id 必须跨次运行稳定，否则每次都会新建一棵树、把上一棵变成孤儿。
        var id = string.IsNullOrWhiteSpace(folderId) ? DeriveFolderId(fullPath) : folderId.Trim();

        try
        {
            using var store = IndexStore.Open(db);
            store.Migrate();

            var folders = new FolderStore(store);
            var label = Path.GetFileName(fullPath.TrimEnd('\\', '/'));
            var folder = await folders.UpsertAsync(
                id,
                string.IsNullOrWhiteSpace(label) ? id : label,
                fullPath,
                type: 0,
                blockPolicy: 0,
                ct).ConfigureAwait(false);

            var writer = new EntryBatchWriter(store);
            var ingestor = new ScanIngestor(store, writer, folder.RootEntryId, device: LocalDeviceId());
            var scanner = new FullScanner();

            var started = DateTimeOffset.Now;
            var summary = await scanner.ScanAsync(fullPath, ingestor, ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
            var elapsed = DateTimeOffset.Now - started;

            var stats = ingestor.Stats;
            var index = await store.GetStatsAsync(ct).ConfigureAwait(false);

            if (json)
            {
                // 手写单行 JSON：门禁只需要三个数字，为一个诊断命令引入序列化上下文不值当。
                // 路径里的反斜杠必须转义，否则 output 不是合法 JSON。
                Console.WriteLine(
                    $"{{\"db\":\"{Esc(db)}\",\"folder\":\"{Esc(folder.Id)}\",\"root\":{folder.RootEntryId}," +
                    $"\"files\":{summary.Files},\"directories\":{summary.Directories},\"skipped\":{summary.SkippedDirectories}," +
                    $"\"added\":{stats.Added},\"updated\":{stats.Updated},\"moved\":{stats.Moved}," +
                    $"\"unchanged\":{stats.Unchanged},\"skippedEntries\":{stats.Skipped}," +
                    $"\"indexFiles\":{index.Files},\"tombstones\":{index.DeletedFiles},\"bytes\":{index.TotalBytes}," +
                    $"\"elapsedMs\":{(long)elapsed.TotalMilliseconds}}}");
                return 0;
            }

            Console.WriteLine($"索引库：{db}");
            Console.WriteLine($"文件夹：{folder.Id} → {folder.LocalPath}（根条目 {folder.RootEntryId}）");
            Console.WriteLine($"扫描：文件 {summary.Files}，目录 {summary.Directories}，跳过 {summary.SkippedDirectories}，耗时 {elapsed.TotalMilliseconds:F0} ms");
            Console.WriteLine($"落库：新增 {stats.Added}，更新 {stats.Updated}，移动 {stats.Moved}，未变 {stats.Unchanged}，跳过 {stats.Skipped}");
            Console.WriteLine($"索引（全库）：文件 {index.Files}，墓碑 {index.DeletedFiles}，字节 {index.TotalBytes}");
            return 0;
        }
        catch (StorageException ex)
        {
            Console.Error.WriteLine($"索引失败：{ex.Message}");
            return 4;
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
    private static string Esc(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>
    /// 本机设备号。**现在是常量 1** —— 真正的设备身份在 CORE-M01 的 DeviceId 里，
    /// 需要首次启动时生成并持久化（配置文件的一部分，属 M3）。先用常量，
    /// 是为了让"版本计数器"这条路能被验证；多设备上线前必须换成真实 DeviceId。
    /// </summary>
    private static ulong LocalDeviceId() => 1;
}
