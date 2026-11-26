using System.Text;
using FileSync.Ipc;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Diffs;
using FileSync.Ui.Core.Formatting;
using FileSync.Ui.Core.State;
using FileSync.Ui.Core.ViewModels;

// 自检入口：所有断言都在这里，失败即非零退出码。
var failures = 0;
var checks = 0;

void Check(string name, bool condition)
{
    checks++;
    if (condition)
    {
        Console.WriteLine($"  PASS  {name}");
        return;
    }

    failures++;
    Console.WriteLine($"  FAIL  {name}");
}

Console.WriteLine("== 格式化 ==");
Check("Bytes(0) = 0 B", Formatters.Bytes(0) == "0 B");
Check("Bytes(1536) = 1.5 KB", Formatters.Bytes(1536) == "1.5 KB");
Check("Rate(0) = 长横线", Formatters.Rate(0) == "—");
Check("Percent(1,4) = 25%", Formatters.Percent(1, 4) == "25%");
Check("Percent(1000,0) = 0%", Formatters.Percent(1000, 0) == "0%");
var now = DateTimeOffset.Now;
Check("Relative(30s) = 刚刚", Formatters.Relative(now.AddSeconds(-30), now) == "刚刚");
Check("Relative(90s) = 1 分钟前", Formatters.Relative(now.AddSeconds(-90), now) == "1 分钟前");
Check("Relative(2h) = 2 小时前", Formatters.Relative(now.AddHours(-2), now) == "2 小时前");
Check("Relative(3d) = 3 天前", Formatters.Relative(now.AddDays(-3), now) == "3 天前");

Console.WriteLine("== 重连退避 ==");
Check("首次等待 1 秒", BackoffPolicy.NextDelay(0) == TimeSpan.FromSeconds(1));
Check("第二次等待 2.137 秒", BackoffPolicy.NextDelay(1) == TimeSpan.FromSeconds(2.137));
Check("超过上限被封顶", BackoffPolicy.NextDelay(10) == BackoffPolicy.MaxDelay);
Check("任何次数都不超上限", Enumerable.Range(0, 30).All(i => BackoffPolicy.NextDelay(i) <= BackoffPolicy.MaxDelay));

Console.WriteLine("== 页面五态 ==");
Check("Connecting + Connected → Ready",
    PageStateMachine.Transition(PageState.Connecting, UiSignal.Connected) == PageState.Ready);
Check("Ready + Failed → Error",
    PageStateMachine.Transition(PageState.Ready, UiSignal.Failed) == PageState.Error);
Check("Ready + Disconnected → DaemonDown",
    PageStateMachine.Transition(PageState.Ready, UiSignal.Disconnected) == PageState.DaemonDown);
Check("DaemonDown + Connected → Ready",
    PageStateMachine.Transition(PageState.DaemonDown, UiSignal.Connected) == PageState.Ready);
Check("Connecting + Incompatible → Incompatible",
    PageStateMachine.Transition(PageState.Connecting, UiSignal.IncompatibleVersion) == PageState.Incompatible);
Check("Error 不因 DataReady 直接翻页",
    PageStateMachine.Transition(PageState.Error, UiSignal.DataReady) == PageState.Error);

Console.WriteLine("== 版本协商 ==");
Check("共同版本 1", IpcVersion.Negotiate([1], [1]) == 1);
Check("无交集返回 null", IpcVersion.Negotiate([1], [2]) is null);
Check("取最高公共版本", IpcVersion.Negotiate([1, 2, 3], [2, 3, 4]) == 3);

Console.WriteLine("== 事件合并 ==");
var store = new StateStore();
var status = new StatusDto("demo", 10, "running", 1, 2, 3, 4, 5, 6);
store.Apply(Envelope.Push("status", 5, NdjsonCodec.ToElement(status, IpcJsonContext.Default.StatusDto)));
Check("status 已写入", store.Snapshot().Status?.PendingFiles == 2);

