using System.Diagnostics;
using FileSync.Core;
using FileSync.Core.Diagnostics;
using FileSync.Engine;
using FileSync.Storage;

namespace FileSync.Host;

/// <summary>
/// 冷启动诊断（离线命令）：只做"建索引快照 + 算块表"，不联网、不监听。
///
/// 存在的理由：<c>--serve</c> 首次启动时的耗时几乎全在建块表上，而它同时又在做别的事
/// （加载身份、绑端口），一次失败或变慢说不清是哪一段。这条命令把那一小段单独量出来，
/// 于是"冷启动从 N 秒降到 M 秒"变成一个可以复跑的断言，而不是一句印象。
///
/// 输出口径（与 <c>--serve</c> 的摘要一致，便于对照）：
/// <list type="bullet">
/// <item><c>built</c> = 这次真的读盘算出来的块表数；<c>cached</c> = 直接命中的；</item>
/// <item><c>unreadable</c> = 文件不在/被独占（<c>Missing</c>/<c>Locked</c>，**不落库**）；</item>
/// <item><c>commits</c> = 块表事务次数，冷启动应当是 <c>ceil(文件数 / 200)</c> 而不是文件数。</item>
/// </list>
/// 进度一律写 stderr：stdout 要么是给人看的摘要，要么是 <c>--json</c> 的单行，两者都不该被进度打断。
/// </summary>
internal static class SnapshotCommand
{
    /// <summary>退出码：0 成功；2 参数/找不到同步根；3 目录不存在；4 存储；5 配置。</summary>
    public static async Task<int> RunAsync(SnapshotRequest request, CancellationToken ct)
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

            var folder = await PeerCommand
                .ResolveFolderAsync(store, config, request.FolderId, request.Path)
                .ConfigureAwait(false);
            if (folder is null)
            {
                ConsoleOut.Error("找不到要建立快照的同步根：给 --folder <id> 或 --path <目录>");
                return 2;
            }

            if (!Directory.Exists(folder.LocalPath))
            {
                ConsoleOut.Error($"同步根不存在：{folder.LocalPath}");
                return 3;
            }

            var printer = new SnapshotProgressPrinter();
            var commitsBefore = store.BlockTableCommits;
            var started = Stopwatch.StartNew();

            var snapshot = await IndexSnapshot.BuildAsync(
                store,
                folder,
                new BlockMapProvider(store),
                ct,
                includeTombstones: true,
                progress: printer,
                failures: new FailureStore(store)).ConfigureAwait(false);

            started.Stop();

            var tombstones = 0;
            var blocks = 0L;
            foreach (var file in snapshot.Files)
            {
                if (file.Row.Deleted)
                {
                    tombstones++;
                    continue;
                }

                blocks += file.Map.Blocks.Count;
            }

            foreach (var dir in snapshot.Directories)
            {
                if (dir.Row.Deleted)
                {
                    tombstones++;
                }
            }

            var progress = printer.Last;
            var commits = store.BlockTableCommits - commitsBefore;

            if (request.Json)
            {
                ConsoleOut.Line(
                    $"{{\"db\":\"{IndexerCommand.Esc(db)}\",\"folder\":\"{IndexerCommand.Esc(folder.Id)}\"," +
                    $"\"files\":{snapshot.Files.Count - tombstones},\"directories\":{snapshot.Directories.Count}," +
                    $"\"tombstones\":{tombstones},\"unreadable\":{progress.Unreadable}," +
                    $"\"unstable\":{progress.Unstable}," +
                    $"\"bytes\":{snapshot.TotalBytes},\"blocks\":{blocks}," +
                    $"\"built\":{progress.Built},\"cached\":{progress.Cached},\"commits\":{commits}," +
                    $"\"elapsedMs\":{started.ElapsedMilliseconds}}}");
                return 0;
            }

            ConsoleOut.Line($"索引库：{db}");
            ConsoleOut.Line($"文件夹：{folder.Id} → {folder.LocalPath}");
            ConsoleOut.Line(
                $"快照：文件 {snapshot.Files.Count - tombstones}，目录 {snapshot.Directories.Count}，" +
                $"字节 {snapshot.TotalBytes}，墓碑 {tombstones}，不可读 {progress.Unreadable}，" +
                $"读取期间在变 {progress.Unstable}");
            ConsoleOut.Line(
                $"块表：{blocks} 行（构建 {progress.Built}，缓存 {progress.Cached}），提交 {commits} 次，" +
                $"耗时 {started.ElapsedMilliseconds} ms");
            return 0;
        }
        catch (StorageException ex)
        {
            ConsoleOut.Error($"建立快照失败：{ex.Message}");
            return 4;
        }
    }
}

/// <summary>
/// 把引擎的累计计数打印成"每 5% 一行"。实现在这里而不是用 <see cref="Progress{T}"/>：
/// 后者会把回调 post 到线程池，行序可能与摘要交错（"最后的进度"打印在"耗时"之后）。
/// 直接同步调用 <see cref="Report"/> 就没有这个窗口。
/// </summary>
internal sealed class SnapshotProgressPrinter : IProgress<SnapshotProgress>
{
    private const int Steps = 20;

    private int _lastStep = -1;

    /// <summary>最后一次报告的计数。构建结束后用它取"构建/缓存/不可读"的最终值。</summary>
    public SnapshotProgress Last { get; private set; }

    public void Report(SnapshotProgress value)
    {
        Last = value;

        var step = value.FilesTotal <= 0
            ? Steps
            : (int)(value.FilesDone * (long)Steps / value.FilesTotal);

        // 最后一条必须打印（否则 99% → 100% 的收尾看不见），中间按 5% 节流。
        if (value.FilesDone != value.FilesTotal && step <= _lastStep)
        {
            return;
        }

        _lastStep = step;
        ConsoleOut.Error(
            $"  块表 {value.FilesDone}/{value.FilesTotal}" +
            $"（构建 {value.Built}，缓存 {value.Cached}，不可读 {value.Unreadable}，在变 {value.Unstable}）");

        // 进度行按 5% 节流，中间那些"在变"的数字会被盖掉；收尾时记一条结论，
        // 这样"这一轮有多少文件的块表没落下"在日志里能查到，而不用去猜最后一行。
        if (value.Unstable > 0
            && value.FilesDone == value.FilesTotal
            && HostDiagnostics.Log.IsEnabled(LogLevel.Info))
        {
            HostDiagnostics.Log.Log(
                LogEvents.SnapshotUnstable,
                LogLevel.Info,
                $"快照完成：{value.Unstable}/{value.FilesTotal} 个文件在构建期间被修改，块表未落库",
                [
                    new LogField("unstable", value.Unstable),
                    new LogField("filesTotal", value.FilesTotal),
                ]);
        }
    }
}

/// <summary><c>--snapshot</c> 的参数集合。</summary>
internal sealed record SnapshotRequest(
    string? DbPath,
    string? ConfigPath,
    string? FolderId,
    string? Path,
    bool Json);
