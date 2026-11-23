using System.Buffers.Binary;

namespace FileSync.Core;

/// <summary>两个版本向量之间的关系。判断"谁更新"只认这个结果，不看 mtime。</summary>
public enum VersionRelation
{
    Equal,
    Greater,
    Less,
    Concurrent,
}

/// <summary>
/// 版本向量：每台设备一个单调计数器，用来判断因果序。
/// 不可变集合（每次 <see cref="Increment"/> 返回新实例），条目按设备 ID 升序存放，
/// 这样序列化结果与比较遍历都是确定的。
/// </summary>
public sealed class VersionVector : IEquatable<VersionVector>
{
    /// <summary>
    /// 设备数硬上限。超过 64 台设备写同一文件时，比较会退化为按 mtime+device 裁决；
    /// 上限本身就是协议语义（ADR-010 提案），不是随手定的性能阈值。
    /// </summary>
    public const int MaxDevices = 64;

    /// <summary>单条条目字节数：设备 8B + 计数 8B。</summary>
    private const int EntryBytes = 16;

    private readonly (ulong Device, ulong Counter)[] _entries;

    /// <summary>空向量，单例零分配。</summary>
    public static VersionVector Empty { get; } = new([]);

    private VersionVector((ulong Device, ulong Counter)[] entries) => _entries = entries;

    /// <summary>设备条目数。</summary>
    public int Count => _entries.Length;

    /// <summary>取某设备的计数；不存在的设备为 0，与"从未同步过"等价。</summary>
    public ulong this[ulong device]
    {
        get
        {
            var index = IndexOf(device);
            return index >= 0 ? _entries[index].Counter : 0;
        }
    }

    /// <summary>
    /// 让某设备计数 +1，返回新实例。超过 <see cref="MaxDevices"/> 时抛异常：
    /// 此时调用方应退化为 mtime+device 裁决并记 Warning（不是静默扩容）。
    /// </summary>
    public VersionVector Increment(ulong device)
    {
        var index = IndexOf(device);
        if (index >= 0)
        {
            var copy = CloneEntries();
            copy[index] = (device, copy[index].Counter + 1);
            return new VersionVector(copy);
        }

        if (_entries.Length >= MaxDevices)
        {
            throw new InvalidOperationException(
                $"版本向量最多 {MaxDevices} 个设备；超限应退化为按 mtime+device 裁决");
        }

        var insertAt = 0;
        while (insertAt < _entries.Length && _entries[insertAt].Device < device)
        {
            insertAt++;
        }

        var next = new (ulong Device, ulong Counter)[_entries.Length + 1];
        Array.Copy(_entries, 0, next, 0, insertAt);
        next[insertAt] = (device, 1);
        Array.Copy(_entries, insertAt, next, insertAt + 1, _entries.Length - insertAt);
        return new VersionVector(next);
    }

    /// <summary>
    /// 合并两个向量（逐设备取最大计数）。冲突裁决用：合并结果同时支配双方，
    /// 再 <see cref="Increment"/> 一次，才能让"保留本地"的版本压过对端的并发版本。
    /// 只 <c>Increment</c> 不合并是不够的 —— 对方独有的设备计数会让关系仍是 Concurrent。
    /// 计数为 0 的条目等价于"没有"，不保留。
    /// </summary>
    public VersionVector Merge(VersionVector other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (ReferenceEquals(this, other))
        {
            return this;
        }

        var merged = new List<(ulong Device, ulong Counter)>(_entries.Length + other._entries.Length);
        var i = 0;
        var j = 0;

        while (i < _entries.Length && j < other._entries.Length)
        {
            var a = _entries[i];
            var b = other._entries[j];

            if (a.Device == b.Device)
            {
                var counter = Math.Max(a.Counter, b.Counter);
                if (counter > 0)
                {
                    merged.Add((a.Device, counter));
                }

                i++;
                j++;
            }
            else if (a.Device < b.Device)
            {
                if (a.Counter > 0)
                {
                    merged.Add(a);
                }

                i++;
            }
            else
            {
                if (b.Counter > 0)
                {
                    merged.Add(b);
                }

                j++;
            }
        }

        while (i < _entries.Length)
        {
            if (_entries[i].Counter > 0)
            {
                merged.Add(_entries[i]);
            }

            i++;
        }

        while (j < other._entries.Length)
        {
            if (other._entries[j].Counter > 0)
            {
                merged.Add(other._entries[j]);
            }

            j++;
        }

        if (merged.Count > MaxDevices)
        {
            throw new InvalidOperationException(
                $"合并后版本向量有 {merged.Count} 个设备，超过上限 {MaxDevices}；应退化为按 mtime+device 裁决");
        }

        return new VersionVector(merged.ToArray());
    }

