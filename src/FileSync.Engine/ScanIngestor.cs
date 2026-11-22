using FileSync.Core;
using FileSync.Scanner;
using FileSync.Storage;

namespace FileSync.Engine;

/// <summary>
/// 扫描落库（SCAN→STOR 的接缝，文档 §7.1 缺的那一段）：把流式的 <see cref="RawEntry"/>
/// 变成 <c>entry</c> 行，并**保住 id 与版本**。
///
/// 这一段之所以必须先设计再写，是因为 <c>entry.id</c> 不是自增列，而子行的 <c>parent_id</c>
/// 必须先于子行确定 —— 发号因此要独立于写入（<see cref="IndexStore.ReserveEntryIds"/>）。
///
/// 四类判定（每一类都有对应用例）：
///
/// | 情况 | 判定依据 | 动作 |
/// |---|---|---|
/// | 没变 | 同名同类型，文件的 size+mtime 都没动 | 不写，seq 不动（delta 里不出现） |
/// | 内容变了 | 同名同类型，size 或 mtime 变了 | 原 id、版本 +1、seq 前进 |
/// | 换了名字/位置 | 同名未命中 + FileId 命中 + size/mtime 相同 | 原 id，改 parent/name，版本 +1，**不清块** |
/// | 新增 / 类型变了 | 都没命中 / type 不同 | 新 id 或原 id，版本 +1；类型变化要清块 |
///
/// **本类不做的事（诚实边界）**：
/// * 不算块哈希 —— 那是 ENGN-M04/M05，扫描只负责"有哪些条目、变没变"。
/// * **不写墓碑**。全量扫描看到"某个旧行这次没出现"时，无法区分"真删了"与"这个子目录没读权限"，
///   而 <see cref="FullScanner"/> 目前只在 <c>ScanSummary.Skipped</c> 里给全局计数，没有逐目录的完整性信号。
///   在拿到该信号之前写墓碑，会把"一次权限故障"变成"全盘删除同步到所有设备"。
///   删除的可靠来源是 USN（SCAN-M03），那条路径上线前，本类只做 upsert。
/// </summary>
public sealed class ScanIngestor : IEntrySink
{
    private readonly IndexStore _store;
    private readonly EntryBatchWriter _writer;
    private readonly long _rootEntryId;
    private readonly ulong _device;
    private readonly int _blockSizeVersion;

    /// <summary>目录相对路径 → 条目 id。只放目录：文件不会是别人的父节点。</summary>
    private readonly Dictionary<string, long> _dirIds = new(StringComparer.Ordinal);

    /// <summary>同上，但用于 O(1) 判断"这个父目录属于本文件夹"，防止 FileId 命中把别的文件夹的行抢过来。</summary>
    private readonly HashSet<long> _dirIdSet = [];

    private long _nextId;
    private long _idLimit;

    /// <summary>当前父目录的子项缓存。扫描器把同一目录的子项连续产出，所以单槽缓存命中率接近 100%。</summary>
    private long _cachedParentId = -1;
    private Dictionary<string, EntryRow> _siblings = new(StringComparer.Ordinal);

    private long _added;
    private long _updated;
    private long _moved;
    private long _unchanged;
    private long _skipped;

