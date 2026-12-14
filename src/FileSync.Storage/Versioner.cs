using System.Globalization;
using FileSync.Core;

namespace FileSync.Storage;

/// <summary>版本库策略。默认 <see cref="VersionStrategyKind.Staggered"/>（架构 §6.7）。</summary>
public enum VersionStrategyKind
{
    /// <summary>关闭：不备份，<see cref="Versioner.SnapshotAsync"/> 返回 <c>null</c>。</summary>
    Off,

    /// <summary>只保留最近 N 个版本。</summary>
    Simple,

    /// <summary>1h×24 + 1d×30 + 1w×12 的阶梯保留。</summary>
    Staggered,

    /// <summary>只保留删除项的版本（删除流程由引擎负责，本模块不额外修剪）。</summary>
    Trashcan,

    /// <summary>照常快照，但永不修剪（<c>versioning.policy = keepAll</c>）。</summary>
    KeepAll,
}

/// <summary>
/// 版本库策略参数。<paramref name="KeepRecent"/> 只对 <see cref="VersionStrategyKind.Simple"/> 有意义，
/// 负数按 0 处理（删光历史，但不是非法输入）。
/// </summary>
public readonly record struct VersionStrategy(VersionStrategyKind Kind, int KeepRecent = 5)
{
    /// <summary>未启用（正常状态，不是失败）。</summary>
    public static VersionStrategy Off => new(VersionStrategyKind.Off);

    /// <summary>文档默认策略。</summary>
    public static VersionStrategy Staggered => new(VersionStrategyKind.Staggered);
}

/// <summary>
/// 快照请求。<paramref name="Timestamp"/> 为 <c>null</c> 时用注入时钟当前时间；
/// 测试传固定值即可复现文件名。时间必须来自"被覆盖的旧内容"，所以调用方要在覆盖<b>之前</b>发请求。
/// </summary>
public readonly record struct VersionRequest(
    string FolderId,
    string RelativePath,
    ulong DeviceShort,
    VersionStrategy Strategy,
    DateTimeOffset? Timestamp = null);

/// <summary>版本库里的一个历史副本（<c>fsync versions list</c> 的展示单位）。</summary>
public readonly record struct VersionEntry(
    string FileName,
    string FullPath,
    long Size,
    DateTimeOffset CreatedUtc,
    ulong DeviceShort);

/// <summary>
/// 版本库：把被覆盖/被删除的旧内容备份到 <c>.fsync-versions/&lt;folderId&gt;/&lt;相对路径&gt;/</c>，
/// 不污染业务目录（架构 §6.8）。
///
/// 目录布局（相对路径整体当目录名，同名文件的所有版本聚在一起，List/Prune 都只用一个目录）：
/// <code>
/// .fsync-versions/f1/docs/report.xlsx/20261122-031502Z-000000007f3a1c02.xlsx
/// </code>
/// 文件名格式冻结：<c>yyyyMMdd-HHmmssZ-&lt;device:x16&gt;[-N]&lt;ext&gt;</c>，
/// <c>-N</c> 只在同一秒发生多次快照时出现，保证不覆盖先到的副本。
///
/// 侧写不做 fsync：历史副本是"尽力保留"，失败不阻塞主流程；主文件的正确性由 AtomicWriter 保证。
/// </summary>
public sealed class Versioner
{
    /// <summary>版本库目录名（相对 folder 根）。</summary>
    public const string DirectoryName = ".fsync-versions";

    /// <summary>staggered 的三段保留窗口。</summary>
    private const int HourlySlots = 24;
    private const int DailySlots = 30;
    private const int WeeklySlots = 12;

    private readonly string _root;
    private readonly TimeProvider _clock;

    /// <param name="folderRoot">同步文件夹根；版本库建在它下面的 <see cref="DirectoryName"/>。</param>
    /// <param name="clock">注入时钟，修剪窗口与默认时间戳都从它取（可测试）。</param>
    public Versioner(string folderRoot, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderRoot);
        _root = Path.GetFullPath(folderRoot);
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>版本库根目录绝对路径。</summary>
    public string VersionRoot => Path.Join(_root, DirectoryName);

