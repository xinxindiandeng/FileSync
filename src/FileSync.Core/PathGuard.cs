using System.Text;

namespace FileSync.Core;

/// <summary>
/// 相对路径校验结果。每个值对应一类真实攻击或真实故障，
/// 调用方按值决定"拒绝/降级/记日志"，不需要解析异常消息。
/// </summary>
public enum PathCheck
{
    Ok,
    Empty,
    Absolute,
    UncRoot,
    ParentEscape,
    NulOrControl,
    InvalidChar,
    Ads,
    ReservedName,
    TrailingDotOrSpace,
    SegmentTooLong,
    TotalTooLong,
}

/// <summary>
/// 路径安全的纯字符串层：把不可信字符串变成可安全拼接的相对路径，或明确拒绝。
/// 不做 I/O、不做 junction 检查（那需要句柄，属于 STOR-M07）。
/// 全仓对不可信相对路径的拼接只允许走 <see cref="Join"/>。
/// </summary>
public static class PathGuard
{
    /// <summary>Windows 单段上限。</summary>
    public const int MaxSegmentChars = 255;

    /// <summary>整条相对路径上限。文档用 33000 字符作为拒绝样本，这里留出余量。</summary>
    public const int MaxTotalChars = 32000;

    /// <summary>
    /// 校验相对路径。返回枚举，不抛异常（E1-01）。
    /// 接受重复分隔符与尾随分隔符（归一化时折叠），其余一律拒绝。
    /// </summary>
    public static PathCheck Check(ReadOnlySpan<char> relPath)
    {
        if (relPath.IsEmpty)
        {
            return PathCheck.Empty;
        }

        // 拆半的 UTF-16 代理对无法编码成合法 UTF-8，属于必须拒绝的恶意样本。
        if (HasUnpairedSurrogate(relPath))
        {
            return PathCheck.InvalidChar;
        }

        // 控制字符在任何位置都不合法；先整体扫一遍，避免后面逐段重复判断。
        foreach (var c in relPath)
        {
            if (c == '\0' || char.IsControl(c))
            {
                return PathCheck.NulOrControl;
            }
        }

        if (relPath[0] is '/' or '\\')
        {
            return relPath.Length >= 2 && relPath[1] is '/' or '\\'
                ? PathCheck.UncRoot
                : PathCheck.Absolute;
        }

        // 盘符绝对路径（C:\ 或 C:/）。C:x 这种驱动器相对路径会在下面按 ADS 拒绝。
        if (relPath.Length >= 2
            && char.IsAsciiLetter(relPath[0])
            && relPath[1] == ':'
            && (relPath.Length == 2 || relPath[2] is '/' or '\\'))
        {
            return PathCheck.Absolute;
        }

        var total = 0;
        var start = 0;
        for (var i = 0; i <= relPath.Length; i++)
        {
            if (i != relPath.Length && relPath[i] is not ('/' or '\\'))
            {
                continue;
            }

            var segment = relPath[start..i];
            start = i + 1;

            // 重复分隔符与尾随分隔符：折叠，不算错误。
            if (segment.IsEmpty)
            {
                continue;
            }

            var result = CheckSegment(segment);
            if (result != PathCheck.Ok)
            {
                return result;
            }

            total += segment.Length + (total > 0 ? 1 : 0);
            if (total > MaxTotalChars)
            {
                return PathCheck.TotalTooLong;
            }
        }

        return PathCheck.Ok;
    }

    /// <summary>
    /// 归一化：统一用 '/' 分隔、折叠重复分隔符、去掉尾随分隔符。
    /// 校验失败或目标缓冲区不足都返回 false；不抛异常。
    /// </summary>
    public static bool TryNormalize(ReadOnlySpan<char> relPath, Span<char> dst, out int written)
    {
        written = 0;
        if (Check(relPath) != PathCheck.Ok)
        {
            return false;
        }

        var start = 0;
        for (var i = 0; i <= relPath.Length; i++)
        {
            if (i != relPath.Length && relPath[i] is not ('/' or '\\'))
            {
                continue;
            }

            var segment = relPath[start..i];
            start = i + 1;
            if (segment.IsEmpty)
            {
                continue;
            }

            var needed = written > 0 ? segment.Length + 1 : segment.Length;
            if (written + needed > dst.Length)
            {
                return false;
            }

            if (written > 0)
            {
                dst[written++] = '/';
            }

            segment.CopyTo(dst[written..]);
            written += segment.Length;
        }

        return written > 0;
    }

