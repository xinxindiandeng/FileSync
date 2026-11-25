using FileSync.Core;
using FileSync.Storage;

namespace FileSync.Engine;

/// <summary>索引快照里的一个文件：条目行 + 块表。块表可能未构建（<see cref="BlockMap.IsMissing"/> 等）。</summary>
public sealed record SnapshotFile(string Path, EntryRow Row, BlockMap Map);

/// <summary>索引快照里的一个目录。目录不需要块表，但**必须出现在快照里**：
/// 空目录也是同步内容，只发文件会让对端丢掉整棵空目录。</summary>
public sealed record SnapshotDir(string Path, EntryRow Row);

/// <summary>
/// 块表构建的进度（给"首次 --serve 看起来像卡死"一个可解释的输出）。
/// 计数是**累计**的，最后一条的 <see cref="FilesDone"/> 一定等于 <see cref="FilesTotal"/>。
/// 引擎只报数字，怎么节流/写到哪儿由 Host 决定（引擎不碰 Console）。
/// </summary>
/// <param name="Unreadable">消失或被独占 —— 是"读不到"，会计入失败表（后者）。</param>
/// <param name="Unstable">读到了但构建期间文件在变（日志/下载）—— **不是错误**，
/// 只是这一轮的块表不能落库，下一轮重建。</param>
public readonly record struct SnapshotProgress(
    int FilesDone,
    int FilesTotal,
    int Built,
    int Cached,
    int Unreadable,
    int Unstable);

/// <summary>
/// 一个文件夹的索引快照（ENGN-M04 的输入端）：从根条目做 BFS，把 <c>(parent_id, name)</c>
/// 还原成 <c>/</c> 分隔的相对路径，并顺手把每个文件的块表取出来（按需构建）。
///
/// 为什么走 BFS 而不是递归 CTE：这条路径每连接一次就走一次，而 SQLite 的递归 CTE
/// 在 20 万条目上要把整棵树在 SQL 层展开再排序；BFS 只是 N 次 <c>GetChildren</c>，
/// 复用同一批预编译语句，且**内存里就有父子关系**，算相对路径不需要第二次查库。
///
/// **墓碑是可选的**（`includeTombstones`）：默认不带，因为"恢复/自查"场景只关心活着的条目；
/// 但同步通路两端都必须带 —— 不带就等于告诉对端"这个文件我这儿没有"，删除传不出去。
/// 删除的**可靠**来源仍是 USN（`SCAN-M02`）：全量扫描"旧行这次没出现"无法区分"真删了"与
/// "这个子目录没读权限"，在拿到逐目录的完整性信号前写墓碑，会把一次权限故障放大成全盘删除。
/// 所以墓碑只由"显式删除"（CLI/UI 确认、远端墓碑落库）产生，扫描不产生墓碑。
/// </summary>
public sealed class IndexSnapshot
{
    /// <summary>
    /// 冷启动时"一次提交覆盖多少个文件"。200 不是拍出来的：块表平均几十行，
    /// 200 个文件 ≈ 数千行，一个 WAL 事务放得下，而提交次数从"每个文件一次"降到"每 200 个一次"。
    /// </summary>
    private const int FilesPerChunk = 200;

    /// <summary>
    /// 读盘构建的并发度。4 是"盘能排上队、线程池不被压满"的折中：
    /// 构建是 CPU（FastCDC + SHA-256）与 I/O 交替，8 路在机械盘上只会互相抢磁头。
    /// </summary>
    private const int MaxConcurrentBuilds = 4;

    private readonly Dictionary<string, SnapshotFile> _files;
    private readonly Dictionary<string, SnapshotDir> _dirs;

    private IndexSnapshot(
        string folderId,
        string root,
        IReadOnlyList<SnapshotFile> files,
        IReadOnlyList<SnapshotDir> directories)
    {
        FolderId = folderId;
        Root = root;
        Files = files;
        Directories = directories;
        _files = new Dictionary<string, SnapshotFile>(files.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            _files[file.Path] = file;
        }

        _dirs = new Dictionary<string, SnapshotDir>(directories.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var dir in directories)
        {
            _dirs[dir.Path] = dir;
        }
    }