    /// <summary>
    /// 备份 <paramref name="req"/> 指向的当前文件内容。调用方必须<b>先快照、后覆盖</b>，顺序不可颠倒。
    ///
    /// 返回语义（调用方不要合并处理）：
    /// <list type="bullet">
    /// <item><c>null</c> —— 策略未启用（正常），或源文件已不存在（没有可备份的内容）。</item>
    /// <item><c>""</c> —— 应备份但路径为空/不合法（bug 信号，不是正常状态）。</item>
    /// <item>其它 —— 快照文件完整路径。</item>
    /// </list>
    /// </summary>
    public ValueTask<string?> SnapshotAsync(VersionRequest req, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 关闭策略返回 null：这是"正常不备份"，与"应备份但路径为空"必须区分。
        if (req.Strategy.Kind == VersionStrategyKind.Off)
        {
            return ValueTask.FromResult<string?>(null);
        }

        // 空串 = 调用方给了坏路径（bug），不能静默当成"没东西可备份"。
        if (PathGuard.Check(req.RelativePath) != PathCheck.Ok
            || !PathGuard.IsValidSegment(req.FolderId))
        {
            return ValueTask.FromResult<string?>(string.Empty);
        }

        var source = PathGuard.Join(_root, req.RelativePath);
        if (!File.Exists(source))
        {
            return ValueTask.FromResult<string?>(null);
        }

        var directory = PathGuard.Join(PathGuard.Join(VersionRoot, req.FolderId), req.RelativePath);
        Directory.CreateDirectory(directory);

        var when = req.Timestamp ?? _clock.GetUtcNow();
        var destination = Unique(Path.Join(directory, BuildName(when, req.DeviceShort, req.RelativePath)));
        File.Copy(source, destination, overwrite: false);

        return ValueTask.FromResult<string?>(destination);
    }

    /// <summary>
    /// 按策略修剪一个 folder 的历史版本。返回实际删除数。
    /// staggered：每 1h/1d/1w 各保留最新一个，窗口外全删；simple：保留最近 N 个；
    /// trashcan：删除项由引擎清理，这里不动作；Off：不动作。
    /// 删除失败（被占用）忽略：版本库不是正确性路径，下次再清。
    /// </summary>
    public ValueTask<int> PruneAsync(string folderId, VersionStrategy strategy, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (strategy.Kind is VersionStrategyKind.Off or VersionStrategyKind.Trashcan or VersionStrategyKind.KeepAll)
        {
            return ValueTask.FromResult(0);
        }

        var folderDir = Path.Join(VersionRoot, folderId);
        if (!Directory.Exists(folderDir))
        {
            return ValueTask.FromResult(0);
        }

        var now = _clock.GetUtcNow();
        var deleted = 0;

        // 一个目录 = 一个源文件的全部版本，因此可以独立按时间窗口挑选。
        foreach (var group in Directory.EnumerateFiles(folderDir, "*", SearchOption.AllDirectories)
                     .GroupBy(static f => Path.GetDirectoryName(f)!))
        {
            var versions = new List<(string Path, DateTimeOffset When)>();
            foreach (var file in group)
            {
                if (Parse(Path.GetFileName(file)) is { } parsed)
                {
                    versions.Add((file, parsed.When));
                }
            }

            versions.Sort(static (a, b) => b.When.CompareTo(a.When));

            var keep = strategy.Kind == VersionStrategyKind.Simple
                ? Enumerable.Range(0, Math.Min(Math.Max(strategy.KeepRecent, 0), versions.Count)).ToHashSet()
                : SelectStaggered(versions, now);

            for (var i = 0; i < versions.Count; i++)
            {
                if (keep.Contains(i))
                {
                    continue;
                }

                try
                {
                    File.Delete(versions[i].Path);
                    deleted++;
                }
                catch (IOException)
                {
                    // 下次再清。
                }
                catch (UnauthorizedAccessException)
                {
                    // 同上。
                }
            }
        }

        return ValueTask.FromResult(deleted);
    }