    /// <summary>
    /// 字符串层判断 candidate 是否在 root 之下。前提：两侧都已是 Path.GetFullPath 的结果。
    /// 句柄级复核（junction/symlink）在 STOR-M07，不在本方法职责内。
    /// </summary>
    public static bool IsWithinRoot(ReadOnlySpan<char> rootFull, ReadOnlySpan<char> candidateFull)
    {
        var root = TrimEndSeparators(rootFull);
        var candidate = TrimEndSeparators(candidateFull);

        if (root.IsEmpty)
        {
            return candidate.IsEmpty;
        }

        if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // candidate 必须比 root 多出"分隔符 + 至少一个字符"，否则 C:\root2 会被误判进 C:\root。
        return candidate.Length > root.Length
            && candidate[root.Length] is '/' or '\\'
            && candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 转成 \\?\ 扩展路径（长路径支持）。不做截断，超出目标缓冲区返回 false。
    /// </summary>
    public static bool TryToExtended(ReadOnlySpan<char> full, Span<char> dst, out int written)
    {
        written = 0;
        if (!Path.IsPathFullyQualified(full))
        {
            return false;
        }

        ReadOnlySpan<char> prefix;
        ReadOnlySpan<char> rest;

        if (full.StartsWith(@"\\?\"))
        {
            prefix = default;
            rest = full;
        }
        else if (full.StartsWith(@"\\"))
        {
            // UNC 必须写成 \\?\UNC\server\share，直接加 \\?\ 是无效路径。
            prefix = @"\\?\UNC\";
            rest = full[2..];
        }
        else
        {
            prefix = @"\\?\";
            rest = full;
        }

        var total = prefix.Length + rest.Length;
        if (total > dst.Length)
        {
            return false;
        }

        prefix.CopyTo(dst);
        rest.CopyTo(dst[prefix.Length..]);
        written = total;
        return true;
    }

    /// <summary>日志安全形式：截断到 256 字符，控制字符替换成 '?'（P1-07）。</summary>
    public static string SanitizeForLog(ReadOnlySpan<char> path)
    {
        const int MaxKeep = 256;

        var keep = Math.Min(path.Length, MaxKeep);
        var truncated = path.Length > keep;
        var builder = new StringBuilder(keep + 1);

        for (var i = 0; i < keep; i++)
        {
            var c = path[i];
            builder.Append(char.IsControl(c) ? '?' : c);
        }

        if (truncated)
        {
            builder.Append('…');
        }

        return builder.ToString();
    }

    /// <summary>Windows 保留名；扩展名不豁免（CON.txt 同样非法）。</summary>
    public static bool IsReservedName(ReadOnlySpan<char> segment)
    {
        var stem = segment;
        var dot = stem.IndexOf('.');
        if (dot >= 0)
        {
            stem = stem[..dot];
        }

        stem = stem.TrimEnd(' ');
        if (stem.Length is < 3 or > 4)
        {
            return false;
        }

        Span<char> upper = stackalloc char[4];
        for (var i = 0; i < stem.Length; i++)
        {
            upper[i] = char.ToUpperInvariant(stem[i]);
        }

        var name = upper[..stem.Length];
        if (name.SequenceEqual("CON") || name.SequenceEqual("PRN")
            || name.SequenceEqual("AUX") || name.SequenceEqual("NUL"))
        {
            return true;
        }

        return name.Length == 4
            && (name[..3].SequenceEqual("COM") || name[..3].SequenceEqual("LPT"))
            && name[3] is >= '1' and <= '9';
    }

    /// <summary>备用数据流：冒号在任何位置都不合法。</summary>
    public static bool HasAds(ReadOnlySpan<char> segment) => segment.IndexOf(':') >= 0;

    /// <summary>单段是否可作为文件名：组合 ADS、保留名、长度、尾随点/空格与非法字符。</summary>
    public static bool IsValidSegment(ReadOnlySpan<char> segment) => CheckSegment(segment) == PathCheck.Ok;

    /// <summary>
    /// 唯一允许的路径拼接入口。只用 Path.Join：Path.Combine 遇到绝对路径会静默丢根（I2-06）。
    /// </summary>
    public static string Join(string rootFull, ReadOnlySpan<char> normalizedRel)
    {
        if (normalizedRel.IsEmpty)
        {
            return rootFull;
        }

        var relative = normalizedRel.ToString().Replace('/', Path.DirectorySeparatorChar);
        return Path.Join(rootFull, relative);
    }

    /// <summary>单段规则。调用方已保证段非空。</summary>
    private static PathCheck CheckSegment(ReadOnlySpan<char> segment)
    {
        if (HasUnpairedSurrogate(segment))
        {
            return PathCheck.InvalidChar;
        }

        if (segment.SequenceEqual(".."))
        {
            return PathCheck.ParentEscape;
        }

        // "." 段在 Windows 上等价于"当前目录"，统一按尾随点拒绝（文档要求 a/./b 不通过）。
        if (segment.SequenceEqual("."))
        {
            return PathCheck.TrailingDotOrSpace;
        }

        foreach (var c in segment)
        {
            if (c == '\0' || char.IsControl(c))
            {
                return PathCheck.NulOrControl;
            }

            if (c == ':')
            {
                return PathCheck.Ads;
            }

            if (c is '<' or '>' or '"' or '|' or '?' or '*')
            {
                return PathCheck.InvalidChar;
            }
        }

        if (segment[^1] is '.' or ' ')
        {
            return PathCheck.TrailingDotOrSpace;
        }

        if (segment.Length > MaxSegmentChars)
        {
            return PathCheck.SegmentTooLong;
        }

        return IsReservedName(segment) ? PathCheck.ReservedName : PathCheck.Ok;
    }

    /// <summary>孤立的代理项（拆半的 emoji 等）无法编码成 UTF-8；成对代理项合法。</summary>
    private static bool HasUnpairedSurrogate(ReadOnlySpan<char> text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++; // 跳过配对的低位代理
                continue;
            }

            if (char.IsSurrogate(c))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> TrimEndSeparators(ReadOnlySpan<char> path)
    {
        var end = path.Length;
        while (end > 0 && path[end - 1] is '/' or '\\')
        {
            end--;
        }

        return path[..end];
    }
}
