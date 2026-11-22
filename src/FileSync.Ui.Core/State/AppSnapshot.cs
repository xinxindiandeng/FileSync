using FileSync.Ipc;

namespace FileSync.Ui.Core.State;

/// <summary>
/// 一次性读取的不可变快照。
/// 页面模型只读快照，避免在渲染过程中被后台事件改到一半（撕裂）。
/// </summary>
public sealed record AppSnapshot(
    StatusDto? Status,
    IReadOnlyList<FolderDto> Folders,
    IReadOnlyList<ConflictDto> Conflicts,
    IReadOnlyList<PeerDto> Peers,
    IReadOnlyList<EventDto> Events,
    SettingsDto? Settings,
    long LastSeq,
    DateTimeOffset? LastConnectedAt)
{
    /// <summary>空快照。连接前的初始值。</summary>
    public static AppSnapshot Empty { get; } = new(
        null, [], [], [], [], null, 0, null);

    /// <summary>没有任何文件夹时视为空态。</summary>
    public bool IsEmpty => Folders.Count == 0;
}
