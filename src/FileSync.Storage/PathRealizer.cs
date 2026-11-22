using System.ComponentModel;
using System.Runtime.InteropServices;
using FileSync.Core;
using Microsoft.Win32.SafeHandles;

namespace FileSync.Storage;

/// <summary>路径在"句柄层"被判定为不安全（不是"文件不存在"，而是"不能写"）。</summary>
public sealed class PathSecurityException(string message) : Exception(message);

/// <summary>
/// 路径实现化（STOR-M07，评审 P0-2 的落点）：把 <see cref="PathGuard"/> 的"字符串上合法"
/// 升级成"句柄上真实"。两者缺一不可：
/// <list type="number">
/// <item>字符串层挡 <c>..</c>、保留名、ADS、超长、拆半代理对；</item>
/// <item>句柄层挡 junction / 8.3 短名 / 大小写 / 符号链接造成的"看着在根内、其实在根外"。</item>
/// </list>
/// 只做第 1 步的实现在没有 junction 的测试里同样是绿的 —— 所以这一层的自检必须真的建 junction。
///
/// 放宽的边界：卷没有盘符时 <c>GetFinalPathNameByHandleW</c> 返回 <c>\\?\Volume{...}\</c>，
/// 此时 <see cref="EnsureUnderRoot"/> 会保守地判 false（拒绝写入），这是有意的安全侧失败。
/// </summary>
public static partial class PathRealizer
{
    /// <summary>FILE_NAME_NORMALIZED：返回规范化后的最终路径（解析 junction / 短名 / 大小写）。</summary>
    private const uint FileNameNormalized = 0x0;

    /// <summary>
    /// 解析句柄背后的最终路径，并去掉 <c>\\?\</c> / <c>\\?\UNC\</c> 前缀，让结果能直接和配置里的根比较。
    /// 失败（句柄无效、卷被卸载）→ <see cref="PathSecurityException"/>，不允许"猜一个路径"继续写。
    /// </summary>
    public static unsafe string GetFinalPath(SafeFileHandle h)
    {
        ArgumentNullException.ThrowIfNull(h);

        Span<char> buffer = stackalloc char[512];
        while (true)
        {
            uint length;
            fixed (char* p = buffer)
            {
                length = GetFinalPathNameByHandleW(h, p, (uint)buffer.Length, FileNameNormalized);
            }

            if (length == 0)
            {
                throw new PathSecurityException(
                    $"GetFinalPathNameByHandleW 失败：{new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
            }

            // 成功时返回值不含结尾 NUL；缓冲区不够时返回所需长度（含 NUL）。
            if (length < (uint)buffer.Length)
            {
                return StripExtendedPrefix(buffer[..(int)length].ToString());
            }

            if (length > 32768)
            {
                // Windows 的路径上限；超过说明句柄指向了不该有的东西，拒绝继续。
                throw new PathSecurityException($"最终路径超过上限：{length} 字符");
            }

            buffer = new char[length];
        }
    }

    /// <summary>
    /// 最终路径是否仍在根内。复用 <see cref="PathGuard.IsWithinRoot"/>（大小写不敏感、拒绝前缀相似），
    /// 不在这里重复写一遍比较逻辑。
    /// </summary>
    public static bool EnsureUnderRoot(string rootFull, string finalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootFull);
        ArgumentException.ThrowIfNullOrWhiteSpace(finalPath);
        return PathGuard.IsWithinRoot(rootFull, finalPath);
    }

    /// <summary>
    /// 从根开始逐段检查 <c>FILE_ATTRIBUTE_REPARSE_POINT</c>（junction / 符号链接 / OneDrive 占位符）。
    /// 命中 → <paramref name="offending"/> 是第一个可疑的绝对路径，返回 true。
    /// 路径本身不合法、或某段属性读不到 → 同样返回 true：无法证明安全就不写。
    /// 某段尚不存在 → 返回 false（还不存在的目录不可能是重解析点）。
    /// </summary>
    public static bool HasReparsePointInChain(string rootFull, ReadOnlySpan<char> relPath, out string offending)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootFull);
        offending = string.Empty;

        if (PathGuard.Check(relPath) != PathCheck.Ok)
        {
            offending = relPath.ToString();
            return true;
        }

        var current = Path.GetFullPath(rootFull);
        var remaining = relPath;

        while (!remaining.IsEmpty)
        {
            var skip = 0;
            while (skip < remaining.Length && remaining[skip] is '/' or '\\')
            {
                skip++;
            }

            remaining = remaining[skip..];
            if (remaining.IsEmpty)
            {
                break;
            }

            var end = remaining.IndexOfAny('/', '\\');
            var segment = end < 0 ? remaining : remaining[..end];
            current = Path.Join(current, segment);
            remaining = end < 0 ? default : remaining[end..];

            FileAttributes attributes;
            try
            {
                // GetFileAttributesW 返回链接自身属性，不会跟随重解析点 —— 正是这里需要的。
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                offending = current;
                return true;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                offending = current;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <c>\\?\UNC\srv\share</c> → <c>\\srv\share</c>；<c>\\?\C:\x</c> → <c>C:\x</c>。
    /// 其它形态原样返回（含 <c>\??\</c> 设备路径）。
    /// </summary>
    private static string StripExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
        {
            return @"\\" + path[8..];
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return path[4..];
        }

        return path;
    }

    /// <summary>
    /// AOT 安全的 P/Invoke。用 <c>char*</c> 而不是 <see cref="Span{T}"/>：
    /// 后者默认需要关闭运行时封送（SYSLIB1051），指针版没有这个前置条件。
    /// </summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        char* lpszFilePath,
        uint cchFilePath,
        uint dwFlags);
}
