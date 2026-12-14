using FileSync.Core;
using FileSync.Storage;

namespace FileSync.Engine;

/// <summary>
/// ENGN-M07 的写侧（文档里的 <c>ConflictCommands</c>）：把"用户选择保留哪一份"变成磁盘与索引动作。
///
/// 三个选项的语义：
/// <list type="bullet">
/// <item><b>KeepBoth</b>：两份都留，只把冲突标记为已裁决。下一轮双方各自拉取就会把冲突副本同步过去。</item>
/// <item><b>KeepRemote</b>：原路径保留远端胜者，本地败方副本进版本库后删除，并写墓碑。</item>
/// <item><b>KeepLocal</b>：败方副本覆盖原路径；版本 = 两侧向量合并后本地 +1，mtime 用败方的。
///       合并是必须的：只 +1 不合并，对端独有的计数会让版本仍是 Concurrent，冲突永远消不掉。</item>
/// </list>
///
/// **顺序**与 ENGN-M05 一致：先快照被覆盖的内容，再动磁盘，最后写索引。
/// 这里没有"回滚"：索引写失败时磁盘已经是用户选中的状态，下一次扫描会补索引。
/// </summary>
public sealed class ConflictCommands
{
    private readonly IndexStore _store;
    private readonly FolderStore _folders;
    private readonly ConflictStore _conflicts;
    private readonly ulong _deviceShort;
    private readonly TimeProvider _clock;
    private readonly VersionStrategy _versionStrategy;

    public ConflictCommands(
        IndexStore store,
        ulong deviceShort,
        TimeProvider? clock = null,
        VersionStrategy? versionStrategy = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _folders = new FolderStore(store);
        _conflicts = new ConflictStore(store);
        _deviceShort = deviceShort;
        _clock = clock ?? TimeProvider.System;
        _versionStrategy = versionStrategy ?? VersionStrategy.Staggered;
    }

    /// <summary>冲突不存在或已裁决返回 false —— 调用方据此提示"状态已变，请刷新"。</summary>
    public async ValueTask<bool> ResolveAsync(
        long conflictId,
        ConflictChoice choice,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(conflictId);

        var conflict = await _conflicts.GetAsync(conflictId, ct).ConfigureAwait(false);
        if (conflict is null || conflict.Resolved)
        {
            return false;
        }

        var folder = await _folders.GetAsync(conflict.FolderId, ct).ConfigureAwait(false);
        if (folder is null)
        {
            return false;
        }

        return choice switch
        {
            ConflictChoice.KeepBoth => await KeepBothAsync(conflict, folder, ct).ConfigureAwait(false),
            ConflictChoice.KeepRemote => await KeepRemoteAsync(conflict, folder, ct).ConfigureAwait(false),
            ConflictChoice.KeepLocal => await KeepLocalAsync(conflict, folder, ct).ConfigureAwait(false),
            _ => false,
        };
    }

    private async ValueTask<bool> KeepBothAsync(
        ConflictRow conflict,
        FolderRow folder,
        CancellationToken ct)
    {
        if (!TryFullPath(folder, conflict.Path, out var originalFull)
            || !TryFullPath(folder, conflict.LoserPath, out var loserFull)
            || !File.Exists(originalFull)
            || !File.Exists(loserFull))
        {
            return false;
        }

        return await _conflicts.ResolveAsync(conflict.Id, ConflictChoice.KeepBoth, ct).ConfigureAwait(false);
    }