    public ScanIngestor(
        IndexStore store,
        EntryBatchWriter writer,
        long rootEntryId,
        ulong device,
        int blockSizeVersion = 0)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rootEntryId);

        _store = store;
        _writer = writer;
        _rootEntryId = rootEntryId;
        _device = device;
        _blockSizeVersion = blockSizeVersion;
        _dirIdSet.Add(rootEntryId);
    }

    /// <summary>本轮累计统计。多次 <c>ScanAsync</c> 复用同一实例时是累加值，测试要的是可核对的分项。</summary>
    public IngestStats Stats => new(_added, _updated, _moved, _unchanged, _skipped);

    /// <summary>
    /// 重新开始一轮扫描：清掉上一轮的目录表与子项缓存，统计归零。
    /// 不重置的后果很隐蔽 —— 第二轮仍按上一轮的目录 id 解析 parent，会把新子树挂到旧 id 上。
    /// </summary>
    public void Reset()
    {
        _dirIds.Clear();
        _dirIdSet.Clear();
        _dirIdSet.Add(_rootEntryId);
        _cachedParentId = -1;
        _siblings = new Dictionary<string, EntryRow>(StringComparer.Ordinal);
        _added = _updated = _moved = _unchanged = _skipped = 0;
    }

    public async ValueTask AddAsync(RawEntry entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var path = entry.RelativePath;
        var slash = path.LastIndexOf('/');
        var parentPath = slash < 0 ? string.Empty : path[..slash];
        var name = slash < 0 ? path : path[(slash + 1)..];

        long parentId;
        if (parentPath.Length == 0)
        {
            parentId = _rootEntryId;
        }
        else if (!_dirIds.TryGetValue(parentPath, out parentId))
        {
            // 父目录没被登记（父目录读失败、或扫描器顺序不再是父先子后）。
            // 宁可丢这一条并计数，也不要凭半个路径猜一个 parent —— 那会造出一棵错的树。
            _skipped++;
            return;
        }

        await EnsureSiblingsAsync(parentId, ct).ConfigureAwait(false);

        var type = entry.IsReparsePoint
            ? EntryType.Symlink
            : entry.IsDirectory ? EntryType.Directory : EntryType.File;

        if (_siblings.TryGetValue(name, out var existing))
        {
            await ApplyExistingAsync(existing, entry, parentId, name, type, ct).ConfigureAwait(false);
            return;
        }

        await ApplyMissingAsync(entry, parentId, name, type, ct).ConfigureAwait(false);
    }

    public ValueTask FlushAsync(CancellationToken ct) => _writer.FlushAsync(ct);

    private async ValueTask ApplyExistingAsync(
        EntryRow existing,
        RawEntry entry,
        long parentId,
        string name,
        int type,
        CancellationToken ct)
    {
        // 目录的 mtime 会因为"子项增删"而变，拿它当"内容变了"会把每次子文件改动放大成
        // 一次目录版本更新，对端收到一串没有意义的目录 delta。所以目录只看类型。
        var contentSame = type == EntryType.Directory
            || (existing.Size == entry.Size && existing.MtimeUtc == entry.MtimeUtcTicks);

        if (!existing.Deleted && existing.Type == type && contentSame)
        {
            _unchanged++;

            // 目录 mtime 仍要跟上（只改元数据、不动 seq、不动版本）：MetadataOnly 的现成语义。
            if (type == EntryType.Directory && existing.MtimeUtc != entry.MtimeUtcTicks)
            {
                var metaOnly = BuildRow(existing.Id, parentId, name, type, entry, DecodeVector(existing.Version));
                await _writer.Add(metaOnly, advanceSeq: false, ct).ConfigureAwait(false);
            }

            RegisterDirectory(entry, existing.Id, type);
            return;
        }

        var bumped = DecodeVector(existing.Version).Increment(_device);
        var row = BuildRow(existing.Id, parentId, name, type, entry, bumped);

        // 文件变目录（或反过来）时，旧块行指向的区间已经不存在了。
        await _writer.Add(row, advanceSeq: true, purgeBlocks: existing.Type != type, ct).ConfigureAwait(false);

        _siblings[name] = row;
        _updated++;
        RegisterDirectory(entry, existing.Id, type);
    }

    /// <summary>
    /// 同名未命中。先试 FileId：命中且 size/mtime 都没变，说明是**重命名或移动**，
    /// 复用原 id 就不会让对端把整份内容重传一遍（架构 §6.4 "改名不重传块"）。
    ///
    /// 三个守卫都必要：
    /// * <c>_dirIdSet</c> —— FileId 查询是全库的，不加这层会把别的文件夹的同 id 行抢过来；
    /// * <c>size/mtime</c> 相同 —— 防 FileId 被复用（删除后新文件拿到同一个 id）；
    /// * <c>!Deleted</c> —— 墓碑行不能被"复活"成新名字。
    /// </summary>
    private async ValueTask ApplyMissingAsync(
        RawEntry entry,
        long parentId,
        string name,
        int type,
        CancellationToken ct)
    {
        var packed = FsFileIdCodec.Pack(entry.FileId);
        if (packed is not null)
        {
            var candidate = await _store.GetByFileId(packed, ct).ConfigureAwait(false);
            if (candidate is { Deleted: false } hit
                && hit.Type == type
                && hit.Size == entry.Size
                && hit.MtimeUtc == entry.MtimeUtcTicks
                && _dirIdSet.Contains(hit.ParentId))
            {
                var movedVec = DecodeVector(hit.Version).Increment(_device);
                var movedRow = BuildRow(hit.Id, parentId, name, type, entry, movedVec);

                // 不清块：内容没变，块区间还指向同一份数据。
                await _writer.Add(movedRow, advanceSeq: true, purgeBlocks: false, ct).ConfigureAwait(false);

                _siblings[name] = movedRow;
                _moved++;
                RegisterDirectory(entry, hit.Id, type);
                return;
            }
        }

        var id = NextId();
        var fresh = BuildRow(id, parentId, name, type, entry, VersionVector.Empty.Increment(_device));
        await _writer.Add(fresh, advanceSeq: true, ct).ConfigureAwait(false);

        _siblings[name] = fresh;
        _added++;
        RegisterDirectory(entry, id, type);
    }

    private EntryRow BuildRow(
        long id,
        long parentId,
        string name,
        int type,
        RawEntry entry,
        VersionVector vector) =>
        new(
            id,
            parentId,
            name,
            type,
            entry.Size,
            entry.MtimeUtcTicks,
            FsFileIdCodec.Pack(entry.FileId),
            FileVersion.Encode(new FileVersion(vector, entry.MtimeUtcTicks)),
            Deleted: false,
            // 写入层会覆盖这一列（它在同一个事务里发号），这里只是让结构完整。
            Seq: 0,
            _blockSizeVersion);

    private void RegisterDirectory(RawEntry entry, long id, int type)
    {
        if (type != EntryType.Directory)
        {
            return;
        }

        _dirIds[entry.RelativePath] = id;
        _dirIdSet.Add(id);
    }

    private long NextId()
    {
        if (_nextId >= _idLimit)
        {
            _nextId = _store.ReserveEntryIds(IndexStore.DefaultIdBlock);
            _idLimit = _nextId + IndexStore.DefaultIdBlock;
        }

        return _nextId++;
    }

    private async ValueTask EnsureSiblingsAsync(long parentId, CancellationToken ct)
    {
        if (_cachedParentId == parentId)
        {
            return;
        }

        var children = await _store.GetChildren(parentId, includeDeleted: true, ct).ConfigureAwait(false);
        var map = new Dictionary<string, EntryRow>(children.Count, StringComparer.Ordinal);
        foreach (var child in children)
        {
            map[child.Name] = child;
        }

        _siblings = map;
        _cachedParentId = parentId;
    }

    private static VersionVector DecodeVector(byte[] stored) =>
        FileVersion.TryDecode(stored, out var version) ? version.Vector : VersionVector.Empty;
}

/// <summary>一轮落库的分项计数。<c>Unchanged</c> 是"读到了但没写"，它能证明快速跳过真的生效。</summary>
public readonly record struct IngestStats(
    long Added,
    long Updated,
    long Moved,
    long Unchanged,
    long Skipped);