store.Apply(Envelope.Push("status", 4, NdjsonCodec.ToElement(status with { PendingFiles = 99 }, IpcJsonContext.Default.StatusDto)));
Check("旧 seq 被丢弃", store.Snapshot().Status?.PendingFiles == 2);

var folder = new FolderDto(
    "f1", "测试", @"C:\Test", "peer", "syncing", 10, 10, 0, 0,
    1000, 0, 100, now);
store.Apply(Envelope.Push("folder.progress", 6, NdjsonCodec.ToElement(folder, IpcJsonContext.Default.FolderDto)));
store.Apply(Envelope.Push("folder.progress", 7, NdjsonCodec.ToElement(folder with { Pending = 3, DoneBytes = 100 }, IpcJsonContext.Default.FolderDto)));
Check("文件夹按 id 合并", store.Snapshot().Folders.Single().Pending == 3);

var item = new EventDto(8, now, "info", "work", "完成", null);
store.Apply(Envelope.Push("event.new", 8, NdjsonCodec.ToElement(item, IpcJsonContext.Default.EventDto)));
Check("事件追加到头", store.Snapshot().Events.First().Seq == 8);

// 进度推送是"存在即推"；删除必须显式说，否则移除后的文件夹永远留在快照里。
store.Apply(Envelope.Push("folder.removed", 10, NdjsonCodec.ToElement(new FolderRefDto("f1"), IpcJsonContext.Default.FolderRefDto)));
Check("folder.removed 清掉快照条目", store.Snapshot().Folders.Count == 0);

Console.WriteLine("== 设置本地合并 ==");
store.Resync(
    null, [], [], [], [],
    new SettingsDto(false, false, "zh-CN", "system", "blue", "full", 22000, 0, 0, @"C:\idx.db", "info", 4, "demo"));
store.PatchSettings(new SettingsPatchDto(true, true, null, null, null, null, null, null, null, "", null, null));
var patched = store.Snapshot().Settings!;
Check("开关补丁写回本地快照", patched.AutoStart && patched.CloseToTray);
Check("空索引路径按\"不修改\"处理", patched.IndexPath == @"C:\idx.db");
Check("未提交字段保持原值", patched.ListenPort == 22000 && patched.LogLevel == "info");

Console.WriteLine("== NDJSON 帧 ==");
var bytes = Encoding.UTF8.GetBytes("{\"v\":1,\"id\":1,\"method\":\"status.get\"}\n{\"v\":1,\"event\":\"status\",\"seq\":2}\r\n");
await using var stream = new MemoryStream(bytes);
var reader = new NdjsonReader(stream);
var first = await reader.ReadLineAsync(IpcProtocol.MaxFrameBytes, CancellationToken.None);
var second = await reader.ReadLineAsync(IpcProtocol.MaxFrameBytes, CancellationToken.None);
var third = await reader.ReadLineAsync(IpcProtocol.MaxFrameBytes, CancellationToken.None);
Check("第一行可读", first is not null && NdjsonCodec.TryParse(first, out var firstEnvelope) && firstEnvelope!.Id == 1);
Check("第二行去掉 \\r", second is not null && NdjsonCodec.TryParse(second, out var secondEnvelope) && secondEnvelope!.Seq == 2);
Check("读到末尾返回 null", third is null);

var oversized = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', IpcProtocol.MaxFrameBytes + 10)));
var oversizedReader = new NdjsonReader(oversized);
var threw = false;
try
{
    await oversizedReader.ReadLineAsync(IpcProtocol.MaxFrameBytes, CancellationToken.None);
}
catch (IpcFrameTooLargeException)
{
    threw = true;
}
Check("超限帧抛 IpcFrameTooLargeException", threw);

Console.WriteLine("== 行级差异 ==");
var sameDiff = LineDiff.Compute("a\nb", "a\nb")!;
Check("相同文本全部 Same", sameDiff.Count == 2 && sameDiff.All(l => l.Kind == DiffKind.Same));

