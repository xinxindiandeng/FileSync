using FileSync.Core;
using FileSync.Core.Diagnostics;
using Microsoft.Data.Sqlite;

namespace FileSync.Storage;

/// <summary>journal 的动作类型（数值与架构 §5.3 的注释一致，落库后不能随意改序）。</summary>
public enum JournalAction
{
    Scan = 0,
    Hash = 1,
    Push = 2,
    Pull = 3,
    Delete = 4,
    ConflictCheck = 5,
}

/// <summary>
/// journal 生命周期。只有四个值：<c>Failed</c> 是终态（死信），
/// 未到 5 次的失败会退回 <c>Pending</c> 重试，而不是留在 <c>Failed</c> 里等待复活。
/// </summary>
public enum JournalState
{
    Pending = 0,
    Inflight = 1,
    Done = 2,
    Failed = 3,
}

/// <summary>
/// 一条待办。入队时 <see cref="Id"/>/<see cref="State"/>/<see cref="Attempts"/> 由存储层决定，
/// 调用方传 0 即可；<see cref="ClaimAsync"/> 返回的是"已置 Inflight"的副本。
/// <see cref="NotBeforeUtc"/> 是 Unix 毫秒，与 <c>not_before</c> 列同口径。
/// </summary>
public sealed record JournalItem(
    long Id,
    string FolderId,
    long? EntryId,
    JournalAction Action,
    JournalState State,
    int Attempts,
    long NotBeforeUtc,
    byte[]? Payload);

/// <summary>
/// Journal 持久化（STOR-M08）：崩溃后靠它续做，而不是重扫全盘。
///
/// 三个方法都在 <see cref="IndexStore.WriteGate"/> 下执行，并且
/// <see cref="ClaimAsync"/> 的"选出 + 置 Inflight"在**同一个** <c>BEGIN IMMEDIATE</c> 里完成
/// （D1-02 的真正理由：否则两个 worker 会抢到同一条）。
///
/// 重试策略不属于这里：调用方用 <c>RetryPolicy</c> 算出 <c>retryAfter</c> 传进来，
/// 本层只负责落库与状态迁移，避免同一条退避公式存在两份。
/// </summary>
public sealed class JournalStore
{
    /// <summary>与文档 M08 一致：第 5 次失败转为死信，不再自动领取。</summary>
    private const int MaxAttempts = 5;

    private const string ItemColumns =
        "SELECT id, folder_id, entry_id, action, state, attempts, not_before, payload";

    private readonly IndexStore _store;
    private readonly ILogger _log;

