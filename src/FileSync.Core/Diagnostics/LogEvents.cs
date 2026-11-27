namespace FileSync.Core.Diagnostics;

/// <summary>
/// 运行期事件清单。
///
/// **这份清单只有 15 条，是刻意的。** 第一版列了 29 条"看起来该有"的事件，
/// 结果 14 条从没被写过 —— 而那比没有更坏：排障时按它去搜，什么也搜不到，
/// 于是下一步就会怀疑"日志是不是没开"。
///
/// `tools/check-observability.sh` 有一条反向断言：**每个声明的事件必须被 src 引用至少一次**。
/// 加事件时先写调用点，再加常量；写不出来就说明这个事件不该存在。
///
/// 分段：1xxx 存储 / 2xxx 传输 / 3xxx 扫描与索引 / 4xxx 守护循环 / 5xxx 冲突 / 6xxx IPC / 9xxx CLI。
/// 数值是排障契约，发布后不改。
/// </summary>
public static class LogEvents
{
    // ── 1xxx 存储 ─────────────────────────────────────────────────────────
    public static readonly EventId JournalDeadletter = new(1101, "storage.journal.deadletter");
    public static readonly EventId FailureUnreadable = new(1103, "storage.failure.unreadable");
    public static readonly EventId IndexRecovered = new(1104, "storage.index.recovered");

    // ── 2xxx 传输 ─────────────────────────────────────────────────────────
    public static readonly EventId BlockUnavailable = new(2101, "transfer.block.unavailable");
    public static readonly EventId BlockLocked = new(2102, "transfer.block.locked");
    public static readonly EventId FrameBadChecksum = new(2103, "transfer.frame.badchecksum");
    public static readonly EventId FrameHandlerFailed = new(2108, "transfer.frame.handlerfailed");
    public static readonly EventId ServeStats = new(2106, "transfer.serve.stats");
    public static readonly EventId TransferBlockMismatch = new(2107, "transfer.block.hashmismatch");
    public static readonly EventId BlockFrameInvalid = new(2110, "transfer.block.invalid");

    /// <summary>共享授权被拒。安全事件必须可回溯：只在对端看到"拒绝"是不够的，本机也要留下证词。</summary>
    public static readonly EventId ShareDenied = new(2109, "transfer.serve.denied");

    // ── 3xxx 扫描与索引 ───────────────────────────────────────────────────
    public static readonly EventId SnapshotUnstable = new(3103, "index.snapshot.unstable");

    // ── 4xxx 守护循环 ─────────────────────────────────────────────────────
    public static readonly EventId LoopRestarting = new(4104, "daemon.loop.restarting");
    public static readonly EventId FolderMissing = new(4106, "daemon.folder.missing");

    // ── 6xxx IPC ──────────────────────────────────────────────────────────
    /// <summary>
    /// 崩溃探针启动。**不是测试噪声**：看到这一条，说明"崩溃前的日志已经落盘"，
    /// 于是崩溃包里读不到日志尾就只能是读取侧的问题，不用再猜。
    /// 它在排查里还有个用处 —— 认得出"这次崩溃是人为触发的"。
    /// </summary>
    public static readonly EventId CrashProbeStart = new(9101, "cli.crash.probe");

    public static readonly EventId IpcClientGone = new(6101, "ipc.client.gone");
    public static readonly EventId IpcAcceptFailed = new(6103, "ipc.accept.failed");
    public static readonly EventId IpcSessionFailed = new(6104, "ipc.session.failed");
}