var changed = LineDiff.Compute("a\nb\nc", "a\nx\nc")!;
Check("替换一行产生一删一增",
    changed.Count == 4
    && changed[1] is { Kind: DiffKind.Removed, Text: "b" }
    && changed[2] is { Kind: DiffKind.Added, Text: "x" });

var appended = LineDiff.Compute("a", "a\nb")!;
Check("新增行标记为 Added", appended.Count == 2 && appended[1] is { Kind: DiffKind.Added, Text: "b" });

Check("CRLF 与 LF 视为同一行", LineDiff.Compute("a\r\nb", "a\nb")!.All(l => l.Kind == DiffKind.Same));

var tooLong = string.Join('\n', Enumerable.Repeat("x", LineDiff.MaxLines + 1));
Check("超过行数上限返回 null", LineDiff.Compute(tooLong, "x") is null);

Console.WriteLine("== 文件树 ==");
var tree = FileTree.Build([
    new FileTreeEntry("a/b.txt", false, 5, now),
    new FileTreeEntry("a/c/d.txt", false, 7, now),
    new FileTreeEntry("e.txt", false, 9, now),
]);
Check("根按目录优先排序", tree.Roots.Count == 2 && tree.Roots[0].Name == "a" && tree.Roots[1].Name == "e.txt");
Check("缺失父目录被合成", tree.Roots[0].IsDirectory && tree.Roots[0].Children.Count == 2);
var dirC = tree.Roots[0].Children.First(n => n.Name == "c");
Check("多级目录继续下钻", dirC.IsDirectory && dirC.Children.Single().Name == "d.txt");
Check("文件展示大小且不当作目录", tree.Roots[1].IsFile && tree.Roots[1].SizeText == "9 B");

var merged = FileTree.Build([
    new FileTreeEntry("x", true, 0, now),
    new FileTreeEntry("x/y.txt", false, 1, now),
]);
Check("目录条目与合成目录按路径去重", merged.Roots.Count == 1 && merged.Roots[0].Children.Count == 1);

var capped = FileTree.Build([
    new FileTreeEntry("a.txt", false, 1, now),
    new FileTreeEntry("b.txt", false, 1, now),
    new FileTreeEntry("c.txt", false, 1, now),
], maxNodes: 2);
Check("超过节点上限时截断并标记", capped.Roots.Count == 2 && capped.Truncated);
Check("未超限时不标记截断", !merged.Truncated);

Console.WriteLine("== 不画假数据 ==");
// 不知道的指标就不显示：以前离线设备那行是"— — v1 3 小时前"，两个破折号既不像数据也不像说明。
var offlinePeer = new PeerItemViewModel(
    new PeerDto("d1", "客厅 NAS", "offline", "192.168.1.9:8443", 0, 0, "v1", now.AddHours(-3)));
Check("离线设备不给延迟占位", offlinePeer.LatencyText.Length == 0 && !offlinePeer.HasLatency);
Check("离线设备不给速率占位", offlinePeer.RateText.Length == 0 && !offlinePeer.HasRate);

var onlinePeer = new PeerItemViewModel(
    new PeerDto("d2", "家用笔记本", "online", "192.168.1.30:8443", 12, 8_388_608, "v1", now));
Check("在线设备照常显示延迟与速率",
    onlinePeer.LatencyText == "12 ms" && onlinePeer.HasLatency && onlinePeer.HasRate);

// 侧栏版本号同理：拿不到就整行不画，不留一个孤零零的"—"。
var emptyShell = new ShellViewModel();
Check("没有版本号时不显示占位", emptyShell.DaemonVersion.Length == 0 && !emptyShell.HasDaemonVersion);

Console.WriteLine();
Console.WriteLine(failures == 0
    ? $"全部通过：{checks} 项检查"
    : $"失败 {failures} 项 / 共 {checks} 项");

return failures == 0 ? 0 : 1;