    /// <param name="log">
    /// 可选：库不决定"往哪写"，但死信这种"再也不会自动重试"的事件必须有人知道。
    /// 不给就用 <see cref="NullLogger"/>，测试与一次性 CLI 不需要配日志。
    /// </param>
    public JournalStore(IndexStore store, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>
    /// 启动恢复（ENGN-M03-F2）：把 <c>Inflight</c> 退回 <c>Pending</c>。
    /// <c>attempts++</c> 不是记账癖：一条每次启动都处于 Inflight 的项说明它让进程崩了，
    /// 次数到了就该进死信，而不是无限重启无限崩。
    /// </summary>
    /// <returns>被退回的条数。</returns>
    public async ValueTask<int> RecoverAsync(CancellationToken ct)
    {
        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _store.BeginImmediate();
            using var command = _store.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                "UPDATE journal SET state = $pending, attempts = attempts + 1 WHERE state = $inflight";
            command.Parameters.AddWithValue("$pending", (int)JournalState.Pending);
            command.Parameters.AddWithValue("$inflight", (int)JournalState.Inflight);

            var affected = command.ExecuteNonQuery();
            transaction.Commit();
            return affected;
        }
        catch (SqliteException ex)
        {
            throw new StorageException("journal 恢复失败", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>
    /// 入队并返回 id（供 <see cref="SettleAsync"/> 对账）。状态恒为 Pending。
    /// 同一 <c>(folder_id, entry_id, action)</c> 已有 Pending 或 Inflight 项时**复用其 id**：
    /// 崩溃恢复后重新安排 Scan 是重复全盘扫描的唯一来源，而内存去重跨不过重启。
    /// 退避中的行也复用，但把 <c>not_before</c> 提前到现在 —— 新事件代表"现在就处理"，
    /// 又不该清掉 attempts（清了就再也不会转死信，见审计 §67）。
    /// </summary>
    public async ValueTask<long> EnqueueAsync(JournalItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.FolderId);

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _store.BeginImmediate();

            using (var existing = _store.Connection.CreateCommand())
            {
                existing.Transaction = transaction;
                existing.CommandText = """
                    SELECT id FROM journal
                    WHERE folder_id = $folder AND action = $action AND entry_id IS $entry
                      AND (state = $inflight OR state = $pending)
                    LIMIT 1
                    """;
                existing.Parameters.AddWithValue("$folder", item.FolderId);
                existing.Parameters.AddWithValue("$action", (int)item.Action);
                existing.Parameters.AddWithValue("$entry", (object?)item.EntryId ?? DBNull.Value);
                existing.Parameters.AddWithValue("$pending", (int)JournalState.Pending);
                existing.Parameters.AddWithValue("$inflight", (int)JournalState.Inflight);

                var found = existing.ExecuteScalar();
                if (found is not null and not DBNull)
                {
                    var reused = Convert.ToInt64(found, System.Globalization.CultureInfo.InvariantCulture);

                    // 提前叫醒：把退避截止时间拉到现在，attempts 原样保留。
                    // 以前这里是"未到期的不复用、另插一行 attempts=0"，于是每次新事件都重置退避。
                    using var wake = _store.Connection.CreateCommand();
                    wake.Transaction = transaction;
                    wake.CommandText = "UPDATE journal SET not_before = $now WHERE id = $id";
                    wake.Parameters.AddWithValue("$now", NowMs());
                    wake.Parameters.AddWithValue("$id", reused);
                    wake.ExecuteNonQuery();

                    transaction.Commit();
                    return reused;
                }
            }

            using var command = _store.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO journal(folder_id, entry_id, action, state, attempts, not_before, payload)
                VALUES($folder, $entry, $action, $pending, 0, $notBefore, $payload);
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$folder", item.FolderId);
            command.Parameters.AddWithValue("$entry", (object?)item.EntryId ?? DBNull.Value);
            command.Parameters.AddWithValue("$action", (int)item.Action);
            command.Parameters.AddWithValue("$pending", (int)JournalState.Pending);
            command.Parameters.AddWithValue("$notBefore", item.NotBeforeUtc);
            command.Parameters.AddWithValue("$payload", (object?)item.Payload ?? DBNull.Value);

            var id = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            transaction.Commit();
            return id;
        }
        catch (SqliteException ex)
        {
            throw new StorageException("journal 入队失败", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>
    /// 领取最多 <paramref name="max"/> 条到期项。单事务内"选出 + 置 Inflight"，
    /// 因此并发调用不会拿到同一条；返回项的状态是 Inflight。
    /// </summary>
    public ValueTask<IReadOnlyList<JournalItem>> ClaimAsync(int max, CancellationToken ct) =>
        ClaimAsync(max, action: null, ct);

    /// <summary>
    /// 按动作领取。没有执行器的动作类型不应被领走：领了不结算会留下需要重启才能恢复的
    /// Inflight，看起来像"正在进行"，实际没人做。
    /// </summary>
    public async ValueTask<IReadOnlyList<JournalItem>> ClaimAsync(
        int max,
        JournalAction? action,
        CancellationToken ct)
    {
        if (max <= 0)
        {
            ct.ThrowIfCancellationRequested();
            return [];
        }

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _store.BeginImmediate();

            var items = new List<JournalItem>(Math.Min(max, 256));
            using (var select = _store.Connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = ItemColumns
                    + " FROM journal WHERE state = $pending AND not_before <= $now"
                    + (action is null ? string.Empty : " AND action = $action")
                    + " ORDER BY id LIMIT $max";
                select.Parameters.AddWithValue("$pending", (int)JournalState.Pending);
                select.Parameters.AddWithValue("$now", NowMs());
                select.Parameters.AddWithValue("$max", max);
                if (action is not null)
                {
                    select.Parameters.AddWithValue("$action", (int)action.Value);
                }

                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    items.Add(ReadItem(reader, JournalState.Inflight));
                }
            }

            if (items.Count > 0)
            {
                using var update = _store.Connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE journal SET state = $inflight WHERE id = $id";
                update.Parameters.AddWithValue("$inflight", (int)JournalState.Inflight);
                var idSlot = update.Parameters.Add("$id", SqliteType.Integer);

                foreach (var item in items)
                {
                    idSlot.Value = item.Id;
                    update.ExecuteNonQuery();
                }
            }

            transaction.Commit();
            return items;
        }
        catch (SqliteException ex)
        {
            throw new StorageException("journal 领取失败", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>
    /// 仍在队列里（Pending / Inflight）的条目 id 集合。
    /// 启动清理 <c>.fsync-tmp</c> 孤儿时用它当白名单：有条目的旧式 <c>&lt;entryId&gt;.&lt;hex&gt;.part</c>
    /// 还可能有在途写入，其余都是断电/放弃留下的残留。
    /// </summary>
    public async ValueTask<IReadOnlySet<long>> ActiveEntryIdsAsync(CancellationToken ct)
    {
        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var command = _store.Connection.CreateCommand();
            command.CommandText =
                "SELECT DISTINCT entry_id FROM journal WHERE state IN ($pending, $inflight) AND entry_id IS NOT NULL";
            command.Parameters.AddWithValue("$pending", (int)JournalState.Pending);
            command.Parameters.AddWithValue("$inflight", (int)JournalState.Inflight);
            var ids = new HashSet<long>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ids.Add(reader.GetInt64(0));
            }

            return ids;
        }
        catch (SqliteException ex)
        {
            throw new StorageException("读取活跃 journal 条目失败", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>
    /// 结算一条任务。
    /// <list type="bullet">
    /// <item><c>Done</c>：终态，不再领取；</item>
    /// <item><c>Failed</c>：attempts+1；未到 5 次退回 <c>Pending</c> 并按 <paramref name="retryAfter"/> 延后，
    /// 到 5 次转为终态 <c>Failed</c>（死信）并告警；</item>
    /// <item>其它值：按传入状态直接落库（引擎用它主动延后重试）。</item>
    /// </list>
    /// 不存在的 id 是 no-op（重复结算/进程重启对账都可能发生）。
    /// </summary>
    public async ValueTask SettleAsync(
        long id,
        JournalState state,
        string? error,
        TimeSpan? retryAfter,
        CancellationToken ct)
    {
        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool deadLettered;
            using (var transaction = _store.BeginImmediate())
            {
                var attempts = ReadAttempts(transaction, id);
                if (attempts < 0)
                {
                    transaction.Commit();
                    return;
                }

                var nextState = state;
                var notBefore = 0L;

                if (state == JournalState.Failed)
                {
                    attempts++;
                    if (attempts >= MaxAttempts)
                    {
                        nextState = JournalState.Failed;
                        deadLettered = true;
                    }
                    else
                    {
                        // 失败但还有机会：退回 Pending，按退避时间延后。
                        nextState = JournalState.Pending;
                        notBefore = NowMs() + ToDelayMs(retryAfter);
                        deadLettered = false;
                    }
                }
                else
                {
                    if (state == JournalState.Pending)
                    {
                        notBefore = NowMs() + ToDelayMs(retryAfter);
                    }

                    deadLettered = false;
                }

                using var update = _store.Connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE journal
                    SET state = $state, attempts = $attempts, not_before = $notBefore, last_error = $error
                    WHERE id = $id
                    """;
                update.Parameters.AddWithValue("$state", (int)nextState);
                update.Parameters.AddWithValue("$attempts", attempts);
                update.Parameters.AddWithValue("$notBefore", notBefore);
                update.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
                update.Parameters.AddWithValue("$id", id);
                update.ExecuteNonQuery();

                transaction.Commit();
            }

            if (deadLettered && _log.IsEnabled(LogLevel.Warn))
            {
                // 死信是"再也不会自动重试"的终态：这条日志是它唯一的外部痕迹。
                // 放在 commit 之后 —— 事务回滚了就不该对外宣告"已转死信"。
                _log.Log(
                    LogEvents.JournalDeadletter,
                    LogLevel.Warn,
                    $"任务 {id} 失败 {MaxAttempts} 次，转为死信：{error}",
                    [
                        new LogField("jobId", id),
                        new LogField("attempts", MaxAttempts),
                        new LogField("error", error ?? string.Empty),
                    ]);
            }
        }
        catch (SqliteException ex)
        {
            throw new StorageException("journal 结算失败", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    private static JournalItem ReadItem(SqliteDataReader reader, JournalState state) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetInt64(2),
        (JournalAction)reader.GetInt32(3),
        state,
        reader.GetInt32(5),
        reader.GetInt64(6),
        reader.IsDBNull(7) ? null : (byte[])reader.GetValue(7));

    private long ReadAttempts(SqliteTransaction transaction, long id)
    {
        using var command = _store.Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT attempts FROM journal WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        var value = command.ExecuteScalar();
        return value is null or DBNull
            ? -1
            : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Unix 毫秒。SQLite 的 <c>not_before</c> 只有一个整数列，用毫秒比 ticks 更省。</summary>
    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>负值归零，避免把"早于现在"写成"要等到很久以后"。</summary>
    private static long ToDelayMs(TimeSpan? retryAfter) =>
        retryAfter is { } delay ? Math.Max(0, (long)delay.TotalMilliseconds) : 0;
}
