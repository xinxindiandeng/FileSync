using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FileSync.Scanner;

/// <summary>
/// 全量遍历的一条结果（SCAN-M01）。<see cref="FileId"/> 是 volume 内的 64 位文件索引，
/// 用于把"删除 + 新建"识别成"重命名"；拿不到时是 0（不解锁能力，只降级）。
/// </summary>
public readonly record struct RawEntry(
    string RelativePath,
    long Size,
    long MtimeUtcTicks,
    ulong FileId,
    ulong ParentFileId,
    bool IsDirectory,
    bool IsReparsePoint);

/// <summary>扫描选项。文档未给字段，这里只放真正影响遍历的两个。</summary>
public sealed record ScanOptions
{
    public static ScanOptions Default { get; } = new();

    /// <summary>
    /// 是否进入 junction / symlink。默认 false：跟随会拉进同步根之外的内容，还可能成环。
    /// 重解析点本身仍会作为条目产出（带 <see cref="RawEntry.IsReparsePoint"/>），只是不递归。
    /// </summary>
    public bool FollowReparsePoints { get; init; }

    /// <summary>
    /// 同步元数据目录名，不索引也不进入（否则索引文件会被当成用户数据同步出去）。
    /// 判据是<b>前缀</b>而不是等值比较：版本库是 <c>.fsync-versions</c>、垃圾桶是 <c>.fsync-trash</c>，
    /// 只认 <c>.fsync</c> 会让"第一次备份版本"变成"把版本库同步给所有设备"。
    /// </summary>
    public string SyncDirName { get; init; } = ".fsync";

    /// <summary>
    /// 本程序的内部目录？<c>.fsync</c> 本身，或任何 <c>.fsync-*</c>（<c>.fsync-versions</c> /
    /// <c>.fsync-trash</c> / 将来新增的）。
    ///
    /// 为什么用前缀而不是白名单：新增一个内部目录时最容易忘的就是"把它加进忽略列表"，
    /// 而忘了的后果不是多扫几个文件，而是**把内部数据当业务内容同步出去**。
    /// 反过来 <c>.fsync2</c> 不算内部 —— 前缀必须停在分隔符上，否则用户的目录会被静默吞掉。
    /// </summary>
    public static bool IsInternalDirectory(ReadOnlySpan<char> name)
    {
        const string Prefix = ".fsync";
        if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.Length == Prefix.Length || name[Prefix.Length] == '-';
    }

    /// <summary>
    /// 相对路径里<b>任何一段</b>是内部目录？供 FSW 用（它拿到的已经是相对路径）。
    /// 必须逐段看而不是只看首段：全量扫描在任意深度都跳过内部目录，FSW 若只跳过根层的，
    /// 就会出现"手动扫不到、但 FSW 报了事件"的分叉 —— 同一个文件在两条路径上两种结论。
    /// </summary>
    public static bool IsInternalPath(ReadOnlySpan<char> relative)
    {
        while (!relative.IsEmpty)
        {
            var slash = relative.IndexOf('/');
            var segment = slash < 0 ? relative : relative[..slash];
            if (IsInternalDirectory(segment))
            {
                return true;
            }

            if (slash < 0)
            {
                break;
            }

            relative = relative[(slash + 1)..];
        }

        return false;
    }
}

/// <summary>扫描结果。<see cref="SkippedDirectories"/> 是"没权限/中途失败"的目录数，不是条目数。</summary>
public readonly record struct ScanSummary(long Files, long Directories, int SkippedDirectories);

/// <summary>
/// 扫描结果的落库接口（由 Host 接到 <c>EntryBatchWriter</c>）。
/// 刻意不带 seq：seq 是索引层的事，扫描器不该知道（见 EntryBatchWriter 注释）。
/// </summary>
public interface IEntrySink
{
    ValueTask AddAsync(RawEntry entry, CancellationToken ct);

    ValueTask FlushAsync(CancellationToken ct);
}

/// <summary>
/// 全量遍历（SCAN-M01）。用 <c>DirectoryInfo.EnumerateFileSystemInfos</c> 流式产出，
/// 不整棵树进内存；单目录无权限只计数并继续，不中断整个扫描。
///
/// 已知上限（ponytail）：取 FileId 需要为每个条目开一次句柄，1M 文件会多 1M 次 open。
/// M6 换 <c>NtQueryDirectoryFile</c> 批量读时接口形状不变（文档已备注）。
/// </summary>
public sealed partial class FullScanner
{
    /// <summary>每 5000 条让 sink 提交一次（文档 SCAN-M01 约束）。</summary>
    private const int FlushEvery = 5000;

