using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Mvvm;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 页面模型基类。六个页面共享"从快照刷新"这一条骨架，
/// 差异只在于读哪些字段、暴露哪些属性（docs/开发文档.md §20.8）。
/// </summary>
public abstract class PageViewModel(SyncClient client) : ObservableObject
{
    /// <summary>页面 key，与侧栏导航一一对应。</summary>
    public abstract string Key { get; }

    /// <summary>页面标题。</summary>
    public abstract string Title { get; }

    /// <summary>服务门面。子类通过它下发命令。</summary>
    protected SyncClient Client { get; } = client;

    /// <summary>页面首次可见时调用。默认不发请求，只读本地快照。</summary>
    public virtual Task LoadAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>只重读 StateStore 快照，不发请求。</summary>
    public abstract void Refresh();
}
