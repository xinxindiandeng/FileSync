using System.Diagnostics;
using System.Globalization;
using FileSync.Core;
using FileSync.Core.Diagnostics;
using Microsoft.Data.Sqlite;

namespace FileSync.Storage;

/// <summary>
/// 文件级失败的持久化（STOR-M09）。RecordAsync 是 upsert：同一 (folder, path, code)
/// 只有一行，反复失败只涨 attempts —— append 会让"占用 10 分钟"产生几百行无效数据。
///
/// 失败分类只信 <see cref="Errors.Classify"/>：Transient 留在 Pending（可定时回归），
/// 其余（含 Unknown）直接 Quarantined，宁可不重试也不乱重试。
/// </summary>
public sealed class FailureStore
{
    /// <summary>R2 的扫描间隔是 5 分钟，所以"下次可重试"也按这个粒度落库，避免无意义的唤醒。</summary>
    private const long RetryWindowMs = 5 * 60 * 1000;

    private const string ViewColumns =
        "SELECT id, folder_id, rel_path, file_id, code, phase, attempts, " +
        "first_seen_utc, last_seen_utc, next_retry_utc, state, detail";

    private readonly IndexStore _store;
    private readonly ILogger _log;

    /// <param name="log">
    /// 可选。这里最该有日志：<see cref="RecordCoreAsync"/> 的失败分支会 <c>return 0</c> 把
    /// "记录失败失败"吞掉 —— 结果是"文件坏了"这件事从所有视图里消失，而没人知道。
    /// </param>
    public FailureStore(IndexStore store, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>
    /// 记录一次失败。返回行 id；写库失败返回 0 并只记 Debug ——
    /// 记录失败本身不能中断扫描，否则"磁盘很忙"会升级成"同步停摆"。
    /// </summary>
    public ValueTask<long> RecordAsync(in FileFailure failure, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(failure.FolderId);
        ThrowIfUnsafe(failure.RelPath);

        // 异步方法不能带 in 参数（CS1988），值类型复制一份再交给核心实现。
        var snapshot = failure;
        return RecordCoreAsync(snapshot, entryId: null, ct);
    }

    /// <summary>
    /// 记录一次"文件在、但读不到"的失败，并**在同一个事务里**把该条目置 <c>stale=1</c>。
    ///
    /// 为什么要绑在一起：这两件事分开写就会出现"记了失败但没标 stale"或反过来的中间态，
    /// 而中间态恰好是排查时最想要的状态（"它到底算不算坏"）。合成一次提交，就没有这个窗口。
    ///
    /// 为什么需要 <paramref name="entryId"/> 而不是路径：调用方（建快照时）手里本来就有条目行，
    /// 再去做一次路径下探是白跑；而 <c>--repair</c> 那条路径恰好反过来 —— 只有路径、没有行。
    /// 两条入口共用同一段 upsert，只是收尾的 UPDATE 一个按 id、一个不做。
    /// </summary>
    public ValueTask<long> RecordUnreadableAsync(
        in FileFailure failure,
        long entryId,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(failure.FolderId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(entryId);
        ThrowIfUnsafe(failure.RelPath);

        var snapshot = failure;
        return RecordCoreAsync(snapshot, entryId, ct);
    }

    /// <summary>
    /// 参数校验**在返回 ValueTask 之前**做（不是放在 async 方法里）。
    /// 差别是可观察的：前者让 <c>RecordAsync(bad)</c> 当场抛 <see cref="ArgumentException"/>，
    /// 后者在 await 时才抛 —— 而调用方经常把返回值丢掉（`_ = await ...` 已经是常态），
    /// 于是"非法路径"从崩溃退化成一条没人看的 UnobservedTaskException。
    /// </summary>
    private static void ThrowIfUnsafe(ReadOnlySpan<char> relPath)
    {
        if (PathGuard.Check(relPath) != PathCheck.Ok)
        {
            throw new ArgumentException("relPath 必须是安全相对路径", nameof(relPath));
        }
    }

    private async ValueTask<long> RecordCoreAsync(FileFailure failure, long? entryId, CancellationToken ct)
    {
        var now = NowMs();
        var state = Errors.Classify(failure.Code) == ErrorClass.Transient
            ? FailureState.Pending
            : FailureState.Quarantined;
        var nextRetry = state == FailureState.Pending ? now + RetryWindowMs : (long?)null;

        try
        {
            await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var transaction = _store.BeginImmediate();
                using var command = _store.Connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO file_failure(folder_id, rel_path, file_id, code, phase, attempts,
                                             first_seen_utc, last_seen_utc, next_retry_utc, state, detail)
                    VALUES($folder, $path, $fid, $code, $phase, $attempts,
                           $now, $now, $nextRetry, $state, $detail)
                    ON CONFLICT(folder_id, rel_path, code) DO UPDATE SET
                      attempts       = file_failure.attempts + 1,
                      last_seen_utc  = excluded.last_seen_utc,
                      phase          = excluded.phase,
                      state          = excluded.state,
                      next_retry_utc = excluded.next_retry_utc,
                      file_id        = COALESCE(excluded.file_id, file_failure.file_id),
                      detail         = COALESCE(excluded.detail, file_failure.detail)
                    RETURNING id
                    """;
                command.Parameters.AddWithValue("$folder", failure.FolderId);
                command.Parameters.AddWithValue("$path", failure.RelPath);
                command.Parameters.AddWithValue("$fid", (object?)failure.FileId ?? DBNull.Value);
                command.Parameters.AddWithValue("$code", FormatCode(failure.Code));
                command.Parameters.AddWithValue("$phase", failure.Phase.ToString());
                command.Parameters.AddWithValue("$attempts", failure.Attempts + 1);
                command.Parameters.AddWithValue("$now", now);
                command.Parameters.AddWithValue("$nextRetry", (object?)nextRetry ?? DBNull.Value);
                command.Parameters.AddWithValue("$state", state.ToString());
                command.Parameters.AddWithValue("$detail", (object?)failure.Detail ?? DBNull.Value);

                var id = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);

                if (entryId is { } target)
                {
                    using var mark = _store.Connection.CreateCommand();
                    mark.Transaction = transaction;
                    mark.CommandText = "UPDATE entry SET stale = 1 WHERE id = $id";
                    mark.Parameters.AddWithValue("$id", target);
                    mark.ExecuteNonQuery();
                }

                transaction.Commit();

                if (_log.IsEnabled(LogLevel.Warn))
                {
                    // 不写真实路径：这条日志会进诊断包，而诊断包会被贴进公开工单。
                    // 同一个文件靠指纹仍然对得上（见 Redaction 的两条规则）。
                    _log.Log(
                        LogEvents.FailureUnreadable,
                        LogLevel.Warn,
                        $"记录不可读失败：{FormatCode(failure.Code)}（{state}）",
                        [
                            new LogField("failureId", id),
                            new LogField("folderId", failure.FolderId),
                            new LogField("relPathHash", Redaction.HashPath(failure.RelPath)),
                            new LogField("code", FormatCode(failure.Code)),
                            new LogField("state", state.ToString()),
                            new LogField("attempts", failure.Attempts + 1),
                        ]);
                }

                return id;
            }
            finally
            {
                _store.WriteGate.Release();
            }
        }
        catch (StorageException ex)
        {
            LogAbandoned(ex);
            return 0;
        }
        catch (SqliteException ex)
        {
            LogAbandoned(ex);
            return 0;
        }
    }

    /// <summary>
    /// "记录失败"这件事本身失败了。<c>Debug.WriteLine</c> 只在挂着调试器时可见，
    /// 而这条路径的后果是"坏文件从失败列表里消失"——必须是 Error 级。
    /// </summary>
    private void LogAbandoned(Exception ex)
    {
        Debug.WriteLine($"[failure] 记录失败放弃：{ex.Message}");

        if (_log.IsEnabled(LogLevel.Error))
        {
            _log.Log(
                LogEvents.FailureUnreadable,
                LogLevel.Error,
                $"记录失败放弃：{ex.Message}",
                [new LogField("exception", ex.GetType().Name)],
                ex);
        }
    }

    /// <summary>
    /// 某个文件夹还有多少条失败记录（不加载行）。诊断包要的是"还有几个坏的"，
    /// 不是"坏的是哪些"——后者要真实路径，而诊断包不允许带真实路径。
    /// </summary>
    public async ValueTask<int> CountAsync(string folderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ct.ThrowIfCancellationRequested();

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var command = _store.Connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM file_failure WHERE folder_id = $folder";
            command.Parameters.AddWithValue("$folder", folderId);
            return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>只读列表，供 Web / CLI 分页。按最近出现时间倒序（用户先看到"还在坏"的）。</summary>
    public async ValueTask<IReadOnlyList<FailureView>> ListAsync(
        string folderId,
        FailureState? state,
        int limit,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ct.ThrowIfCancellationRequested();

        var take = Math.Max(limit, 0);
        if (take == 0)
        {
            return [];
        }

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var command = _store.Connection.CreateCommand();
            command.CommandText = ViewColumns
                + " FROM file_failure WHERE folder_id = $folder"
                + (state is null ? string.Empty : " AND state = $state")
                + " ORDER BY last_seen_utc DESC, id DESC LIMIT $limit";
            command.Parameters.AddWithValue("$folder", folderId);
            command.Parameters.AddWithValue("$limit", take);
            if (state is { } s)
            {
                command.Parameters.AddWithValue("$state", s.ToString());
            }

            var rows = new List<FailureView>(Math.Min(take, 200));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(ReadView(reader));
            }

            return rows;
        }
        catch (SqliteException ex)
        {
            throw new StorageException("读取失败列表出错", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>
    /// 用户手动回归（<c>--repair</c> / UI 的"重试"）：删失败记录 + 清 <c>stale/blocked</c>。
    /// 幂等：没有记录返回 0。
    ///
    /// 条目按 <c>(parent_id, name)</c> 逐段定位（<see cref="IndexStore.ResolvePathAsync"/>）——
    /// 这一段以前查 <c>path_cache</c>，而那张表没有任何写入点，于是这条 UPDATE **恒更新 0 行**：
    /// 失败记录删掉了，条目上的 stale 却永远留着，两个状态从此互相矛盾（审计 P1-5）。
    /// 定位放在事务**外面**是刻意的：事务里所有命令都必须显式挂 <c>Transaction</c>，
    /// 而解析是一个只读查询；先解析再开事务，只留下一个无害的窗口 —— 条目在两步之间被删，
    /// 那句 UPDATE 影响 0 行，本来也不需要清一个不存在的条目。
    /// </summary>
    public ValueTask<int> ResolveAsync(string folderId, ReadOnlySpan<char> relPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        var path = relPath.ToString();
        if (PathGuard.Check(path) != PathCheck.Ok)
        {
            throw new ArgumentException("relPath 必须是安全相对路径", nameof(relPath));
        }

        return ResolveCoreAsync(folderId, path, ct);
    }

    private async ValueTask<int> ResolveCoreAsync(string folderId, string relPath, CancellationToken ct)
    {
        var entry = await _store.ResolvePathAsync(folderId, relPath, ct).ConfigureAwait(false);

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _store.BeginImmediate();

            using var delete = _store.Connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM file_failure WHERE folder_id = $folder AND rel_path = $path";
            delete.Parameters.AddWithValue("$folder", folderId);
            delete.Parameters.AddWithValue("$path", relPath);
            var removed = delete.ExecuteNonQuery();

            if (entry is not null)
            {
                using var unblock = _store.Connection.CreateCommand();
                unblock.Transaction = transaction;

                // 带 `AND (stale <> 0 OR blocked <> 0)` 只为少写一行 WAL：绝大多数条目本来就是干净
                // 的，无谓的 UPDATE 会让每次 repair 都把整页重写一遍。
                unblock.CommandText = """
                    UPDATE entry SET stale = 0, blocked = 0
                    WHERE id = $id AND (stale <> 0 OR blocked <> 0)
                    """;
                unblock.Parameters.AddWithValue("$id", entry.Id);
                unblock.ExecuteNonQuery();
            }

            transaction.Commit();
            return removed;
        }
        catch (SqliteException ex)
        {
            throw new StorageException("回归失败记录出错", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    /// <summary>
    /// 清扫失败表，返回删除的行数。
    ///
    /// **两条规则合起来才叫"有上限"**（审计：失败表单调增长）：
    /// 1. 按时间：<paramref name="retention"/> 内没再出现过的行一律删 —— 不再只删 <c>Resolved</c>。
    ///    旧实现只清 <c>Resolved</c>，而这个状态没有任何写入点，于是清扫等于空转，
    ///    真正在增长的行（<c>Pending</c> / <c>Quarantined</c>）一条也删不掉。
    ///    判据是 <c>last_seen_utc</c>：文件还在坏着，下一轮扫描会重新记一遍把时间刷新，
    ///    所以"老到过期"只说明它早就不失败了。
    /// 2. 按条数：每个文件夹最多留 <paramref name="maxPerFolder"/> 条最新的。
    ///    防的是另一种增长 —— 失败的文件总不重复（下载目录、临时文件、路径天天换），
    ///    每一行 <c>last_seen_utc</c> 都是新的，时间规则永远够不着它，表只增不减。
    ///    留最新的是因为"最近还在失败"才是用户要看的那一批。
    /// </summary>
    public async ValueTask<int> SweepAsync(TimeSpan retention, int maxPerFolder, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPerFolder, 1);
        ct.ThrowIfCancellationRequested();

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _store.BeginImmediate();

            using var expired = _store.Connection.CreateCommand();
            expired.Transaction = transaction;
            expired.CommandText = "DELETE FROM file_failure WHERE last_seen_utc < $cutoff";
            expired.Parameters.AddWithValue("$cutoff", NowMs() - (long)retention.TotalMilliseconds);
            var removed = expired.ExecuteNonQuery();

            using var overflow = _store.Connection.CreateCommand();
            overflow.Transaction = transaction;

            // 窗口函数按文件夹编号，只留前 maxPerFolder 名（SQLite 3.25+，随 Microsoft.Data.Sqlite 带进来）。
            overflow.CommandText = """
                DELETE FROM file_failure WHERE id IN (
                  SELECT id FROM (
                    SELECT id, ROW_NUMBER() OVER (
                      PARTITION BY folder_id ORDER BY last_seen_utc DESC, id DESC) AS rn
                    FROM file_failure
                  ) WHERE rn > $max
                )
                """;
            overflow.Parameters.AddWithValue("$max", maxPerFolder);
            removed += overflow.ExecuteNonQuery();

            transaction.Commit();
            return removed;
        }
        catch (SqliteException ex)
        {
            throw new StorageException("清扫失败记录出错", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }

    private static FailureView ReadView(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetInt64(3),
        ParseCode(reader.GetString(4)),
        Enum.TryParse<FailurePhase>(reader.GetString(5), out var phase) ? phase : FailurePhase.Scan,
        reader.GetInt32(6),
        reader.GetInt64(7),
        reader.GetInt64(8),
        reader.IsDBNull(9) ? null : reader.GetInt64(9),
        Enum.TryParse<FailureState>(reader.GetString(10), out var state) ? state : FailureState.Quarantined,
        reader.IsDBNull(11) ? null : reader.GetString(11));

    /// <summary>
    /// 错误码落库为 <c>FS-3001</c>：跨版本可读，比裸整数更容易在 sqlite3 CLI 里辨认。
    /// 公开是因为 <c>--failures</c> 要打印同一个格式 —— 两处各写一份 <c>$"FS-{..:D4}"</c>
    /// 就等着某天只改了一处，然后"库里是 FS-5001、CLI 显示 FS-5001 "（多个空格之类）对不上。
    /// </summary>
    public static string FormatCode(ErrorCode code) => $"FS-{(int)code:D4}";

    private static ErrorCode ParseCode(string text) =>
        text.Length == 7 && text.StartsWith("FS-", StringComparison.Ordinal)
        && int.TryParse(text.AsSpan(3), out var value)
            ? (ErrorCode)value
            : ErrorCode.Unknown;

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

// 这里曾经有一个 `StaleMarker.MarkStale(folderId, relPath, stale)`：同步方法、
// 用 `WriteGate.Wait()` 占一个线程池线程、唯一实现是 `UPDATE ... WHERE id IN (SELECT entry_id
// FROM path_cache ...)` —— 在**没有任何写入点**的表上，它恒更新 0 行，于是"标记 stale"这件事
// 从落地那天起就没有生效过，而调用点为零这件事让它连报错的机会都没有。
//
// 删掉而不是改成异步，因为它的两个语义已被两处更准确的方法吸收：
//   * "读不到 → 记一笔并置 stale" = `FailureStore.RecordUnreadableAsync`（同事务，不分裂状态）；
//   * "修好了 → 清 stale"        = `FailureStore.ResolveAsync`（按条目 id 清，不再查路径表）。
// 保留一个抽象的"标记器"只会诱使下一个人再给它配一张缓存表。

