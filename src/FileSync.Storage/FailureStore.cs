using System.Diagnostics;
using System.Globalization;
using FileSync.Core;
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

    public FailureStore(IndexStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>
    /// 记录一次失败。返回行 id；写库失败返回 0 并只记 Debug ——
    /// 记录失败本身不能中断扫描，否则"磁盘很忙"会升级成"同步停摆"。
    /// </summary>
    public ValueTask<long> RecordAsync(in FileFailure failure, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(failure.FolderId);
        if (PathGuard.Check(failure.RelPath) != PathCheck.Ok)
        {
            throw new ArgumentException("relPath 必须是安全相对路径", nameof(failure));
        }

        // 异步方法不能带 in 参数（CS1988），值类型复制一份再交给核心实现。
        var snapshot = failure;
        return RecordCoreAsync(snapshot, ct);
    }

    private async ValueTask<long> RecordCoreAsync(FileFailure failure, CancellationToken ct)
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
                transaction.Commit();
                return id;
            }
            finally
            {
                _store.WriteGate.Release();
            }
        }
        catch (StorageException ex)
        {
            Debug.WriteLine($"[failure] 记录失败放弃：{ex.Message}");
            return 0;
        }
        catch (SqliteException ex)
        {
            Debug.WriteLine($"[failure] 记录失败放弃：{ex.Message}");
            return 0;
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
    /// 用户手动回归（<c>fsync repair</c>）：删失败记录 + 清 <c>stale/blocked</c>。
    /// 幂等：没有记录返回 0。路径到条目的映射靠 <c>path_cache</c>；缓存没命中时只清记录，
    /// 下次扫描会重新判定（宁可不改索引，也不要猜路径对应的条目）。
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

            using var unblock = _store.Connection.CreateCommand();
            unblock.Transaction = transaction;
            unblock.CommandText = """
                UPDATE entry SET stale = 0, blocked = 0
                WHERE id IN (SELECT entry_id FROM path_cache WHERE full_path = $path)
                """;
            unblock.Parameters.AddWithValue("$path", relPath);
            unblock.ExecuteNonQuery();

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

    /// <summary>清扫已回归（Resolved）且超过保留期的行，返回删除数。</summary>
    public async ValueTask<int> SweepAsync(TimeSpan olderThan, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(olderThan, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();

        await _store.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _store.BeginImmediate();
            using var command = _store.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM file_failure WHERE state = $state AND last_seen_utc < $cutoff";
            command.Parameters.AddWithValue("$state", FailureState.Resolved.ToString());
            command.Parameters.AddWithValue("$cutoff", NowMs() - (long)olderThan.TotalMilliseconds);
            var removed = command.ExecuteNonQuery();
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

    /// <summary>错误码落库为 <c>FS-3001</c>：跨版本可读，比裸整数更容易在 sqlite3 CLI 里辨认。</summary>
    private static string FormatCode(ErrorCode code) => $"FS-{(int)code:D4}";

    private static ErrorCode ParseCode(string text) =>
        text.Length == 7 && text.StartsWith("FS-", StringComparison.Ordinal)
        && int.TryParse(text.AsSpan(3), out var value)
            ? (ErrorCode)value
            : ErrorCode.Unknown;

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

/// <summary>
/// 索引标记（STOR-M09 的 StaleMarker）：<c>stale=1</c> 的条目不参与 outbound 推送，
/// 这是"读不到 ≠ 空文件"的唯一防线（§11.4 规则 4）。
/// </summary>
public sealed class StaleMarker
{
    private readonly IndexStore _store;

    public StaleMarker(IndexStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>
    /// 标记/取消标记。条目不存在是正常情况（扫描与写库之间有竞态），静默忽略。
    /// <paramref name="folderId"/> 为对齐文档签名保留：<c>path_cache</c> 目前没有 folder 维度。
    /// </summary>
    public void MarkStale(string folderId, ReadOnlySpan<char> relPath, bool stale)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        if (PathGuard.Check(relPath) != PathCheck.Ok)
        {
            return;
        }

        var path = relPath.ToString();
        _store.WriteGate.Wait();
        try
        {
            using var transaction = _store.BeginImmediate();
            using var command = _store.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE entry SET stale = $stale
                WHERE id IN (SELECT entry_id FROM path_cache WHERE full_path = $path)
                """;
            command.Parameters.AddWithValue("$stale", stale ? 1 : 0);
            command.Parameters.AddWithValue("$path", path);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch (SqliteException ex)
        {
            throw new StorageException("标记 stale 出错", ex);
        }
        finally
        {
            _store.WriteGate.Release();
        }
    }
}