    /// <summary>
    /// 按文档契约比较：全等 → Equal；一方处处不小于且至少一处更大 → Greater/Less；
    /// 双方各有一处更大 → Concurrent。
    /// </summary>
    public VersionRelation Compare(VersionVector other)
    {
        ArgumentNullException.ThrowIfNull(other);

        var greater = false;
        var less = false;
        var i = 0;
        var j = 0;

        while (i < _entries.Length && j < other._entries.Length)
        {
            var a = _entries[i];
            var b = other._entries[j];

            if (a.Device == b.Device)
            {
                if (a.Counter > b.Counter)
                {
                    greater = true;
                }
                else if (a.Counter < b.Counter)
                {
                    less = true;
                }

                i++;
                j++;
            }
            else if (a.Device < b.Device)
            {
                // 对方没有这台设备，等价于计数 0。
                if (a.Counter > 0)
                {
                    greater = true;
                }

                i++;
            }
            else
            {
                if (b.Counter > 0)
                {
                    less = true;
                }

                j++;
            }
        }

        while (i < _entries.Length)
        {
            if (_entries[i++].Counter > 0)
            {
                greater = true;
            }
        }

        while (j < other._entries.Length)
        {
            if (other._entries[j++].Counter > 0)
            {
                less = true;
            }
        }

        if (!greater && !less)
        {
            return VersionRelation.Equal;
        }

        if (greater && !less)
        {
            return VersionRelation.Greater;
        }

        return less && !greater ? VersionRelation.Less : VersionRelation.Concurrent;
    }

    /// <summary>
    /// 确定性序列化：<c>count:byte</c> + <c>(device:u64 LE, counter:u64 LE)*</c>。
    /// 只写索引 blob，不参与网络协议。缓冲区不足视为编程错误。
    /// </summary>
    public int WriteTo(Span<byte> dst)
    {
        var needed = 1 + _entries.Length * EntryBytes;
        if (dst.Length < needed)
        {
            throw new ArgumentException($"版本向量至少需要 {needed} 字节", nameof(dst));
        }

        dst[0] = (byte)_entries.Length;
        var offset = 1;
        foreach (var entry in _entries)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(dst[offset..], entry.Device);
            BinaryPrimitives.WriteUInt64LittleEndian(dst[(offset + 8)..], entry.Counter);
            offset += EntryBytes;
        }

        return needed;
    }

    /// <summary>
    /// 从不可信字节读取。截断、<c>count &gt; 64</c>、设备重复/乱序都返回 false，
    /// 不抛异常 —— 损坏的索引条目应标记为"需重扫"，而不是让进程崩掉。
    /// </summary>
    public static bool TryReadFrom(ReadOnlySpan<byte> src, out VersionVector vector, out int consumed)
    {
        vector = Empty;
        consumed = 0;

        if (src.IsEmpty)
        {
            return false;
        }

        var count = src[0];
        if (count > MaxDevices)
        {
            return false;
        }

        var needed = 1 + count * EntryBytes;
        if (src.Length < needed)
        {
            return false;
        }

        var entries = new (ulong Device, ulong Counter)[count];
        var offset = 1;
        for (var i = 0; i < count; i++)
        {
            var device = BinaryPrimitives.ReadUInt64LittleEndian(src[offset..]);
            var counter = BinaryPrimitives.ReadUInt64LittleEndian(src[(offset + 8)..]);

            // 格式要求严格升序：既保证序列化确定，也把损坏输入挡在这里。
            if (i > 0 && device <= entries[i - 1].Device)
            {
                return false;
            }

            entries[i] = (device, counter);
            offset += EntryBytes;
        }

        vector = new VersionVector(entries);
        consumed = needed;
        return true;
    }

    /// <inheritdoc />
    public bool Equals(VersionVector? other)
    {
        if (other is null || _entries.Length != other._entries.Length)
        {
            return false;
        }

        for (var i = 0; i < _entries.Length; i++)
        {
            if (_entries[i] != other._entries[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is VersionVector other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var entry in _entries)
        {
            hash.Add(entry.Device);
            hash.Add(entry.Counter);
        }

        return hash.ToHashCode();
    }

    /// <summary>二分查找设备；条目已按 Device 升序。</summary>
    private int IndexOf(ulong device)
    {
        var low = 0;
        var high = _entries.Length - 1;
        while (low <= high)
        {
            var mid = low + ((high - low) >> 1);
            var current = _entries[mid].Device;
            if (current == device)
            {
                return mid;
            }

            if (current < device)
            {
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return -1;
    }

    private (ulong Device, ulong Counter)[] CloneEntries()
        => ((ulong Device, ulong Counter)[])_entries.Clone();
}
