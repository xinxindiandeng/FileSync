using System.Globalization;

namespace FileSync.Core;

/// <summary>
/// 冲突文件名解析结果。<see cref="LoserUtcTicks"/> 精度为<b>秒</b>（格式冻结，不含亚秒），
/// 用于识别与展示，不用于还原精确 mtime。
/// </summary>
public readonly record struct ConflictNameParts(
    string Stem,
    long LoserUtcTicks,
    ulong LoserDevice,
    string Extension)
{
    /// <summary>用户手动改回原名后应还原出的原始文件名。</summary>
    public string OriginalName => Stem + Extension;
}

/// <summary>
/// 冲突文件名：<c>&lt;stem&gt;.sync-conflict-&lt;yyyyMMdd-HHmmssZ&gt;-&lt;deviceShort:x16&gt;&lt;ext&gt;</c>。
/// 格式属协议格式常量（PR4-03 ①）：改格式 = 旧冲突副本无法识别。
/// </summary>
public static class ConflictNaming
{
    private const string Marker = ".sync-conflict-";

    /// <summary>文件名总长上限，留出 \\?\ 与目录余量。</summary>
    private const int MaxTotalChars = 200;

    /// <summary>
    /// 由败方的 mtime（UTC）与设备短 ID 派生冲突名。
    /// 时间必须来自败方 mtime，不能是"检测冲突的此刻"，否则两端会生成两个不同名的副本（P0-4）。
    /// </summary>
    public static string Build(ReadOnlySpan<char> originalName, long loserMtimeUtcTicks, ulong loserDevice)
    {
        SplitExtension(originalName, out var stem, out var extension);

        // 秒级 UTC 时间戳 + 定长小写 16 进制设备短 ID。
        var utc = new DateTime(loserMtimeUtcTicks, DateTimeKind.Utc);
        var suffix = $"{Marker}{utc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}Z-{loserDevice:x16}";

        // 优先保留扩展名，主名截断到仍能塞进 200 字符。
        var available = Math.Max(MaxTotalChars - suffix.Length, 0);
        var extensionChars = Math.Min(extension.Length, available);
        var stemChars = Math.Min(stem.Length, available - extensionChars);

        // 截断点落在代理对中间会制造非法 UTF-16；退一格，宁可短一个字符。
        if (stemChars > 0 && char.IsHighSurrogate(stem[stemChars - 1]))
        {
            stemChars--;
        }

        return string.Concat(stem[..stemChars], suffix, extension[..extensionChars]);
    }

    /// <summary>
    /// 识别冲突文件名（用于用户手动改回原名后的还原）。非冲突名一律返回 false，不抛异常。
    /// 用最后一个标记：主名本身包含 <c>.sync-conflict-</c> 时也能正确解析。
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> name, out ConflictNameParts parts)
    {
        parts = default;

        var marker = name.LastIndexOf(Marker);
        if (marker <= 0)
        {
            return false; // 没有主名，或根本不是冲突名
        }

        var rest = name[(marker + Marker.Length)..];

        // 15 位时间 + 'Z' + '-' + 16 位设备 = 至少 33 字符。
        if (rest.Length < 33 || rest[15] != 'Z' || rest[16] != '-')
        {
            return false;
        }

        if (!DateTime.TryParseExact(
                rest[..15],
                "yyyyMMdd-HHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var utc))
        {
            return false;
        }

        if (!TryParseHex16(rest.Slice(17, 16), out var device))
        {
            return false;
        }

        var extension = rest[33..];
        if (extension.Length > 0 && extension[0] != '.')
        {
            return false;
        }

        parts = new ConflictNameParts(name[..marker].ToString(), utc.Ticks, device, extension.ToString());
        return true;
    }

    /// <summary>拆出主名与扩展名；点开头的文件（如 .gitignore）整体算主名。</summary>
    private static void SplitExtension(
        ReadOnlySpan<char> name,
        out ReadOnlySpan<char> stem,
        out ReadOnlySpan<char> extension)
    {
        var dot = name.LastIndexOf('.');
        if (dot > 0)
        {
            stem = name[..dot];
            extension = name[dot..];
            return;
        }

        stem = name;
        extension = default;
    }

    /// <summary>严格 16 位小写十六进制；大写、字母 G 之后的字符、长度不符都返回 false。</summary>
    private static bool TryParseHex16(ReadOnlySpan<char> text, out ulong value)
    {
        value = 0;
        if (text.Length != 16)
        {
            return false;
        }

        foreach (var c in text)
        {
            int digit;
            if (c is >= '0' and <= '9')
            {
                digit = c - '0';
            }
            else if (c is >= 'a' and <= 'f')
            {
                digit = c - 'a' + 10;
            }
            else
            {
                return false;
            }

            value = (value << 4) | (uint)digit;
        }

        return true;
    }
}
