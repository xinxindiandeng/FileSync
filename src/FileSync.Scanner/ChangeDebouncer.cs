using FileSync.Core;

namespace FileSync.Scanner;

/// <summary>
/// 变更合并（SCAN-M04 去抖）。500 ms 窗口内同一个文件只留一条，按 CORE-M06 的优先级合并，
/// 避免"保存一次触发 10 次 hash"。
///
/// 时间来自注入的 <see cref="TimeProvider"/>：自检可以直接拨快时钟，不用真的等 500 ms。
/// 本类型**非线程安全**，由 <see cref="ChangeFeed"/> 串行调用。
/// </summary>
public sealed class ChangeDebouncer
{
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromMilliseconds(500);

    private readonly Dictionary<Key, Entry> _pending = [];
    private readonly TimeSpan _window;
    private readonly TimeProvider _clock;

    public ChangeDebouncer(TimeSpan? window = null, TimeProvider? clock = null)
    {
        _window = window ?? DefaultWindow;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_window, TimeSpan.Zero);
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>当前窗口内待产出的条数（去重后，不是事件数）。</summary>
    public int Count => _pending.Count;

    /// <summary>入队并合并。每次入队都重置该文件的窗口（最后一次写入后 500 ms 才产出）。</summary>
    public void Push(in ChangeEvent e)
    {
        var key = Key.Of(e);
        var due = _clock.GetUtcNow() + _window;

        if (!_pending.TryGetValue(key, out var existing))
        {
            _pending[key] = new Entry(e, due);
            return;
        }

        var merged = Merge(existing.Event, e);
        if (merged is null)
        {
            // Created + Deleted：文件从未真正存在过，整条丢弃。
            _pending.Remove(key);
            return;
        }

        _pending[key] = new Entry(merged.Value, due);
    }

    internal bool Contains(in ChangeEvent e) => _pending.ContainsKey(Key.Of(e));

    /// <summary>距离最早一条到期还有多久；没有待处理返回 null，已到期返回 <see cref="TimeSpan.Zero"/>。</summary>
    internal TimeSpan? TimeUntilNextDue()
    {
        if (_pending.Count == 0)
        {
            return null;
        }

        var earliest = DateTimeOffset.MaxValue;
        foreach (var entry in _pending.Values)
        {
            if (entry.Due < earliest)
            {
                earliest = entry.Due;
            }
        }

        var wait = earliest - _clock.GetUtcNow();
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    /// <summary>取出最多 <paramref name="max"/> 条已到期的变更；未到期的留在窗口里。</summary>
    internal IReadOnlyList<ChangeEvent> DrainDue(int max = int.MaxValue)
    {
        if (_pending.Count == 0 || max <= 0)
        {
            return [];
        }

        var now = _clock.GetUtcNow();
        List<ChangeEvent>? due = null;
        List<Key>? expired = null;

        foreach (var (key, entry) in _pending)
        {
            if (due is not null && due.Count >= max)
            {
                break;
            }

            if (entry.Due > now)
            {
                continue;
            }

            (due ??= []).Add(entry.Event);
            (expired ??= []).Add(key);
        }

        if (expired is null)
        {
            return [];
        }

        foreach (var key in expired)
        {
            _pending.Remove(key);
        }

        return due!;
    }

    /// <summary>
    /// 合并规则（文档 SCAN-M04 表）。任何合并都保留最新路径；Renamed + Modified 保留 OldName，
    /// 内容以最后一次为准（引擎据此重新 hash，事件本身不需要额外标记）。
    /// </summary>
    private static ChangeEvent? Merge(in ChangeEvent existing, in ChangeEvent incoming)
    {
        if (incoming.Kind == ChangeKind.Deleted)
        {
            return existing.Kind == ChangeKind.Created ? null : incoming;
        }

        return incoming.Kind switch
        {
            ChangeKind.Created or ChangeKind.Renamed => incoming,
            ChangeKind.Modified => existing.Kind switch
            {
                ChangeKind.Created => existing with { Name = incoming.Name },
                ChangeKind.Renamed => existing,
                _ => incoming,
            },
            // MetadataOnly 永远不覆盖内容类变更：否则一次 ACL 变更会吞掉真实的 Modified。
            _ => existing,
        };
    }

    /// <summary>FileId 非 0 时按 ID 合并（重命名后仍是同一条），FSW 的 0 退回按路径合并。</summary>
    private readonly record struct Key(ulong FileId, string Name)
    {
        public static Key Of(in ChangeEvent e) =>
            new(e.FileId, e.FileId == 0 ? e.Name : string.Empty);
    }

    private readonly record struct Entry(ChangeEvent Event, DateTimeOffset Due);
}
