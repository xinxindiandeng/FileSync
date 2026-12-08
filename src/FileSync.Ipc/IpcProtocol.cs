namespace FileSync.Ipc;

/// <summary>
/// 协议常量集中处。管道名、版本、方法名、事件名、能力位都在这里，
/// 这样 UI 与服务端不会各写一份字符串而悄悄漂移。
/// </summary>
public static class IpcProtocol
{
    /// <summary>命名管道名称。ACL 按当前用户隔离，因此不需要 token。</summary>
    public const string PipeName = "fsync.ui.v1";

    /// <summary>完整管道路径，供 NamedPipeClientStream 使用。</summary>
    public const string PipePath = @"\\.\pipe\" + PipeName;

    /// <summary>当前协议主版本。</summary>
    public const int Version = 1;

    /// <summary>单行帧上限：1 MB。超出即断开，防内存被打爆。</summary>
    public const int MaxFrameBytes = 1024 * 1024;

    /// <summary>方法名常量。新增方法必须同时进 Caps。</summary>
    public static class Methods
    {
        public const string Hello = "hello";
        public const string StatusGet = "status.get";
        public const string FoldersList = "folders.list";
        public const string FoldersGet = "folders.get";
        public const string FoldersAdd = "folders.add";
        public const string FoldersRemove = "folders.remove";
        public const string FoldersFailures = "folders.failures";
        public const string FoldersPause = "folders.pause";
        public const string FoldersResume = "folders.resume";
        public const string FoldersRescan = "folders.rescan";
        public const string FilesList = "files.list";
        public const string FilesPreview = "files.preview";
        public const string FilesPreviewPage = "files.preview.page";
        public const string FilesPreviewSeek = "files.preview.seek";
        public const string FilesCompare = "files.compare";

        /// <summary>
        /// 分段对比：服务端自己算行级差异，按"改动块"分页给界面。
        /// 与 <see cref="FilesCompare"/> 并存而不是替换 —— 老界面还在用整份两侧文本，
        /// 那个方法本身没有错，只是"两个 240 KiB 以上的文件就没法比"。
        /// </summary>
        public const string FilesCompareHunks = "files.compare.hunks";
        public const string FilesRemoteList = "files.remote.list";
        public const string FilesRemotePreview = "files.remote.preview";

        /// <summary>释放某台远端设备的预览会话（界面离开/切换设备时调用；空闲超时也会回收）。</summary>
        public const string FilesRemoteClose = "files.remote.close";
        public const string SyncPlan = "sync.plan";
        public const string FoldersSetAuthority = "folders.setAuthority";
        public const string FoldersSetShare = "folders.setShare";
        public const string ConflictsList = "conflicts.list";
        public const string ConflictsExplain = "conflicts.explain";
        public const string ConflictsResolve = "conflicts.resolve";
        public const string PeersList = "peers.list";
        public const string PeersAdd = "peers.add";
        public const string PeersRemove = "peers.remove";
        public const string EventsQuery = "events.query";
        public const string SettingsGet = "settings.get";
        public const string SettingsUpdate = "settings.update";
        public const string DiagnosticsBundle = "diagnostics.bundle";
        public const string DaemonShutdown = "daemon.shutdown";
        public const string Subscribe = "subscribe";
    }

    /// <summary>事件名常量。</summary>
    public static class Events
    {
        public const string Status = "status";
        public const string FolderProgress = "folder.progress";
        public const string FolderState = "folder.state";
        public const string FolderRemoved = "folder.removed";
        public const string ConflictsChanged = "conflicts.changed";
        public const string PeerState = "peer.state";
        public const string EventNew = "event.new";
    }

    /// <summary>能力位。老 daemon 缺失某位时，UI 隐藏对应功能而不是点了报错。</summary>
    public static class Caps
    {
        public const string FoldersFailures = "folders.failures";
        public const string FoldersManage = "folders.manage";
        public const string FoldersShare = "folders.share";
        public const string FilesRead = "files.read";
        public const string FilesPreviewPage = "files.preview.page";

        /// <summary>
        /// 预览可定位：按行定位（<c>files.preview.seek</c>）+ 起点对齐行首（<c>align_to_line</c>）。
        /// 两者绑一位，因为界面的「跳到末尾/跳到行」是两个按钮同一条路径：
        /// 缺这一位就整体不显示，而不是显示一个点了没反应的按钮。
        /// </summary>
        public const string FilesPreviewLocate = "files.preview.locate";

        /// <summary>
        /// 服务端算差异（<c>files.compare.hunks</c>）。缺这一位说明对端只支持整份两侧文本，
        /// 界面退回旧路径并如实标注"超过上限只比开头一部分"。
        /// </summary>
        public const string FilesCompareHunks = "files.compare.hunks";
        public const string FilesRemote = "files.remote";

        /// <summary>远端预览会话可显式关闭。缺这一位说明 daemon 不支持，界面不必调用。</summary>
        public const string FilesRemoteClose = "files.remote.close";
        public const string SyncPlan = "sync.plan";
        public const string ConflictsResolve = "conflicts.resolve";
        public const string PeersManage = "peers.manage";
        public const string SettingsUpdate = "settings.update";
        public const string Diagnostics = "diagnostics.bundle";
        public const string DaemonShutdown = "daemon.shutdown";
    }

    /// <summary>所有能力位（新版 daemon 全支持）。</summary>
    public static readonly string[] AllCaps =
    [
        Caps.FoldersFailures,
        Caps.FoldersManage,
        Caps.FoldersShare,
        Caps.FilesRead,
        Caps.FilesPreviewPage,
        Caps.FilesPreviewLocate,
        Caps.FilesCompareHunks,
        Caps.FilesRemote,
        Caps.FilesRemoteClose,
        Caps.SyncPlan,
        Caps.ConflictsResolve,
        Caps.PeersManage,
        Caps.SettingsUpdate,
        Caps.Diagnostics,
        Caps.DaemonShutdown,
    ];
}

/// <summary>
/// 版本协商。规则（docs/开发文档.md §19.6）：
/// 取双方都支持的最高版本；没有交集返回 null，由 UI 显示专用页。
/// </summary>
public static class IpcVersion
{
    /// <summary>返回最高公共版本；无交集返回 null。</summary>
    public static int? Negotiate(ReadOnlySpan<int> client, ReadOnlySpan<int> server)
    {
        // 版本数组很小（个位数），双重循环比排序后归并更短也更不容易写错。
        var best = -1;
        foreach (var c in client)
        {
            foreach (var s in server)
            {
                if (c == s && c > best)
                {
                    best = c;
                }
            }
        }

        return best < 0 ? null : best;
    }

    /// <summary>版本对应的能力位。老版本返回空集，而不是抛异常。</summary>
    public static string[] ToCaps(int version) => version >= 1 ? IpcProtocol.AllCaps : [];

    /// <summary>UI 用它决定某个功能显示还是隐藏。</summary>
    public static bool Require(string[] caps, string cap) => Array.IndexOf(caps, cap) >= 0;
}
