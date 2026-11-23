using FileSync.Storage;

namespace FileSync.Engine;

/// <summary>一次协调步的结果。<see cref="HasWork"/> 为 false 表示"这一拍无事可做"。</summary>
public sealed record FolderStep(int Recovered, FolderStatus Status)
{
    public bool HasWork => Status.Pending > 0;
}

/// <summary>
/// ENGN-M01 协调器（骨架）。
///
/// **本版只做两件事**：启动时恢复 journal、每拍读取状态。
/// 它**不领取 journal 项**：journal 的领取/结算已由 <see cref="JournalScheduler"/> 承担；
/// 本类保留给模拟器做"单步观察"（§9.4），不再作为 daemon 的驱动循环。
/// 领了不执行就是"制造需要重启才能恢复的假进行中"，空转比悬挂好。
///
/// 待 M04 传输编排接入后台循环后，<see cref="StepAsync"/> 可作为
/// "claim → plan → execute → settle" 的单步入口；这正是把它抽成单独类型的原因。
/// </summary>
public sealed class FolderReconciler(string folderId, JournalStore journal, StatusReader status)
{
    private readonly string _folderId = string.IsNullOrWhiteSpace(folderId)
        ? throw new ArgumentException("文件夹 id 不能为空", nameof(folderId))
        : folderId;

    private readonly JournalStore _journal = journal ?? throw new ArgumentNullException(nameof(journal));
    private readonly StatusReader _status = status ?? throw new ArgumentNullException(nameof(status));

    /// <summary>每拍的最大尝试次数上限，超过即死信（M03 的退避策略，当前只在恢复侧用到）。</summary>
    public const int MaxAttempts = 5;

    /// <summary>启动：把上次崩溃遗留的 Inflight 退回 Pending，然后给出首帧状态。</summary>
    public async ValueTask<FolderStep> StartAsync(CancellationToken ct)
    {
        var recovered = await _journal.RecoverAsync(ct).ConfigureAwait(false);
        var current = await _status.GetFolderStatusAsync(_folderId, ct).ConfigureAwait(false)
                      ?? throw new InvalidOperationException($"文件夹 {_folderId} 的状态不可读");

        return new FolderStep(recovered, current);
    }

    /// <summary>一拍：只观察，不改变状态。返回的 HasWork 供 UI 决定是否显示"同步中"。</summary>
    public async ValueTask<FolderStep> StepAsync(CancellationToken ct)
    {
        var current = await _status.GetFolderStatusAsync(_folderId, ct).ConfigureAwait(false)
                      ?? throw new InvalidOperationException($"文件夹 {_folderId} 的状态不可读");

        return new FolderStep(Recovered: 0, current);
    }
}
