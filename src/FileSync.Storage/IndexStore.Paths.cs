using FileSync.Core;

namespace FileSync.Storage;

/// <summary>
/// 相对路径 → 条目（STOR-M02 的补充查询）。
///
/// **为什么是逐段下探，而不是一张 <c>path_cache</c> 表**：
/// 索引里路径根本不存（<c>entry</c> 只有 <c>(parent_id, name)</c>，这是 USN 重命名 O(1) 的前提），
/// 要按路径找人只有两条路 —— 要么每次改名都同步维护一张"路径 → id"的映射表，
/// 要么就地下探。前者在 <c>path_cache</c> 上被真试过一次：**没有任何写入点**，
/// 于是所有"按路径操作"的语句恒更新 0 行、还都是静默的（审计 P1-5）。
/// 这张表的失败不是实现漏了一行 INSERT，而是"缓存一个从根上就不该被缓存的东西"。
///
/// 逐段下探的成本是 O(深度) 次主键前缀查找（<c>UNIQUE(parent_id, name)</c>），
/// 深度 5–10 的文件就是 5–10 次 B 树定位。它只出现在**人工动作**上
/// （<c>--repair</c>、清理失败记录），不在扫描/传输热路径上 —— 为它维护一份缓存不划算，
/// 更不划算的是维护一份**没人写**的缓存。
///
/// 大小写：**精确匹配，不做 <c>COLLATE NOCASE</c> 兜底**。Windows 上 NTFS 允许按目录开启
/// 大小写敏感，而 <c>a.txt</c> 与 <c>A.txt</c> 在这套索引里是两条不同的记录
/// （<c>UNIQUE(parent_id, name)</c> 是二进制比较）。顺手放宽成不敏感匹配，
/// 会在"只有大小写不同"的目录里改错文件 —— 静默改错比报"找不到"坏得多。
/// 用户手里的路径来自 <c>--failures</c> 的输出，那个字符串本来就是库里的原样字节。
/// </summary>
public sealed partial class IndexStore
{
    /// <summary>
    /// 一条相对路径最多几段。Windows 上 256 层目录早已超过 <c>MAX_PATH</c> 数倍，
    /// 超过就当"不存在"而不是继续下探 —— 这是环路/畸形输入的保险丝，不是业务限制。
    /// </summary>
    private const int MaxPathSegments = 256;

    /// <summary>
    /// 把 <c>folder</c> 下的相对路径解析成条目行；任何一段不存在、或中间段不是目录 → <c>null</c>。
    /// 空路径、含 <c>..</c>、绝对路径（<see cref="PathGuard.Check"/> 不通过）一律 <c>null</c>：
    /// 这是"查不到"，不是"参数错误" —— 调用方都在做"存在就处理、不存在就跳过"。
    /// </summary>
    public ValueTask<EntryRow?> ResolvePathAsync(string folderId, string relPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ArgumentNullException.ThrowIfNull(relPath);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (relPath.Length == 0)
        {
            // 空路径指的是同步根自己。**必须在 PathGuard 之前判**：空串的判定结果是
            // `PathCheck.Empty`（不是 Ok），先走守卫就永远到不了这里。返回根条目而不是 null，
            // 否则调用方无法区分"根"与"不存在"，而根条目的 stale/blocked 同样需要能被清。
            return ResolveRootAsync(folderId, ct);
        }

        if (PathGuard.Check(relPath) != PathCheck.Ok)
        {
            return ValueTask.FromResult<EntryRow?>(null);
        }

        return ResolvePathCoreAsync(folderId, relPath, ct);
    }

    private async ValueTask<EntryRow?> ResolveRootAsync(string folderId, CancellationToken ct)
    {
        var root = await GetRootEntryIdAsync(folderId, ct).ConfigureAwait(false);
        return root > 0 ? await GetById(root, ct).ConfigureAwait(false) : null;
    }

    private async ValueTask<EntryRow?> ResolvePathCoreAsync(string folderId, string relPath, CancellationToken ct)
    {
        var root = await GetRootEntryIdAsync(folderId, ct).ConfigureAwait(false);
        if (root <= 0)
        {
            // 文件夹没建根条目：还没 --scan 过。没有树可下探。
            return null;
        }

        var parent = root;
        var start = 0;
        var segments = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var slash = relPath.IndexOf('/', start);
            var end = slash < 0 ? relPath.Length : slash;
            if (end == start || ++segments > MaxPathSegments)
            {
                // 空段（"a//b"、"a/"）与超深路径：都不该被当成"某一层叫空字符串的目录"。
                return null;
            }

            var row = await FindChildAsync(parent, relPath[start..end], ct).ConfigureAwait(false);
            if (row is null || slash < 0)
            {
                return row;
            }

            if (row.Type != EntryType.Directory)
            {
                // "a.txt/b"：中间段是文件，后面不可能还有子项。
                return null;
            }

            parent = row.Id;
            start = end + 1;
        }
    }

    /// <summary>
    /// 处于"不可读"状态的条目数（<c>stale=1</c> 且未删除）。给 <c>--failures</c> / <c>--repair</c>
    /// 一个可断言的数字：这条链路以前既没人写也没人读，只能靠"看样子没坏"。
    /// 走 <c>ix_entry_folder(folder_id, deleted, type)</c> 的前缀，不额外建索引。
    /// </summary>
    public ValueTask<int> CountStaleAsync(string folderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM entry
             WHERE folder_id = $folder AND deleted = 0 AND stale = 1
            """;
        command.Parameters.AddWithValue("$folder", folderId);

        using var reader = command.ExecuteReader();
        return ValueTask.FromResult(reader.Read() ? reader.GetInt32(0) : 0);
    }

    private ValueTask<long> GetRootEntryIdAsync(string folderId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = "SELECT root_entry_id FROM folder WHERE id = $id";
        command.Parameters.AddWithValue("$id", folderId);

        using var reader = command.ExecuteReader();
        return ValueTask.FromResult(reader.Read() ? reader.GetInt64(0) : 0L);
    }

    /// <summary>某一层的直接子项。列序与 <see cref="EntryColumns"/> 一致，构行复用 <c>ToEntry</c>。</summary>
    private ValueTask<EntryRow?> FindChildAsync(long parentId, string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var command = _write.CreateCommand();
        command.CommandText = EntryColumns + " FROM entry WHERE parent_id = $parent AND name = $name LIMIT 1";
        command.Parameters.AddWithValue("$parent", parentId);
        command.Parameters.AddWithValue("$name", name);

        using var reader = command.ExecuteReader();
        return ValueTask.FromResult<EntryRow?>(reader.Read() ? ToEntry(reader) : null);
    }
}