    private async ValueTask<bool> KeepRemoteAsync(
        ConflictRow conflict,
        FolderRow folder,
        CancellationToken ct)
    {
        if (!TryFullPath(folder, conflict.Path, out var originalFull)
            || !File.Exists(originalFull)
            || !TryFullPath(folder, conflict.LoserPath, out var loserFull))
        {
            return false;
        }

        var snapshot = await IndexSnapshot
            .BuildAsync(_store, folder, provider: null, ct, includeTombstones: true)
            .ConfigureAwait(false);

        if (File.Exists(loserFull))
        {
            var versioner = new Versioner(folder.LocalPath, _clock);
            try
            {
                var backup = await versioner
                    .SnapshotAsync(
                        new VersionRequest(
                            folder.Id,
                            conflict.LoserPath,
                            _deviceShort,
                            _versionStrategy),
                        ct)
                    .ConfigureAwait(false);

                if (backup is null or { Length: 0 })
                {
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }

            try
            {
                File.Delete(loserFull);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        if (snapshot.TryGetFile(conflict.LoserPath, out var loserRow)
            && !loserRow.Row.Deleted
            && FileVersion.TryDecode(loserRow.Row.Version, out var loserVersion))
        {
            var tombstone = new FileVersion(
                loserVersion.Vector.Increment(_deviceShort),
                loserVersion.MtimeUtcTicks);

            await _store.ApplyRemoteAsync(
                folder.Id,
                folder.RootEntryId,
                [
                    new RemoteEntryWrite(
                        conflict.LoserPath,
                        EntryType.File,
                        0,
                        tombstone.MtimeUtcTicks,
                        FileVersion.Encode(tombstone),
                        Deleted: true,
                        []),
                ],
                ct).ConfigureAwait(false);
        }

        return await _conflicts.ResolveAsync(conflict.Id, ConflictChoice.KeepRemote, ct).ConfigureAwait(false);
    }

    private async ValueTask<bool> KeepLocalAsync(
        ConflictRow conflict,
        FolderRow folder,
        CancellationToken ct)
    {
        if (!TryFullPath(folder, conflict.Path, out var originalFull)
            || !TryFullPath(folder, conflict.LoserPath, out var loserFull)
            || !File.Exists(loserFull))
        {
            return false;
        }

        var snapshot = await IndexSnapshot
            .BuildAsync(_store, folder, provider: null, ct, includeTombstones: true)
            .ConfigureAwait(false);

        if (!snapshot.TryGetFile(conflict.LoserPath, out var loserRow)
            || !FileVersion.TryDecode(loserRow.Row.Version, out var loserVersion))
        {
            return false;
        }

        FileVersion? originalVersion = null;
        if (snapshot.TryGetFile(conflict.Path, out var winnerRow)
            && !winnerRow.Row.Deleted
            && FileVersion.TryDecode(winnerRow.Row.Version, out var decodedWinner))
        {
            originalVersion = decodedWinner;
        }

        if (File.Exists(originalFull))
        {
            var versioner = new Versioner(folder.LocalPath, _clock);
            try
            {
                var backup = await versioner
                    .SnapshotAsync(
                        new VersionRequest(
                            folder.Id,
                            conflict.Path,
                            _deviceShort,
                            _versionStrategy),
                        ct)
                    .ConfigureAwait(false);

                if (backup is null or { Length: 0 })
                {
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        try
        {
            File.Move(loserFull, originalFull, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        long size;
        try
        {
            size = new FileInfo(originalFull).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        // 合并后本地 +1：结果同时支配两侧，且"本地做过一次裁决"这一事实可见。
        var baseVector = originalVersion?.Vector ?? loserVersion.Vector;
        var merged = new FileVersion(
            baseVector.Merge(loserVersion.Vector).Increment(_deviceShort),
            loserVersion.MtimeUtcTicks);

        var loserTombstone = new FileVersion(
            loserVersion.Vector.Increment(_deviceShort),
            loserVersion.MtimeUtcTicks);

        await _store.ApplyRemoteAsync(
            folder.Id,
            folder.RootEntryId,
            [
                new RemoteEntryWrite(
                    conflict.Path,
                    EntryType.File,
                    size,
                    merged.MtimeUtcTicks,
                    FileVersion.Encode(merged),
                    Deleted: false,
                    []),
                new RemoteEntryWrite(
                    conflict.LoserPath,
                    EntryType.File,
                    0,
                    loserTombstone.MtimeUtcTicks,
                    FileVersion.Encode(loserTombstone),
                    Deleted: true,
                    []),
            ],
            ct).ConfigureAwait(false);

        return await _conflicts.ResolveAsync(conflict.Id, ConflictChoice.KeepLocal, ct).ConfigureAwait(false);
    }

    private static bool TryFullPath(FolderRow folder, string relativePath, out string full)
    {
        Span<char> scratch = stackalloc char[PathGuard.MaxTotalChars];
        if (!PathGuard.TryNormalize(relativePath, scratch, out var written) || written == 0)
        {
            full = string.Empty;
            return false;
        }

        full = PathGuard.Join(folder.LocalPath, scratch[..written]);
        return true;
    }
}