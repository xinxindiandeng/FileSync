using System.Buffers;
using System.Security.Cryptography;
using FileSync.Core;
using FileSync.Storage;

namespace FileSync.Engine;

/// <summary>冲突编排的结果。</summary>
public enum ConflictStatus
{
    /// <summary>本地版本更新/更新于对端：保留原名，什么都不做。</summary>
    LocalKeepsName = 0,

    /// <summary>对端胜出：本地败方已改名，原路径腾空，等传输把胜方内容写进来。</summary>
    RemoteKeepsName = 1,

    /// <summary>原路径已空、冲突副本已在：上一次改名后中断，本轮直接补拉胜方。</summary>
    AlreadyMoved = 2,

    /// <summary>本轮不动（文件被占用、冲突名已存在等可重试原因）。</summary>
    Deferred = 3,

    /// <summary>路径非法、数据自相矛盾等不可重试原因。</summary>
    Failed = 4,
}

/// <summary>
/// 一次冲突处理的证据。<see cref="ConflictPath"/> 是败方的新相对路径；
/// <see cref="LoserSize"/>/<see cref="LoserMtimeUtc"/>/<see cref="LoserVersionBytes"/> 是写索引所需的败方事实，
/// 由 <see cref="ConflictCoordinator.BuildConflictWrite"/> 消费。
/// </summary>
public sealed record ConflictOutcome(
    string Path,
    ConflictStatus Status,
    string? ConflictPath = null,
    string? BackupPath = null,
    string? Detail = null,
    long LoserSize = 0,
    long LoserMtimeUtc = 0,
    byte[]? LoserVersionBytes = null,
    byte[]? LoserHash = null,
    string LocalDevice = "",
    string RemoteDevice = "",
    long RemoteSize = 0,
    long RemoteMtimeUtc = 0);

/// <summary>冲突编排参数。根路径只用于拼本地文件，不进入索引。</summary>
public sealed record ConflictOptions(
    string FolderId,
    long RootEntryId,
    string Root,
    ulong DeviceShort,
    VersionStrategy? Strategy = null,
    TimeProvider? Clock = null,
    AuthorityPolicy Policy = default)
{
    public VersionStrategy EffectiveStrategy => Strategy ?? VersionStrategy.Staggered;
}

/// <summary>
/// ENGN-M05 冲突双保留：把"并发修改"变成"两份都在，且名字两端一致"。
///
/// 顺序不可交换（与 ENGN-M10 同一条纪律）：
/// <code>
/// 1. Core.ConflictResolver.Resolve          ← 纯函数，两端镜像
/// 2. 败方 Versioner.SnapshotAsync           ← 先备份
/// 3. 败方 File.Move 到冲突名                ← 再改名
/// 4. 上层传输胜方内容到原路径               ← 此时原路径已空
/// 5. 冲突副本写索引 + conflict 表           ← 传输成功后才记账
/// </code>
///
/// 第 4 步失败时由 <see cref="RollbackAsync"/> 把败方移回原路径：原名下的文件必须一直在，
/// 宁可这一轮不做冲突保留，也不能让用户看到"文件消失了"。
///
/// **诚实边界**：本机是胜方时只返回 <see cref="ConflictStatus.LocalKeepsName"/>，不改名、不记账 ——
/// 败方改名只能由持有败方文件的那一端做。双方各自下一轮拉取时自然收敛。
/// </summary>
public sealed class ConflictCoordinator
{
    private readonly ConflictOptions _options;
    private readonly ConflictStore _conflicts;
    private readonly Versioner _versioner;