    public string FolderId { get; }

    /// <summary>同步根的本地绝对路径。拼块路径时用它，不从配置再取一次。</summary>
    public string Root { get; }

    public IReadOnlyList<SnapshotFile> Files { get; }

    public IReadOnlyList<SnapshotDir> Directories { get; }

    public long TotalBytes
    {
        get
        {
            var total = 0L;
            foreach (var file in Files)
            {
                total += file.Row.Size;
            }

            return total;
        }
    }

    /// <summary>
    /// 构建快照。<paramref name="provider"/> 为 null 时**不取块表**（只要路径与版本的场景，
    /// 比如接收侧在落库后自查"我有哪些文件"）。给了 provider 就会按需读盘算块哈希并落库。
    ///
    /// <paramref name="includeTombstones"/> 决定是否带上墓碑（<c>deleted=1</c> 的行）：
    /// <list type="bullet">
    /// <item><b>推送方必须带</b>。不带就等于"我这儿没有这个文件"，对端会把它当成"首次新增"重新拉回来 ——
    /// 删除永远传不出去，而且表现成"删了又自己长回来"。</item>
    /// <item><b>接收方也要带</b>。本地已有墓碑、对端又有内容时，<c>NeedCalculator</c> 才能判出
    /// "谁更新"；本地视图里看不见墓碑，就只能一律按"本地缺失"去拉。</item>
    /// </list>
    /// 墓碑目录**要递归**：接收方删目录的唯一判据是"目录里已经空了"，
    /// 子项墓碑不发出去，对端就永远删不空（`Deferred` 一直不消，目录成了永久残留）。
    /// 误删的担心由接收侧兜住：文件墓碑要过版本比较，目录只有空了才删。
    ///
    /// **块表走三段流水线**（冷启动从"每次提交"变成"每 200 文件一次提交"）：
    /// <list type="number">
    /// <item>BFS 只查库（N 次 <c>GetChildren</c>），先把"有哪些文件"收齐，块表留空占位；</item>
    /// <item>每 200 个文件一块：一条 <c>IN</c> 查询读缓存 → 未命中的 4 路并发读盘构建 →
    /// 整块**一个事务**写回 → 报一次进度；</item>
    /// <item>块表读不到的（文件被删/被独占）**不落库**，只在本轮标成 <c>Missing</c>/<c>Locked</c>；
    /// 被独占的还会记一行 <c>file_failure</c> 并置 <c>stale=1</c>（给了 <c>failures</c> 时）。</item>
    /// </list>
    /// 为什么必须分块而不是"先全查缓存再全构建"：缓存命中的块表也是内存，5 万个文件的块表
    /// 一次全读出来就是几百 MB；分块让峰值内存与批大小成正比，而不是与库大小成正比。
    ///
    /// <paramref name="failures"/> 决定"读不到"要不要**记账**：给了它，被独占的文件会写一行
    /// <c>file_failure</c> 并把条目置 <c>stale=1</c>（同事务）；不给就只是本轮标
    /// <see cref="BlockMap.Locked"/>，什么都不留。为什么要记：不记账的"读不到"在库里和
    /// "这个文件本来就没内容"完全一样，用户唯一能看到的只是"同步为什么没动静"。
    /// **<see cref="BlockMap.Missing"/> 不记账** —— 文件不在了不是错误，是待删的候选，
    /// 由扫描/删除通路处理；把它记成失败会让每轮快照都给"已删除"刷一次 attempts。
    /// </summary>
    public static async ValueTask<IndexSnapshot> BuildAsync(
        IndexStore store,
        FolderRow folder,
        BlockMapProvider? provider,
        CancellationToken ct,
        bool includeTombstones = false,
        IProgress<SnapshotProgress>? progress = null,
        FailureStore? failures = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(folder);

        var files = new List<SnapshotFile>();
        var dirs = new List<SnapshotDir>();
        var queue = new Queue<(long Id, string Path)>();
        queue.Enqueue((folder.RootEntryId, string.Empty));

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            var (parentId, parentPath) = queue.Dequeue();
            var children = await store
                .GetChildren(parentId, includeDeleted: includeTombstones, ct)
                .ConfigureAwait(false);

            foreach (var child in children)
            {
                var path = parentPath.Length == 0 ? child.Name : parentPath + "/" + child.Name;

                if (child.Deleted)
                {
                    // 墓碑：目录也**要递归**。理由不是"顺手"，而是接收方删目录的唯一判据是"它空了" ——
                    // 子项墓碑不发出去，对端就永远删不空，那一层目录就永远挂在那儿（Deferred 一直不消）。
                    if (child.Type == EntryType.Directory)
                    {
                        dirs.Add(new SnapshotDir(path, child));
                        queue.Enqueue((child.Id, path));
                    }
                    else if (child.Type == EntryType.File)
                    {
                        files.Add(new SnapshotFile(path, child, BlockMap.Missing));
                    }

                    continue;
                }

                if (child.Type == EntryType.Directory)
                {
                    dirs.Add(new SnapshotDir(path, child));
                    queue.Enqueue((child.Id, path));
                    continue;
                }

                if (child.Type != EntryType.File)
                {
                    // 符号链接：M1 不同步（跟随链接会把整棵树复制一遍，不跟随则目标无意义）。
                    continue;
                }

                // 块表留空占位，等 BFS 收齐后**分块**填（见 FillBlockMapsAsync）。
                files.Add(new SnapshotFile(path, child, BlockMap.Missing));
            }
        }

