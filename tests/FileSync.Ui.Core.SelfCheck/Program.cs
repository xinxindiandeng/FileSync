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

Console.WriteLine("== 能力缺失提示与设备排序 ==");
var capsVm = new SettingsViewModel(new SyncClient(new StateStore()));
capsVm.Refresh();
Check("缺失能力逐项给出中文名（不回显原始位名）",
    capsVm.MissingCapabilities.Count == 15
    && capsVm.MissingCapabilities.All(c => c.Label.Length > 0 && !c.Label.Contains('.'))
    && capsVm.MissingCapabilityCountText == "缺少 15 项能力"
    && capsVm.CapabilityWarning.Contains("15"));

var peerStore = new StateStore();
peerStore.Resync(null, [], [], [
    new PeerDto("z-off", "Zeta", "offline", "192.168.1.9:8443", 0, 0, "v1", now),
    new PeerDto("b-on", "Beta", "online", "192.168.1.10:8443", 5, 1024, "v1", now),
    new PeerDto("a-on", "Alpha", "online", "192.168.1.11:8443", 3, 1024, "v1", now),
], [], null);
var peersVm = new PeersViewModel(new SyncClient(peerStore));
peersVm.Refresh();
Check("设备列表在线优先、同组按名称排序",
    string.Join(',', peersVm.Peers.Select(p => p.DeviceId)) == "a-on,b-on,z-off");

Console.WriteLine("== 共享设置不被每秒推送覆盖 ==");
// 每秒一次的 folder.progress 推送会走 Refresh → SyncShareTargets。无条件重建的话，
// 用户刚勾上的设备/刚选的访问级别会在下一拍被推回旧值，点「应用」发出去的又是旧配置。
var shareStore = new StateStore();
var shared = new FolderDto("share", "共享目录", @"C:\Share", "peer", "syncing", 3, 0, 3, 0, 0, 0, 0, now)
{
    Share = "read",
    ShareWith = ["d1"],
    ShareText = "只读共享（1 台指定设备）",
    ShareTargets =
    [
        new ShareTargetDto("d1", "一号机", true),
        new ShareTargetDto("d2", "二号机", false),
    ],
};
shareStore.Apply(Envelope.Push(
    "folder.progress", 1, NdjsonCodec.ToElement(shared, IpcJsonContext.Default.FolderDto)));

var shareVm = new FilesViewModel(new SyncClient(shareStore));
shareVm.Refresh();
Check("共享白名单来自服务端",
    shareVm.ShareTargets.Count == 2 && shareVm.ShareTargets[0].IsChecked && !shareVm.ShareTargets[1].IsChecked);

shareVm.ShareTargets[1].IsChecked = true;                              // 用户勾上「二号机」（还没应用）
shareVm.SelectedShare = shareVm.ShareOptions.First(o => o.Key == "none"); // 用户改成「不共享」
shareVm.Refresh();                                                     // 下一秒的推送
Check("刷新不冲掉用户勾选", shareVm.ShareTargets[1].IsChecked);
Check("刷新不冲掉用户选的访问级别", shareVm.SelectedShare.Key == "none");

// 服务端状态真的变了（另一台机器改了白名单）：应当对齐到新值，而不是一直保留本地编辑。
shareStore.Apply(Envelope.Push("folder.progress", 2, NdjsonCodec.ToElement(
    shared with
    {
        ShareTargets =
        [
            new ShareTargetDto("d1", "一号机", false),
            new ShareTargetDto("d2", "二号机", true),
        ],
    },
    IpcJsonContext.Default.FolderDto)));
shareVm.Refresh();
Check("服务端变化后对齐",
    shareVm.SelectedShare.Key == "read" && !shareVm.ShareTargets[0].IsChecked && shareVm.ShareTargets[1].IsChecked);

Console.WriteLine("== 主从设置可编辑且不被推送覆盖 ==");
// 主从（权威）是共享之外的另一条正交轴。它原来只在「同步计划」页能改，
// 合并页的文件夹详情现在也能改 —— 两条入口共用 SyncPlanViewModel.AuthorityChoices。
var authStore = new StateStore();
authStore.Apply(Envelope.Push("peer.state", 1, NdjsonCodec.ToElement(
    new PeerDto("d1", "一号机", "online", "10.0.0.2:22000", 5, 0, "v1", now),
    IpcJsonContext.Default.PeerDto)));

var authFolder = new FolderDto("auth", "镜像目录", @"D:\Mirror", "sendReceive", "idle", 0, 0, 0, 0, 0, 0, 0, now)
{
    Authority = "mirror",
    Primary = "d1",
    PrimaryLabel = "一号机",
};
authStore.Apply(Envelope.Push(
    "folder.progress", 2, NdjsonCodec.ToElement(authFolder, IpcJsonContext.Default.FolderDto)));

var authVm = new FilesViewModel(new SyncClient(authStore));
authVm.Refresh();
Check("主从设置来自服务端",
    authVm.SelectedAuthority.Key == "mirror" && authVm.NeedsAuthorityPrimary
    && authVm.SelectedPrimary?.DeviceId == "d1");

authVm.SelectedAuthority = authVm.AuthorityOptions.First(a => a.Key == "peer");
authVm.Refresh();
Check("推送不冲掉未提交的主从选择", authVm.SelectedAuthority.Key == "peer");

authStore.Apply(Envelope.Push("folder.progress", 3, NdjsonCodec.ToElement(
    authFolder with { Authority = "backup", Primary = string.Empty, PrimaryIsSelf = true, PrimaryLabel = "本机" },
    IpcJsonContext.Default.FolderDto)));
authVm.Refresh();
Check("服务端主从变化后对齐",
    authVm.SelectedAuthority.Key == "backup" && authVm.SelectedPrimary?.DeviceId == "self");