    /// <summary>列出一个文件的全部历史版本，按时间倒序；目录不存在返回空列表。</summary>
    public ValueTask<IReadOnlyList<VersionEntry>> ListAsync(
        string folderId,
        ReadOnlySpan<char> relPath,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var rel = relPath.ToString();
        if (PathGuard.Check(rel) != PathCheck.Ok || !PathGuard.IsValidSegment(folderId))
        {
            return ValueTask.FromResult<IReadOnlyList<VersionEntry>>([]);
        }

        var directory = PathGuard.Join(PathGuard.Join(VersionRoot, folderId), rel);
        if (!Directory.Exists(directory))
        {
            return ValueTask.FromResult<IReadOnlyList<VersionEntry>>([]);
        }

        var entries = new List<VersionEntry>();
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            if (Parse(Path.GetFileName(file)) is not { } parsed)
            {
                continue; // 用户手放进去的杂物不当作版本
            }

            entries.Add(new VersionEntry(
                Path.GetFileName(file),
                file,
                new FileInfo(file).Length,
                parsed.When,
                parsed.Device));
        }

        entries.Sort(static (a, b) => b.CreatedUtc.CompareTo(a.CreatedUtc));
        return ValueTask.FromResult<IReadOnlyList<VersionEntry>>(entries);
    }

    /// <summary>阶梯保留：每个小时/天/周槽只留最新一个，槽数分别为 24/30/12。</summary>
    private static HashSet<int> SelectStaggered(List<(string Path, DateTimeOffset When)> versions, DateTimeOffset now)
    {
        var keep = new HashSet<int>();
        var hours = new HashSet<long>();
        var days = new HashSet<long>();
        var weeks = new HashSet<long>();

        for (var i = 0; i < versions.Count; i++)
        {
            // 未来时间（时钟回拨）按 0 处理，避免负数槽位把一堆版本塞进同一槽。
            var age = now - versions[i].When;
            if (age < TimeSpan.Zero)
            {
                age = TimeSpan.Zero;
            }

            bool kept;
            if (age.TotalHours < HourlySlots)
            {
                kept = hours.Add(age.Ticks / TimeSpan.TicksPerHour);
            }
            else if (age.TotalDays < DailySlots)
            {
                kept = days.Add(age.Ticks / TimeSpan.TicksPerDay);
            }
            else if (age.TotalDays < WeeklySlots * 7)
            {
                kept = weeks.Add(age.Ticks / (7 * TimeSpan.TicksPerDay));
            }
            else
            {
                kept = false;
            }

            if (kept)
            {
                keep.Add(i);
            }
        }

        return keep;
    }

    /// <summary>版本文件名：秒级 UTC + 16 位小写十六进制设备短 ID + 原扩展名。</summary>
    private static string BuildName(DateTimeOffset when, ulong device, ReadOnlySpan<char> relPath)
    {
        var name = Path.GetFileName(relPath);
        var dot = name.LastIndexOf('.');
        var extension = dot > 0 ? name[dot..].ToString() : string.Empty;
        var stamp = when.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return $"{stamp}Z-{device:x16}{extension}";
    }

    /// <summary>同秒两次快照会撞名，追加 <c>-2</c>、<c>-3</c> 直到不冲突。</summary>
    private static string Unique(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Join(directory, $"{stem}-{i}{extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>严格解析版本文件名；任何不符（含大写十六进制）都返回 null。</summary>
    private static ParsedName? Parse(ReadOnlySpan<char> fileName)
    {
        // 15 位时间 + 'Z' + '-' + 16 位设备 = 至少 33 字符，扩展名可有可无。
        if (fileName.Length < 33 || fileName[15] != 'Z' || fileName[16] != '-')
        {
            return null;
        }

        if (!DateTime.TryParseExact(
                fileName[..15],
                "yyyyMMdd-HHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var utc))
        {
            return null;
        }

        var deviceText = fileName.Slice(17, 16);
        foreach (var c in deviceText)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return null;
            }
        }

        var rest = fileName[33..];

        // 同秒重名时 Unique 会插一个 "-N"，解析时跳过它；否则这些副本会在列表里"消失"。
        if (rest.Length > 0 && rest[0] == '-')
        {
            var end = 1;
            while (end < rest.Length && char.IsAsciiDigit(rest[end]))
            {
                end++;
            }

            if (end == 1)
            {
                return null; // "-" 后面没有数字，不是本模块生成的名字
            }

            rest = rest[end..];
        }

        if (rest.Length > 0 && rest[0] != '.')
        {
            return null;
        }

        var device = ulong.Parse(deviceText, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return new ParsedName(new DateTimeOffset(utc, TimeSpan.Zero), device);
    }

    private readonly record struct ParsedName(DateTimeOffset When, ulong Device);
}