        if (provider is not null)
        {
            await FillBlockMapsAsync(provider, folder, files, progress, failures, ct).ConfigureAwait(false);
        }

        return new IndexSnapshot(folder.Id, folder.LocalPath, files, dirs);
    }

    /// <summary>
    /// 分块填块表：批量查缓存 → 并发建未命中的 → 整块一个事务写回 → 报进度。
    /// 例外语义与单文件路径一致：读盘失败（Missing/Locked）**不落库**，
    /// 意外的 I/O 异常仍然让整次构建失败（不把"磁盘坏了"伪装成"文件是空的"）。
    /// </summary>
    private static async ValueTask FillBlockMapsAsync(
        BlockMapProvider provider,
        FolderRow folder,
        List<SnapshotFile> files,
        IProgress<SnapshotProgress>? progress,
        FailureStore? failures,
        CancellationToken ct)
    {
        var total = files.Count;
        var done = 0;
        var built = 0;
        var cached = 0;
        var unreadable = 0;
        var unstable = 0;

        progress?.Report(new SnapshotProgress(0, total, 0, 0, 0, 0));

        for (var start = 0; start < total; start += FilesPerChunk)
        {
            ct.ThrowIfCancellationRequested();

            var count = Math.Min(FilesPerChunk, total - start);
            var rows = new EntryRow?[count];
            var live = new List<EntryRow>(count);

            for (var i = 0; i < count; i++)
            {
                var row = files[start + i].Row;
                if (row.Deleted)
                {
                    // 墓碑没有块表：不查、不建、不写（写了也会被当成"这个文件有内容"，删除就传不出去）。
                    continue;
                }

                rows[i] = row;
                live.Add(row);
            }

            var maps = new BlockMap?[count];
            var fromCache = new bool[count];

            var hits = await provider.GetCachedBatchAsync(live, ct).ConfigureAwait(false);
            for (var i = 0; i < count; i++)
            {
                if (rows[i] is { } row && hits.TryGetValue(row.Id, out var hit))
                {
                    maps[i] = hit;
                    fromCache[i] = true;
                }
            }

            var pending = new List<int>(count);
            for (var i = 0; i < count; i++)
            {
                if (rows[i] is not null && maps[i] is null)
                {
                    pending.Add(i);
                }
            }

            if (pending.Count > 0)
            {
                var fresh = new BlockMap[pending.Count];
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, pending.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentBuilds, CancellationToken = ct },
                    async (k, token) =>
                    {
                        var file = files[start + pending[k]];
                        fresh[k] = await provider
                            .BuildAsync(PathGuard.Join(folder.LocalPath, file.Path), token)
                            .ConfigureAwait(false);
                    }).ConfigureAwait(false);

                var persist = new List<(long, BlockMap)>(pending.Count);
                for (var k = 0; k < pending.Count; k++)
                {
                    var slot = pending[k];
                    var map = fresh[k];
                    maps[slot] = map;

                    // 只写"真的读到了块"的：把一次临时占用写成"这个文件没有块"，
                    // 等于让对端以为文件是空的，那一轮就白传了。Changing 同理 ——
                    // 它对应的是一份已经过期的快照，写进去只会让下一次取块全判 Mismatch。
                    if (!map.IsUnusable && rows[slot] is { } row)
                    {
                        persist.Add((row.Id, map));
                    }
                }

                if (persist.Count > 0)
                {
                    await provider.PersistAsync(persist, ct).ConfigureAwait(false);
                }
            }

            for (var i = 0; i < count; i++)
            {
                done++;
                if (rows[i] is null)
                {
                    continue; // 墓碑：Map 保持 Missing
                }

                var map = maps[i] ?? BlockMap.Missing;
                files[start + i] = files[start + i] with { Map = map };

                if (map.IsUnusable)
                {
                    if (map.IsChanging)
                    {
                        // 文件在构建期间被改了：**不记失败**。日志被追加、下载没结束都是正常现象，
                        // 把它记成"故障"会让失败表被日常写操作灌满，真正的问题反而找不到。
                        unstable++;
                        continue;
                    }

                    unreadable++;

                    // 只有"被独占"才记账：这是"文件在、内容读不出"的唯一形态。
                    // 记账失败绝不能中断快照 —— RecordUnreadableAsync 内部已经把写库异常吞成返回值 0，
                    // 这里不必也不该再包一层：吞两次和吞一次没有区别，只会掩盖第一次留下的日志。
                    if (map.IsLocked && failures is not null)
                    {
                        var file = files[start + i];
                        _ = await failures.RecordUnreadableAsync(
                            new FileFailure(
                                folder.Id,
                                file.Path,
                                ErrorCode.SharingViolation,
                                FailurePhase.Hash,
                                Attempts: 0,

                                // file_id 列存的是 **fs_file_id**（文件系统 id），不是 entry.id。
                                // 拿 entry.id 去填会写进一个语义完全不同的数字，将来按 file_id
                                // 反查条目就会指到另一个文件 —— 宁可不填。
                                Detail: "文件被其它程序独占，块表未建立"),
                            file.Row.Id,
                            ct).ConfigureAwait(false);
                    }
                }
                else if (fromCache[i])
                {
                    cached++;
                }
                else
                {
                    built++;
                }
            }

            progress?.Report(new SnapshotProgress(done, total, built, cached, unreadable, unstable));
        }
    }

    public bool TryGetFile(string path, out SnapshotFile file) => _files.TryGetValue(path, out file!);

    public bool TryGetDirectory(string path, out SnapshotDir dir) => _dirs.TryGetValue(path, out dir!);

    /// <summary>取一个文件的完整本地路径。路径先归一再拼，避免把对端给的字符串直接拼上去。</summary>
    public string GetFullPath(SnapshotFile file) => PathGuard.Join(Root, Normalize(file.Path));

    private static string Normalize(string path)
    {
        Span<char> scratch = stackalloc char[PathGuard.MaxTotalChars];
        return PathGuard.TryNormalize(path, scratch, out var written) ? scratch[..written].ToString() : path;
    }
}