Console.WriteLine("== 权限页不是只读清单 ==");
var permVm = new PermissionsViewModel(new SyncClient(shareStore));
permVm.Refresh();
Check("权限页每个文件夹一张卡", permVm.Folders.Count == 1 && permVm.Folders[0].Targets.Count == 2);

permVm.Folders[0].Targets[1].IsChecked = false; // 用户改动（还没点应用）
permVm.Refresh();
Check("推送不冲掉权限页的勾选", !permVm.Folders[0].Targets[1].IsChecked);

// 服务端真的变了（另一台机器回到"只授权一号机"）→ 卡片必须对齐，而不是永远保留本地编辑。
shareStore.Apply(Envelope.Push("folder.progress", 3, NdjsonCodec.ToElement(
    shared with
    {
        ShareTargets =
        [
            new ShareTargetDto("d1", "一号机", true),
            new ShareTargetDto("d2", "二号机", false),
        ],
    },
    IpcJsonContext.Default.FolderDto)));
permVm.Refresh();
Check("服务端变化后权限页对齐",
    permVm.Folders[0].Targets[0].IsChecked && !permVm.Folders[0].Targets[1].IsChecked);

Console.WriteLine("== 每秒推送不重建位置列表（否则右栏下拉会被反复关闭）==");
// 无条件 Locations[i] = new 会触发 ListBox 的 Replace，选中项被短暂置空 →
// 右栏 IsFolderDetailVisible 闪为 false → 正开着的 ComboBox Popup 随宿主隐藏而收回。
var listStore = new StateStore();
var listedFolder = new FolderDto("lf", "工作文档", @"G:\工作\文档", "sendReceive", "syncing", 5, 0, 5, 0, 0, 0, 0, now);
listStore.Apply(Envelope.Push("folder.progress", 1, NdjsonCodec.ToElement(listedFolder, IpcJsonContext.Default.FolderDto)));

var listVm = new FilesViewModel(new SyncClient(listStore));
listVm.Refresh();
var selectedBefore = listVm.SelectedLocation;
var collectionChanges = 0;
listVm.Locations.CollectionChanged += (_, _) => collectionChanges++;

listVm.Refresh();
Check("内容未变时不重建位置行（不触发 Replace、选中项身份不变）",
    collectionChanges == 0 && ReferenceEquals(listVm.SelectedLocation, selectedBefore));

// 反向证明不是"永远不刷新"：内容真变时必须更新。
listStore.Apply(Envelope.Push("folder.progress", 2, NdjsonCodec.ToElement(
    listedFolder with { Failures = 3 }, IpcJsonContext.Default.FolderDto)));
listVm.Refresh();
Check("内容变化时位置行会更新", listVm.Locations[0].Failures == 3 && listVm.Locations[0].HasFailures);

Console.WriteLine("== 差异行批量追加：一页只发一条通知 ==");
// 一次对比的改动可以有几千行。ObservableCollection 的 Add 每条发一次 CollectionChanged，
// 列表控件收到一次就插一次 + 布局一次 —— 4000 行就是 4000 轮。这里同时跑朴素集合做对照，
// 证明"只发一条"不是因为集合本来就不发通知。
const int Rows = 4000;
var naive = new System.Collections.ObjectModel.ObservableCollection<int>();
var naiveNotifications = 0;
naive.CollectionChanged += (_, _) => naiveNotifications++;
for (var i = 0; i < Rows; i++)
{
    naive.Add(i);
}

var ranged = new FileSync.Ui.Core.Mvvm.RangeObservableCollection<int>();
var rangedNotifications = 0;
var rangedSpan = -1;
ranged.CollectionChanged += (_, e) =>
{
    rangedNotifications++;
    if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
    {
        rangedSpan = e.NewItems?.Count ?? -1;
    }
};

ranged.AddRange(Enumerable.Range(0, Rows).ToList());
Check($"朴素集合逐条 Add 发 {naiveNotifications} 次通知（对照，应为 {Rows}）", naiveNotifications == Rows);
Check($"批量追加只发 {rangedNotifications} 条通知（应为 1）", rangedNotifications == 1);
Check($"这条通知带的是全量范围（NewItems={rangedSpan}，应为 {Rows}）", rangedSpan == Rows);
Check("内容与顺序不变", ranged.Count == Rows && ranged[0] == 0 && ranged[Rows - 1] == Rows - 1);

// 续取时行为必须是"追加"而不是"重建"：重建会让视口跳回顶部，也会让已渲染的行全部重做。
ranged.AddRange([Rows]);
Check("续取是追加，不重置已有行", ranged.Count == Rows + 1 && rangedNotifications == 2 && ranged[0] == 0);

Console.WriteLine("== 设置防抖：第二次改设置不能崩 ==");
// QueueApply 每次都 Cancel 上一个防抖句柄。若上一次防抖已经到期并把 CTS 释放了，
// Cancel() 会抛 ObjectDisposedException —— 而且是从属性 setter 里抛出来的，
// 表现为"第一次改设置正常，第二次改就崩"。这条断言就是那个场景。
var settingsVm = new SettingsViewModel(new SyncClient(new StateStore()));
var themeBefore = settingsVm.Theme;
settingsVm.Theme = settingsVm.Themes[1];
await Task.Delay(400);

var secondChangeThrew = false;
try
{
    settingsVm.Theme = themeBefore;
}
catch (ObjectDisposedException)
{
    secondChangeThrew = true;
}

Check("防抖到期后再次改设置不抛 ObjectDisposedException", !secondChangeThrew);

Console.WriteLine();
Console.WriteLine(failures == 0
    ? $"全部通过：{checks} 项检查"
    : $"失败 {failures} 项 / 共 {checks} 项");

return failures == 0 ? 0 : 1;
