using FileSync.Storage;

namespace FileSync.Engine;

/// <summary>
/// 文件夹状态（ENGN-M07-F1）。**只读**：取数不触发任何同步动作，
/// 因此 UI 每 2 秒轮询一次也不会改变系统状态。
/// </summary>
public sealed record FolderStatus(
    string FolderId,
    int Files,
    int Pending,
    int Conflicts,
    int Failures,
    long TotalBytes,
    DateTimeOffset LastActivity);

/// <summary>冲突一侧的证据视图。哈希为小写 HEX；旧库没有证据时为 null。</summary>
public sealed record ConflictSideView(
    string Device,
    DateTimeOffset ModifiedAt,
    long Size,
    string? Hash);

/// <summary>冲突视图（ENGN-M07-F2）。字段刻意保持"能展示"而不是"能执行"。</summary>
public sealed record ConflictView(
    long Id,
    string FolderId,
    string Path,
    string LoserPath,
    DateTimeOffset DetectedAt,
    ConflictSideView Local,
    ConflictSideView Remote);

/// <summary>全局状态（ENGN-M07-F4）。由各文件夹状态聚合，不另算一遍。</summary>
public sealed record GlobalStatus(
    int Folders,
    int Files,
    int Pending,
    int Conflicts,
    int Failures,
    long TotalBytes,
    DateTimeOffset LastActivity)
{
    /// <summary>
    /// 聚合规则：计数相加、字节相加、时间取最大。
    /// 时间取最大而不是"最后一次轮询时间"——后者会让"昨天同步完、今天没动"显示成刚刚同步。
    /// </summary>
    public static GlobalStatus Aggregate(IEnumerable<FolderStatus> folders)
    {
        var count = 0;
        var files = 0;
        var pending = 0;
        var conflicts = 0;
        var failures = 0;
        long bytes = 0;
        var last = DateTimeOffset.MinValue;

        foreach (var folder in folders)
        {
            count++;
            files += folder.Files;
            pending += folder.Pending;
            conflicts += folder.Conflicts;
            failures += folder.Failures;
            bytes += folder.TotalBytes;
            if (folder.LastActivity > last)
            {
                last = folder.LastActivity;
            }
        }

        return new GlobalStatus(count, files, pending, conflicts, failures, bytes, last);
    }
}

/// <summary>
/// ENGN-M07 状态与冲突查询。`Ui` 与 CLI 的**唯一**取数入口。
///
/// 依赖方向：ENGN → STOR。UI 不能直接引用 STOR（check-ui-deps 会拦），
/// 所以状态必须由这里算完再交给 IPC 契约 —— 这就是"一个数字只有一个来源"的编译期保证。
/// </summary>
public sealed class StatusReader(
    IndexStore index,
    FolderStore folders,
    ConflictStore conflicts,
    FailureStore failures)
{
    private const int FailurePageLimit = 500;

    private readonly IndexStore _index = index ?? throw new ArgumentNullException(nameof(index));
    private readonly FolderStore _folders = folders ?? throw new ArgumentNullException(nameof(folders));
    private readonly ConflictStore _conflicts = conflicts ?? throw new ArgumentNullException(nameof(conflicts));
    private readonly FailureStore _failures = failures ?? throw new ArgumentNullException(nameof(failures));

    /// <summary>
    /// 文件夹状态。<paramref name="folderId"/> 不存在时返回 null（不是抛错：查询不该失败）。
    ///
    /// 三个计数都必须带作用域：v0.4 之前这里调的是全库聚合，于是"两个文件夹"会显示成
    /// 两份一模一样的全库数字 —— 那是**错**，不是不精确。
    /// </summary>
    public async ValueTask<FolderStatus?> GetFolderStatusAsync(string folderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);

        if (await _folders.GetAsync(folderId, ct).ConfigureAwait(false) is null)
        {
            return null;
        }

        var stats = await _index.GetStatsAsync(folderId, ct).ConfigureAwait(false);
        var pending = await _index.CountPendingJournalAsync(folderId, ct).ConfigureAwait(false);
        var conflictCount = await _index.CountUnresolvedConflictsAsync(folderId, ct).ConfigureAwait(false);

        // 失败项只数不取全量：ListAsync 有 limit，超过 500 的极端情况会低估，
        // 但"失败数"是给人看的信号，不是精确账目；精确列表走 ListFailuresAsync。
        var failureList = await _failures.ListAsync(folderId, state: null, FailurePageLimit, ct).ConfigureAwait(false);

        var activity = stats.NewestMtimeUtc > 0
            ? new DateTimeOffset(stats.NewestMtimeUtc, TimeSpan.Zero).ToLocalTime()
            : DateTimeOffset.MinValue;

        return new FolderStatus(
            folderId,
            stats.Files,
            pending,
            conflictCount,
            failureList.Count,
            stats.TotalBytes,
            activity);
    }

    /// <summary>未解决冲突列表。<paramref name="folderId"/> 为 null 表示全部。</summary>
    public async ValueTask<IReadOnlyList<ConflictView>> ListConflictsAsync(string? folderId, CancellationToken ct)
    {
        var rows = await _conflicts.ListAsync(folderId, includeResolved: false, ct).ConfigureAwait(false);
        var list = new List<ConflictView>(rows.Count);

        foreach (var row in rows)
        {
            list.Add(new ConflictView(
                row.Id,
                row.FolderId,
                row.Path,
                row.LoserPath,
                DateTimeOffset.FromUnixTimeMilliseconds(row.DetectedUtc).ToLocalTime(),
                ToView(row.Local),
                ToView(row.Remote)));
        }

        return list;
    }

    private static ConflictSideView ToView(ConflictSideRow side) => new(
        side.Device,
        side.MtimeUtc > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(side.MtimeUtc).ToLocalTime()
            : DateTimeOffset.MinValue,
        side.Size,
        side.Hash is null ? null : Convert.ToHexString(side.Hash).ToLowerInvariant());

    /// <summary>
    /// 全局状态：逐个文件夹取一次状态再聚合。空文件夹列表是合法输入（新装机）。
    ///
    /// **诚实边界**：全局 = 各文件夹之和，所以 <c>folder_id</c> 为空的行（绑定作用域之前的旧库、
    /// 或未绑定的写入）不计入全局。这是刻意的：一个不属于任何文件夹的条目，出现在
    /// "我的文件总数"里只会让人以为它会被同步。全库口径仍然可用
    /// <see cref="IndexStore.GetStatsAsync(CancellationToken)"/> 拿到。
    /// </summary>
    public async ValueTask<GlobalStatus> GetGlobalStatusAsync(IReadOnlyList<string> folderIds, CancellationToken ct)
    {
        var statuses = new List<FolderStatus>(folderIds.Count);
        foreach (var folderId in folderIds)
        {
            var status = await GetFolderStatusAsync(folderId, ct).ConfigureAwait(false);
            if (status is not null)
            {
                statuses.Add(status);
            }
        }

        return GlobalStatus.Aggregate(statuses);
    }
}
