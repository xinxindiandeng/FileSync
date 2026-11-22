using FileSync.Core;

namespace FileSync.Engine;

/// <summary>需求类型（开发文档 §7.2 判定树）。</summary>
public enum NeedKind
{
    /// <summary>无需动作。</summary>
    None = 0,

    /// <summary>本地没有，整份拉取。</summary>
    All = 1,

    /// <summary>本地有但缺块，只取缺失块。</summary>
    Partial = 2,

    /// <summary>本地更新（或远端已删但本地改过），推给对端。</summary>
    PushToPeer = 3,

    /// <summary>并发修改：双保留 + 冲突名。</summary>
    Conflict = 4,

    /// <summary>远端已删且本地没有后续修改：本地应删。</summary>
    RemoteDeleted = 5,

    /// <summary>本地已删且远端没有后续修改：让远端也删。</summary>
    DeletePropagate = 6,

    /// <summary>本地不可读：本轮不动，等 STOR-M09 回归（§11.4）。</summary>
    Unreadable = 7,
}

/// <summary>
/// 一条需求。<see cref="BlockIndexes"/> 只在 <see cref="NeedKind.Partial"/> 时有值；
/// <see cref="ConcurrentWith"/> 只在 <see cref="NeedKind.Conflict"/> 时有值，
/// 它是**对端**的版本，用来生成冲突名与证据链（§12.7）。
/// </summary>
public readonly record struct Need(
    NeedKind Kind,
    int[]? BlockIndexes = null,
    FileVersion? ConcurrentWith = null)
{
    public static Need None => new(NeedKind.None);

    public static Need All => new(NeedKind.All);

    public static Need Push => new(NeedKind.PushToPeer);

    public static Need RemoteDeleted => new(NeedKind.RemoteDeleted);

    public static Need DeletePropagate => new(NeedKind.DeletePropagate);

    public static Need Unreadable => new(NeedKind.Unreadable);
}

/// <summary>
/// 本地索引里的一条。<see cref="Blocks"/> 按块序排列；空数组表示"大小 0"而非"未知"。
/// <see cref="Unreadable"/> 与 <see cref="Deleted"/> 是两件事：
/// 前者"读不到"、后者"确认不在了"（§11.5，不可读 ≠ 删除）。
/// </summary>
public readonly record struct LocalEntry(
    FileVersion Version,
    bool Deleted,
    bool Unreadable,
    BlockHash[] Blocks);

/// <summary>对端索引里的一条。字段与 <see cref="LocalEntry"/> 对称，便于写"镜像"属性测试。</summary>
public readonly record struct FileEntry(
    string Path,
    FileVersion Version,
    bool Deleted,
    bool Unreadable,
    BlockHash[] Blocks);

/// <summary>一条"路径 → 需求"的结果，供 M01 协调器与模拟器消费。</summary>
public readonly record struct FileNeed(string Path, Need Need);

/// <summary>
/// 本地索引的只读视图。<see cref="KnownBlocks"/> 是**全库**的块哈希集合，
/// 不是当前文件的 —— 少了它，"复制大文件零传输"（CDC 的第二个红利）就无法成立。
/// </summary>
public sealed class LocalIndexView
{
    public static LocalIndexView Empty { get; } = new(
        new Dictionary<string, LocalEntry>(StringComparer.Ordinal),
        new HashSet<BlockHash>());

    public LocalIndexView(IReadOnlyDictionary<string, LocalEntry> entries, IReadOnlySet<BlockHash> knownBlocks)
    {
        Entries = entries;
        KnownBlocks = knownBlocks;
    }

    public IReadOnlyDictionary<string, LocalEntry> Entries { get; }

    public IReadOnlySet<BlockHash> KnownBlocks { get; }

    /// <summary>由条目推导全库块集合（供测试与冷启动使用）。</summary>
    public static LocalIndexView FromEntries(IReadOnlyDictionary<string, LocalEntry> entries)
    {
        var set = new HashSet<BlockHash>();
        foreach (var entry in entries.Values)
        {
            foreach (var block in entry.Blocks)
            {
                set.Add(block);
            }
        }

        return new LocalIndexView(entries, set);
    }
}