    private static readonly EnumerationOptions EnumOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// 流式枚举。根不存在抛 <see cref="DirectoryNotFoundException"/>（配置错误，不是"跳过"）；
    /// 子目录失败只计数。
    /// </summary>
    public async IAsyncEnumerable<RawEntry> EnumerateAsync(
        string root,
        ScanOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(options);

        var rootFull = Path.GetFullPath(root);
        if (!Directory.Exists(rootFull))
        {
            throw new DirectoryNotFoundException(rootFull);
        }

        var stats = new ScanStats();
        await foreach (var entry in WalkAsync(rootFull, options, stats, ct).ConfigureAwait(false))
        {
            yield return entry;
        }
    }

    /// <summary>遍历并写入 sink；末尾一定 Flush 一次（不足 5000 条时也要落盘）。</summary>
    public async ValueTask<ScanSummary> ScanAsync(string root, IEntrySink sink, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(sink);

        var rootFull = Path.GetFullPath(root);
        if (!Directory.Exists(rootFull))
        {
            throw new DirectoryNotFoundException(rootFull);
        }

        var stats = new ScanStats();
        long files = 0;
        long directories = 0;
        var buffered = 0;

        await foreach (var entry in WalkAsync(rootFull, ScanOptions.Default, stats, ct))
        {
            await sink.AddAsync(entry, ct).ConfigureAwait(false);
            if (entry.IsDirectory)
            {
                directories++;
            }
            else
            {
                files++;
            }

            if (++buffered >= FlushEvery)
            {
                await sink.FlushAsync(ct).ConfigureAwait(false);
                buffered = 0;
            }
        }

        await sink.FlushAsync(ct).ConfigureAwait(false);
        return new ScanSummary(files, directories, stats.Skipped);
    }

    /// <summary>进度条分母。失败返回 -1（文档语义），不抛。</summary>
    public ValueTask<long> EstimateCountAsync(string root, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return ValueTask.FromResult(-1L);
        }

        try
        {
            long count = 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
            };

            foreach (var _ in new DirectoryInfo(root).EnumerateFileSystemInfos("*", options))
            {
                ct.ThrowIfCancellationRequested();
                count++;
            }

            return ValueTask.FromResult(count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ValueTask.FromResult(-1L);
        }
    }

    private async IAsyncEnumerable<RawEntry> WalkAsync(
        string root,
        ScanOptions options,
        ScanStats stats,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var stack = new Stack<DirNode>();
        stack.Push(new DirNode(root, string.Empty, TryGetFileId(root)));

        while (stack.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();

            IEnumerator<FileSystemInfo> enumerator;
            try
            {
                enumerator = new DirectoryInfo(dir.FullPath).EnumerateFileSystemInfos("*", EnumOptions)
                    .GetEnumerator();
            }
            catch (Exception ex) when (IsSkippable(ex))
            {
                stats.Skipped++;
                continue;
            }

            using (enumerator)
            {
                while (true)
                {
                    FileSystemInfo child;
                    try
                    {
                        if (!enumerator.MoveNext())
                        {
                            break;
                        }

                        child = enumerator.Current;
                    }
                    catch (Exception ex) when (IsSkippable(ex))
                    {
                        stats.Skipped++;
                        break;
                    }

                    var attributes = child.Attributes;
                    var isDirectory = (attributes & FileAttributes.Directory) != 0;
                    var isReparse = (attributes & FileAttributes.ReparsePoint) != 0;

                    // 同步元数据目录（含其中的索引/版本库）永远不是用户数据。
                    if (isDirectory && ScanOptions.IsInternalDirectory(child.Name))
                    {
                        continue;
                    }

                    var relative = dir.RelativePath.Length == 0
                        ? child.Name
                        : dir.RelativePath + "/" + child.Name;
                    var fileId = TryGetFileId(child.FullName);
                    var size = isDirectory ? 0 : ((FileInfo)child).Length;

                    if (isDirectory && (options.FollowReparsePoints || !isReparse))
                    {
                        stack.Push(new DirNode(child.FullName, relative, fileId));
                    }

                    yield return new RawEntry(
                        relative,
                        size,
                        child.LastWriteTimeUtc.Ticks,
                        fileId,
                        dir.FileId,
                        isDirectory,
                        isReparse);
                }
            }
        }
    }

    private static bool IsSkippable(Exception ex) =>
        ex is UnauthorizedAccessException or IOException;

    /// <summary>FILE_FLAG_BACKUP_SEMANTICS：没有它 CreateFile 打不开目录。BCL 的枚举没暴露这个值。</summary>
    private const FileOptions BackupSemantics = (FileOptions)0x02000000;

    /// <summary>
    /// 句柄取 64 位文件索引。<c>BackupSemantics</c> 让目录也能打开；
    /// 失败返回 0（不抛）——一个文件拿不到 ID 不该让整次扫描停下。
    /// </summary>
    private static ulong TryGetFileId(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        try
        {
            using var handle = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                BackupSemantics);

            if (!GetFileInformationByHandle(handle, out var info))
            {
                return 0;
            }

            return ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return 0;
        }
    }

    private sealed class ScanStats
    {
        public int Skipped;
    }

    private readonly record struct DirNode(string FullPath, string RelativePath, ulong FileId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