    public ConflictCoordinator(ConflictOptions options, IndexStore store)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.FolderId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.RootEntryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Root);

        _conflicts = new ConflictStore(store);
        _versioner = new Versioner(options.Root, options.Clock);
    }

    /// <summary>
    /// 处理一个并发条目。<see cref="ConflictResolver.Resolve"/> 要求两侧确实 Concurrent，
    /// 否则抛 <see cref="InvalidOperationException"/>（调用方算错需求，不是用户输入）。
    /// </summary>
    public async ValueTask<ConflictOutcome> HandleAsync(
        string relativePath,
        ConflictSide local,
        ConflictSide remote,
        CancellationToken ct)
    {
        var decision = ConflictResolver.Resolve(local, remote, _options.Policy);
        var normalized = Normalize(relativePath);
        if (normalized is null)
        {
            return new ConflictOutcome(relativePath, ConflictStatus.Failed, Detail: "路径非法");
        }

        if (decision.ALocalKeepsName)
        {
            return new ConflictOutcome(normalized, ConflictStatus.LocalKeepsName);
        }

        var conflictRelative = ReplaceName(normalized, decision.ConflictFileName);
        if (Normalize(conflictRelative) is not { } checkedConflict)
        {
            return new ConflictOutcome(normalized, ConflictStatus.Failed, Detail: "冲突文件名非法或过长");
        }

        var originalFull = PathGuard.Join(_options.Root, normalized);
        var conflictFull = PathGuard.Join(_options.Root, checkedConflict);

        if (Directory.Exists(originalFull))
        {
            return new ConflictOutcome(normalized, ConflictStatus.Failed, Detail: "原路径是目录，不是文件");
        }

        if (!File.Exists(originalFull))
        {
            // 上一次改名后中断：原路径已空、副本还在。直接补拉胜方即可。
            if (File.Exists(conflictFull))
            {
                var size = TryLength(conflictFull);
                return new ConflictOutcome(
                    normalized,
                    ConflictStatus.AlreadyMoved,
                    checkedConflict,
                    LoserSize: size,
                    LoserMtimeUtc: local.Version.MtimeUtcTicks,
                    LoserVersionBytes: FileVersion.Encode(local.Version),
                    LoserHash: await TryHashFileAsync(conflictFull, ct).ConfigureAwait(false),
                    LocalDevice: local.DeviceLabel ?? string.Empty,
                    RemoteDevice: remote.DeviceLabel ?? string.Empty,
                    RemoteSize: Math.Max(0, remote.Size),
                    RemoteMtimeUtc: remote.Version.MtimeUtcTicks);
            }

            return new ConflictOutcome(normalized, ConflictStatus.Failed, Detail: "本地文件已不存在");
        }

        if (File.Exists(conflictFull))
        {
            // 同名冲突副本已存在：可能是用户自己建的文件，也可能是更早一轮的残留。
            // 不覆盖、不删除，交给人工判断；原路径保持不动，下一轮还会看到同一条冲突。
            return new ConflictOutcome(
                normalized,
                ConflictStatus.Deferred,
                checkedConflict,
                Detail: "冲突文件名已被占用");
        }

        var loserSize = TryLength(originalFull);
        if (loserSize < 0)
        {
            return new ConflictOutcome(normalized, ConflictStatus.Deferred, Detail: "读不到败方长度");
        }

        string? backup;
        try
        {
            backup = await _versioner
                .SnapshotAsync(
                    new VersionRequest(
                        _options.FolderId,
                        normalized,
                        _options.DeviceShort,
                        _options.EffectiveStrategy),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ConflictOutcome(
                normalized,
                ConflictStatus.Deferred,
                checkedConflict,
                Detail: $"版本库备份失败：{ex.GetType().Name}");
        }

        if (backup is null)
        {
            return new ConflictOutcome(normalized, ConflictStatus.Failed, Detail: "快照时源文件已消失");
        }

        if (backup.Length == 0)
        {
            return new ConflictOutcome(normalized, ConflictStatus.Failed, Detail: "版本库拒绝了该路径");
        }

        try
        {
            File.Move(originalFull, conflictFull, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ConflictOutcome(
                normalized,
                ConflictStatus.Deferred,
                checkedConflict,
                backup,
                $"改名失败：{ex.GetType().Name}");
        }

        return new ConflictOutcome(
            normalized,
            ConflictStatus.RemoteKeepsName,
            checkedConflict,
            backup,
            LoserSize: loserSize,
            LoserMtimeUtc: local.Version.MtimeUtcTicks,
            LoserVersionBytes: FileVersion.Encode(local.Version),
            LoserHash: await TryHashFileAsync(backup, ct).ConfigureAwait(false),
            LocalDevice: local.DeviceLabel ?? string.Empty,
            RemoteDevice: remote.DeviceLabel ?? string.Empty,
            RemoteSize: Math.Max(0, remote.Size),
            RemoteMtimeUtc: remote.Version.MtimeUtcTicks);
    }

    /// <summary>
    /// 传输胜方失败时把败方移回原路径。只在原路径仍为空时执行 ——
    /// 绝不覆盖已经落地的胜方内容。返回 false 表示"没回滚"，副本仍在冲突名下。
    /// </summary>
    public ValueTask<bool> RollbackAsync(ConflictOutcome outcome, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ct.ThrowIfCancellationRequested();

        if (outcome.Status is not (ConflictStatus.RemoteKeepsName or ConflictStatus.AlreadyMoved)
            || outcome.ConflictPath is null)
        {
            return ValueTask.FromResult(false);
        }

        var originalFull = PathGuard.Join(_options.Root, outcome.Path);
        var conflictFull = PathGuard.Join(_options.Root, outcome.ConflictPath);

        if (File.Exists(originalFull) || !File.Exists(conflictFull))
        {
            return ValueTask.FromResult(false);
        }

        try
        {
            File.Move(conflictFull, originalFull, overwrite: false);
            return ValueTask.FromResult(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ValueTask.FromResult(false);
        }
    }

    /// <summary>
    /// 冲突副本的索引写入。调用方把它并入"本次拉取的整批写入"，
    /// 这样原路径更新与冲突副本新增在同一个事务里提交。
    /// </summary>
    public RemoteEntryWrite BuildConflictWrite(ConflictOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        if (outcome.Status is not (ConflictStatus.RemoteKeepsName or ConflictStatus.AlreadyMoved)
            || outcome.ConflictPath is null
            || outcome.LoserVersionBytes is null)
        {
            throw new InvalidOperationException($"状态 {outcome.Status} 没有可写入的冲突副本");
        }

        return new RemoteEntryWrite(
            outcome.ConflictPath,
            EntryType.File,
            outcome.LoserSize,
            outcome.LoserMtimeUtc,
            outcome.LoserVersionBytes,
            Deleted: false,
            []);
    }

    /// <summary>写 conflict 表，返回自增 id。只在胜方内容已经落盘之后调用。</summary>
    public async ValueTask<long> RecordAsync(ConflictOutcome outcome, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (outcome.Status is not (ConflictStatus.RemoteKeepsName or ConflictStatus.AlreadyMoved)
            || outcome.ConflictPath is null)
        {
            throw new InvalidOperationException($"状态 {outcome.Status} 不应记冲突");
        }

        var detected = (_options.Clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();

        // 胜方证据在落盘之后读取：传输失败时根本不会走到这里，所以文件必须已经存在。
        var winnerFull = PathGuard.Join(_options.Root, outcome.Path);
        var winnerSize = TryLength(winnerFull);
        var winnerHash = winnerSize >= 0
            ? await TryHashFileAsync(winnerFull, ct).ConfigureAwait(false)
            : null;

        var local = new ConflictSideRow(
            outcome.LocalDevice,
            outcome.LoserSize,
            outcome.LoserMtimeUtc,
            outcome.LoserHash);

        var remote = new ConflictSideRow(
            outcome.RemoteDevice,
            winnerSize >= 0 ? winnerSize : outcome.RemoteSize,
            outcome.RemoteMtimeUtc,
            winnerHash);

        return await _conflicts
            .RecordAsync(_options.FolderId, outcome.Path, outcome.ConflictPath, detected, local, remote, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// P0-4 的收敛断言：两侧**文件名集合**必须完全相等。
    /// 不是"两边都有冲突文件"——名字不同就是没收敛，用户会看到两个副本。
    /// 按排序后的多重集比较，重复名也不会被 HashSet 吞掉。
    /// </summary>
    public static bool VerifyConverged(
        IReadOnlyList<string> namesA,
        IReadOnlyList<string> namesB)
    {
        ArgumentNullException.ThrowIfNull(namesA);
        ArgumentNullException.ThrowIfNull(namesB);

        if (namesA.Count != namesB.Count)
        {
            return false;
        }

        var a = new string[namesA.Count];
        var b = new string[namesB.Count];
        for (var i = 0; i < a.Length; i++)
        {
            a[i] = namesA[i];
            b[i] = namesB[i];
        }

        Array.Sort(a, StringComparer.Ordinal);
        Array.Sort(b, StringComparer.Ordinal);

        for (var i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>归一化相对路径；非法返回 null（不抛：对端/扫描给的字符串一律不可信）。</summary>
    private static string? Normalize(string path)
    {
        Span<char> scratch = stackalloc char[PathGuard.MaxTotalChars];
        return PathGuard.TryNormalize(path, scratch, out var written) && written > 0
            ? scratch[..written].ToString()
            : null;
    }

    private static string ReplaceName(string normalized, string name)
    {
        var slash = normalized.LastIndexOf('/');
        return slash < 0 ? name : string.Concat(normalized.AsSpan(0, slash + 1), name);
    }

    private static long TryLength(string full)
    {
        try
        {
            return new FileInfo(full).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    /// <summary>
    /// 全文 SHA-256。用流式增量哈希，避免把大文件整份读进内存。
    /// 失败返回 null：证据缺失不应该让一条已经发生的冲突写不进去。
    /// </summary>
    private static async ValueTask<byte[]?> TryHashFileAsync(string full, CancellationToken ct)
    {
        const int BufferSize = 128 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            await using var stream = new FileStream(
                full,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
            }

            return hash.GetHashAndReset();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}