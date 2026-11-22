using FileSync.Core;
using FileSync.Storage;

namespace FileSync.Engine;

/// <summary>索引快照里的一个文件：条目行 + 块表。块表可能未构建（<see cref="BlockMap.IsMissing"/> 等）。</summary>
public sealed record SnapshotFile(string Path, EntryRow Row, BlockMap Map);

/// <summary>索引快照里的一个目录。目录不需要块表，但**必须出现在快照里**：
/// 空目录也是同步内容，只发文件会让对端丢掉整棵空目录。</summary>
public sealed record SnapshotDir(string Path, EntryRow Row);

/// <summary>
/// 一个文件夹的索引快照（ENGN-M04 的输入端）：从根条目做 BFS，把 <c>(parent_id, name)</c>
/// 还原成 <c>/</c> 分隔的相对路径，并顺手把每个文件的块表取出来（按需构建）。
///
/// 为什么走 BFS 而不是递归 CTE：这条路径每连接一次就走一次，而 SQLite 的递归 CTE
/// 在 20 万条目上要把整棵树在 SQL 层展开再排序；BFS 只是 N 次 <c>GetChildren</c>，
/// 复用同一批预编译语句，且**内存里就有父子关系**，算相对路径不需要第二次查库。
///
/// **不做墓碑**（诚实边界）：<see cref="IndexStore.GetChildren"/> 传 <c>includeDeleted: false</c>，
/// 所以快照里没有"已删除"的条目。删除传播需要 <c>ENGN-M06</c> 的墓碑基线与冲突判定，
/// 在它落地之前把墓碑发出去，等于让对端无条件删本地文件。
/// </summary>
public sealed class IndexSnapshot
{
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
    /// </summary>
    public static async ValueTask<IndexSnapshot> BuildAsync(
        IndexStore store,
        FolderRow folder,
        BlockMapProvider? provider,
        CancellationToken ct)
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
            var children = await store.GetChildren(parentId, includeDeleted: false, ct).ConfigureAwait(false);

            foreach (var child in children)
            {
                var path = parentPath.Length == 0 ? child.Name : parentPath + "/" + child.Name;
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

                var map = provider is null
                    ? BlockMap.Missing
                    : await provider
                        .GetOrBuildAsync(PathGuard.Join(folder.LocalPath, path), child, ct)
                        .ConfigureAwait(false);

                files.Add(new SnapshotFile(path, child, map));
            }
        }

        return new IndexSnapshot(folder.Id, folder.LocalPath, files, dirs);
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
