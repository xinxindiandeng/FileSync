using FileSync.Storage;

namespace FileSync.Host;

/// <summary>
/// 版本策略名（配置里的字符串）→ 存储层版本策略。
/// ConfigLoader 已经校验并规范化过取值，这里只做一一映射。
/// </summary>
internal static class VersioningPolicy
{
    public static VersionStrategy Resolve(VersioningSection section) => section.Policy switch
    {
        "off" => VersionStrategy.Off,
        "simple" => new VersionStrategy(VersionStrategyKind.Simple, section.Keep > 0 ? section.Keep : 5),
        "keepAll" => new VersionStrategy(VersionStrategyKind.KeepAll),
        "trashcan" => new VersionStrategy(VersionStrategyKind.Trashcan),
        _ => VersionStrategy.Staggered,
    };
}

/// <summary>
/// 守护进程的周期维护：版本库修剪、已解决失败记录清扫、遗留 <c>.part</c> 回收。
/// 三件事原来各有实现（<see cref="Versioner.PruneAsync"/>、<see cref="FailureStore.SweepAsync"/>、
/// <see cref="AtomicWriter.SweepOrphans"/>），但生产代码没有调用点 —— 版本库与失败表只增不减。
/// 这里给出唯一入口：启动先做一轮，之后每小时一次。
/// </summary>
internal static class DaemonMaintenance
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>失败记录的保留期：这么久没再失败过的行由清扫删除（不论状态）。</summary>
    public static readonly TimeSpan FailureRetention = TimeSpan.FromDays(7);

    /// <summary>
    /// 每个同步根最多留多少条失败记录（超出删最旧的）。
    /// 时间规则管不住"失败的文件从不重复"这一类增长，条数上限是它的兜底；
    /// 1000 条远大于真实"还在坏"的文件数，命中也说明表里绝大部分是历史噪音。
    /// </summary>
    public const int FailureMaxPerFolder = 1000;

    public readonly record struct Report(int VersionsPruned, int FailuresSwept, int OrphansRemoved)
    {
        public int Total => VersionsPruned + FailuresSwept + OrphansRemoved;
    }

    /// <summary>
    /// 跑一轮维护。只处理配置里存在且磁盘上还在的同步根；单个根目录的清理失败由调用方兜住，
    /// 不让维护失败拖垮后台主循环。
    /// </summary>
    public static async ValueTask<Report> RunAsync(
        AppConfig config,
        FailureStore failures,
        IReadOnlySet<long> liveEntryIds,
        TimeProvider? clock,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(failures);
        ArgumentNullException.ThrowIfNull(liveEntryIds);

        var strategy = VersioningPolicy.Resolve(config.Versioning);
        var pruned = 0;
        var orphans = 0;

        foreach (var folder in config.Folders)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(folder.Path) || !Directory.Exists(folder.Path))
            {
                continue;
            }

            orphans += AtomicWriter.SweepOrphans(folder.Path, liveEntryIds);
            pruned += await new Versioner(folder.Path, clock)
                .PruneAsync(folder.Id, strategy, ct)
                .ConfigureAwait(false);
        }

        var swept = await failures
            .SweepAsync(FailureRetention, FailureMaxPerFolder, ct)
            .ConfigureAwait(false);
        return new Report(pruned, swept, orphans);
    }
}
