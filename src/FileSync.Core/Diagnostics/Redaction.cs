using System.Security.Cryptography;
using System.Text;

namespace FileSync.Core.Diagnostics;

/// <summary>
/// 脱敏。**不是可选装饰**：诊断包要能直接贴进工单，而工单会被贴到公开的 issue 里。
/// 一旦可能含业务数据，用户就不敢发，于是永远拿不到有效反馈。
///
/// <para>
/// 两条规则，分别对付两类泄露：
/// </para>
/// <list type="number">
/// <item><b>绝对路径</b> → 已知前缀替换成记号（<c>&lt;folder:live&gt;</c>、<c>&lt;appdata&gt;</c>），
/// 剩下的尾巴再换成 <c>#指纹</c>。用户名、盘符、目录结构都在这些前缀里。</item>
/// <item><b>文件名</b> → 只留 <c>SHA-256 前 8 位</c>。同一个文件在两条日志里仍然对得上，
/// 但"工资表-2026.xlsx"这个字符串不会离开本机。</item>
/// </list>
///
/// <para>
/// <b>为什么必须归一化分隔符</b>：实测踩过一次 —— 日志里是 <c>G:/repo\out\tree\x.txt</c>
/// （一半正斜杠一半反斜杠，Windows 上完全合法），而配置里的根是 <c>G:/repo/out/tree</c>。
/// 直接做前缀替换**一个字符都换不掉**，包里就把真实路径和真实文件名一起带出去了。
/// 所以先把两侧的分隔符都归一成 <c>/</c> 再比。代价是日志尾里的 <c>\</c> 会显示成 <c>/</c> ——
/// 打包给人看的东西，可移植比保真更重要。
/// </para>
/// </summary>
public static class Redaction
{
    /// <summary>被替换掉的值的统一记号。</summary>
    public const string Mask = "<redacted>";

    /// <summary>路径尾巴的指纹前缀。带 <c>#</c> 是为了让"这里被换过"一眼可见。</summary>
    public const char FingerprintMark = '#';

    /// <summary>相对路径的稳定指纹：大写十六进制前 8 位。</summary>
    public static string HashPath(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var bytes = Encoding.UTF8.GetBytes(relativePath.Replace('\\', '/'));
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash)[..8];
    }

    /// <summary>
    /// 把一行文本里的绝对路径抹掉。三步，顺序不能换：
    /// <list type="number">
    /// <item>引号里的绝对路径整段换指纹 —— 这是唯一可能含空格的形态，
    /// 先做它，否则后面按空格切分会切歪（文本渲染器会给含空格的值加引号，见 ConsoleLogger）。</item>
    /// <item>已知前缀换成记号（长度降序，避免短前缀先切掉长前缀）。</item>
    /// <item>没被已知前缀覆盖的盘符/UNC 路径，按"到空白为止"换指纹。</item>
    /// </list>
    /// </summary>
    public static string RedactPaths(string line, IReadOnlyList<(string Prefix, string Token)> roots)
    {
        ArgumentNullException.ThrowIfNull(line);

        var result = Normalize(line);
        result = RedactQuotedPaths(result);
        result = RedactKnownPrefixes(result, roots);
        return RedactBarePaths(result);
    }

    /// <summary>
    /// 用户给目录/文件夹起的名字（label）也算用户数据：它能反推出业务内容
    /// （"客户合同-2026"）。诊断包里只留 id 与指纹。
    /// </summary>
    public static string NameFingerprint(string name) => HashPath(name);

    private static string Normalize(string s) => s.Replace('\\', '/');

    private static string RedactKnownPrefixes(string line, IReadOnlyList<(string Prefix, string Token)> roots)
    {
        var result = line;
        foreach (var (prefix, token) in Order(roots))
        {
            if (prefix.Length == 0)
            {
                continue;
            }

            var normalized = Normalize(prefix);
            if (!result.Contains(normalized, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result = result.Replace(normalized, token, StringComparison.OrdinalIgnoreCase);

            // 记号后面的尾巴（"/tree/工资表.txt"）仍然是真实路径：换成指纹。
            result = HashAfterTokens(result, token);
        }

        return result;
    }

    /// <summary>把 <c>&lt;folder:x&gt;</c> 之后到空白（或引号/右括号）为止的那段换成 <c>#指纹</c>。</summary>
    private static string HashAfterTokens(string line, string token)
    {
        var sb = new StringBuilder(line.Length);
        var i = 0;
        while (i < line.Length)
        {
            var at = line.IndexOf(token, i, StringComparison.Ordinal);
            if (at < 0)
            {
                sb.Append(line, i, line.Length - i);
                break;
            }

            sb.Append(line, i, at - i);
            sb.Append(token);

            var start = at + token.Length;
            var end = start;
            while (end < line.Length && !IsBoundary(line[end]))
            {
                end++;
            }

            if (end > start)
            {
                sb.Append(FingerprintMark).Append(HashPath(line[start..end]));
            }

            i = end;
        }

        return sb.ToString();
    }

    private static string RedactQuotedPaths(string line)
    {
        var sb = new StringBuilder(line.Length);
        var i = 0;
        while (i < line.Length)
        {
            if (line[i] != '"')
            {
                sb.Append(line[i++]);
                continue;
            }

            var close = line.IndexOf('"', i + 1);
            if (close < 0)
            {
                sb.Append(line, i, line.Length - i);
                break;
            }

            var inner = line[(i + 1)..close];
            if (LooksAbsolute(inner))
            {
                sb.Append('"').Append(FingerprintMark).Append(HashPath(inner)).Append('"');
            }
            else
            {
                sb.Append('"').Append(inner).Append('"');
            }

            i = close + 1;
        }

        return sb.ToString();
    }

    private static string RedactBarePaths(string line)
    {
        var sb = new StringBuilder(line.Length);
        var i = 0;
        while (i < line.Length)
        {
            if (i + 1 < line.Length && IsDriveStart(line, i))
            {
                var end = i;
                while (end < line.Length && !IsBoundary(line[end]))
                {
                    end++;
                }

                sb.Append(FingerprintMark).Append(HashPath(line[i..end]));
                i = end;
                continue;
            }

            if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '/')
            {
                var end = i;
                while (end < line.Length && !IsBoundary(line[end]))
                {
                    end++;
                }

                sb.Append(FingerprintMark).Append(HashPath(line[i..end]));
                i = end;
                continue;
            }

            sb.Append(line[i++]);
        }

        return sb.ToString();
    }

    private static bool IsDriveStart(string s, int i) =>
        i + 2 < s.Length && char.IsAsciiLetter(s[i]) && s[i + 1] == ':' && s[i + 2] == '/';

    private static bool LooksAbsolute(string s) =>
        (s.Length >= 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && (s[2] == '/' || s[2] == '\\'))
        || s.StartsWith("\\\\", StringComparison.Ordinal)
        || s.StartsWith("//", StringComparison.Ordinal);

    /// <summary>路径的结束边界：空白、引号、括号、逗号。都出现在真实日志的字段分隔位置。</summary>
    private static bool IsBoundary(char c) =>
        char.IsWhiteSpace(c) || c is '"' or '\'' or ')' or ']' or '}' or ',' or ';';

    private static IEnumerable<(string Prefix, string Token)> Order(
        IReadOnlyList<(string Prefix, string Token)> roots)
    {
        // 长度降序；不修改调用方的列表。
        var copy = new List<(string Prefix, string Token)>(roots);
        copy.Sort(static (a, b) => b.Prefix.Length.CompareTo(a.Prefix.Length));
        return copy;
    }
}
