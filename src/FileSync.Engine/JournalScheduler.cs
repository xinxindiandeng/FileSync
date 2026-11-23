using FileSync.Core;
using FileSync.Storage;

namespace FileSync.Engine;

/// <summary>
/// ENGN-M03 调度器的可执行部分：把本地变更折成 <c>journal(action=Scan)</c>，
/// 由后台循环领取、执行、结算。
///
/// 与 <see cref="FolderReconciler"/> 的分工：后者是"单文件夹空转观察"的早期骨架，
/// 本类开始真正消费 journal。两者暂时并存，等网络执行器接入后由前者接管。
///
/// **去重 + 脏标记**：同一文件夹在"已安排但未结算"期间只保留一条 Scan 项。
/// 这还不够 —— 扫描进行中到达的新变更如果直接丢弃，会在两次扫描之间留下永久空洞。
/// 所以重复安排时记一个脏标记，结算 Done 后自动补一条；这是本类唯一的隐蔽状态。
/// </summary>
public sealed class JournalScheduler
{
    /// <summary>重试基础间隔。第 n 次失败等待约 base × 2^n（±20%）。</summary>
    public static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(1);

    private readonly JournalStore _journal;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);

    public JournalScheduler(JournalStore journal, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(journal);
        _journal = journal;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// 安排一次全量核对。返回 <c>true</c> 表示新入队；<c>false</c> 表示已有未结算的一项
    /// （此时记脏，保证这轮扫描结束后还会再看一次）。
    /// </summary>
    public async ValueTask<bool> ScheduleScanAsync(string folderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);

        lock (_gate)
        {
            if (!_queued.Add(folderId))
            {
                _dirty.Add(folderId);
                return false;
            }
        }

        try
        {
            await _journal.EnqueueAsync(
                new JournalItem(
                    Id: 0,
                    FolderId: folderId,
                    EntryId: null,
                    Action: JournalAction.Scan,
                    State: JournalState.Pending,
                    Attempts: 0,
                    NotBeforeUtc: _clock.GetUtcNow().ToUnixTimeMilliseconds(),
                    Payload: null),
                ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            // 入队失败不能留下"已安排"的假状态，否则这个文件夹永远不会再被安排。
            lock (_gate)
            {
                _queued.Remove(folderId);
            }

            throw;
        }
    }

    /// <summary>启动恢复：崩溃遗留的 Inflight 退回 Pending，attempts+1。</summary>
    public ValueTask<int> RecoverAsync(CancellationToken ct) => _journal.RecoverAsync(ct);

    /// <summary>只领取 Scan 项：其他动作（Push/Pull/Delete）还没有执行器，领了不结算就是制造悬挂。</summary>
    public ValueTask<IReadOnlyList<JournalItem>> ClaimScansAsync(int max, CancellationToken ct) =>
        _journal.ClaimAsync(max, JournalAction.Scan, ct);

    /// <summary>
    /// 结算并维护去重状态。Done/Failed（终态）释放文件夹；Pending 保持占用，
    /// 避免退避期间又叠一条相同任务。若期间有新变更（脏标记），Done/Failed 后补一条。
    /// </summary>
    public async ValueTask SettleAsync(
        JournalItem item,
        JournalState state,
        string? error,
        TimeSpan? retryAfter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);

        await _journal.SettleAsync(item.Id, state, error, retryAfter, ct).ConfigureAwait(false);

        if (state == JournalState.Pending)
        {
            return;
        }

        bool reschedule;
        lock (_gate)
        {
            _queued.Remove(item.FolderId);
            reschedule = _dirty.Remove(item.FolderId);
        }

        if (reschedule)
        {
            await ScheduleScanAsync(item.FolderId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 失败后的等待时间。**委托** <see cref="RetryPolicy.NextDelay"/>（D-9）：
    /// 指数退避只能有一份实现，否则 journal 与传输会各自漂移。
    /// </summary>
    public static TimeSpan NextDelay(int attempts, TimeProvider clock) =>
        RetryPolicy.NextDelay(attempts, BaseDelay, clock);
}