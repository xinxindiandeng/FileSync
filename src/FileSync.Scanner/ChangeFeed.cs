using System.Runtime.CompilerServices;
using FileSync.Core;

namespace FileSync.Scanner;

/// <summary>
/// 去抖后的有界投递队列（SCAN-M04）。<see cref="Push"/> 在窗口内合并，
/// <see cref="DrainAsync"/> 按到期顺序取出、每次最多 256 条，并吞掉自写回声。
///
/// 背压（Y1-08）：待处理的不同文件数达到容量时 <see cref="Push"/> 阻塞，
/// 由消费端下一次 Drain 唤醒 —— 不丢事件，只让扫描侧慢下来。
/// </summary>
public sealed class ChangeFeed
{
    /// <summary>单批上限（文档 SCAN-M04）。</summary>
    public const int BatchLimit = 256;

    private readonly object _gate = new();
    private readonly ChangeDebouncer _debouncer;
    private readonly TimeProvider _clock;
    private readonly int _capacity;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Dictionary<SuppressKey, DateTimeOffset> _suppressed = [];

    public ChangeFeed(int capacity = 4096, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
        _clock = clock ?? TimeProvider.System;
        _debouncer = new ChangeDebouncer(clock: _clock);
    }

    /// <summary>
    /// 投递一条变更。命中抑制指纹直接丢弃；队列满时阻塞调用方（不要在有 UI 锁的线程上调）。
    /// </summary>
    public void Push(in ChangeEvent e)
    {
        try
        {
            lock (_gate)
            {
                if (IsSuppressed(e, _clock.GetUtcNow()))
                {
                    return;
                }

                while (_debouncer.Count >= _capacity && !_debouncer.Contains(e))
                {
                    Monitor.Wait(_gate);
                }

                _debouncer.Push(e);
            }
        }
        finally
        {
            // 即使被抑制也唤醒一次：让 DrainAsync 重新计算等待时间，避免它睡着错过别的到期项。
            _wake.Release();
        }
    }

    /// <summary>登记自写指纹。TTL 内的同身份事件在 <see cref="Push"/> 被吞掉（评审 G2）。</summary>
    public void Suppress(in EchoFingerprint fp, TimeSpan ttl)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);

        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            Purge(now);
            _suppressed[SuppressKey.Of(fp.FileId, fp.Name)] = now + ttl;
        }
    }

    /// <summary>持续取出到期批次。取消即结束；调用方负责循环消费（ENGN 的 Apply 入口）。</summary>
    public async IAsyncEnumerable<IReadOnlyList<ChangeEvent>> DrainAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan? wait;
            lock (_gate)
            {
                wait = _debouncer.TimeUntilNextDue();
            }

            if (wait is null)
            {
                // 没有待处理项：等下一次 Push 叫醒。
                await _wake.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait.Value, ct).ConfigureAwait(false);
            }

            IReadOnlyList<ChangeEvent> due;
            lock (_gate)
            {
                due = _debouncer.DrainDue(BatchLimit);
                // 消费后腾出容量，唤醒可能被背压挡住的扫描线程。
                Monitor.PulseAll(_gate);
            }

            if (due.Count > 0)
            {
                yield return due;
            }
        }
    }

    private bool IsSuppressed(in ChangeEvent e, DateTimeOffset now)
    {
        Purge(now);
        var key = SuppressKey.Of(e.FileId, e.Name);
        return _suppressed.TryGetValue(key, out var until) && until > now;
    }

    private void Purge(DateTimeOffset now)
    {
        if (_suppressed.Count == 0)
        {
            return;
        }

        List<SuppressKey>? expired = null;
        foreach (var (key, until) in _suppressed)
        {
            if (until <= now)
            {
                (expired ??= []).Add(key);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var key in expired)
        {
            _suppressed.Remove(key);
        }
    }

    /// <summary>抑制键与去抖键同构：FileId 优先，FSW 的 0 退回路径。</summary>
    private readonly record struct SuppressKey(ulong FileId, string Name)
    {
        public static SuppressKey Of(ulong fileId, string name) =>
            new(fileId, fileId == 0 ? name : string.Empty);
    }
}
