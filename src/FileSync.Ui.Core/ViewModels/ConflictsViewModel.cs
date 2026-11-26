using System.Collections.ObjectModel;
using FileSync.Ipc;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Mvvm;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 冲突页：每张卡都是"本地 vs 远端 + 三个动作"。
/// 裁决必须带回 IfUnchanged，服务端会拒绝过期决定（§6.3）。
/// </summary>
public sealed class ConflictsViewModel : PageViewModel
{
    private string _statusText = string.Empty;

    public ConflictsViewModel(SyncClient client) : base(client)
    {
    }

    public override string Key => "conflicts";
    public override string Title => "冲突";

    public ObservableCollection<ConflictItemViewModel> Items { get; } = [];

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    /// <summary>没有冲突时的空态文案。</summary>
    public bool IsEmpty => Items.Count == 0;

    /// <summary>上一轮冲突集合。内容没变就不重建卡片，否则卡内错误提示会被每秒推送抹掉。</summary>
    private ConflictDto[] _last = [];

    public override void Refresh()
    {
        var conflicts = Client.Snapshot().Conflicts;
        if (conflicts.SequenceEqual(_last))
        {
            return;
        }

        _last = [.. conflicts];
        OverviewViewModel.Replace(Items, conflicts.Select(c => new ConflictItemViewModel(c, ResolveAsync)));
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>提交裁决。成功后本地移除卡片，失败则把原因留在卡片上。</summary>
    private async Task ResolveAsync(ConflictItemViewModel item, string keep)
    {
        if (item.IsResolving)
        {
            return;
        }

        item.SetResolving(true);
        StatusText = "正在应用裁决…";
        try
        {
            var result = await Client.ResolveAsync(item.Id, keep, item.IfUnchanged, CancellationToken.None);
            if (result.Ok)
            {
                Items.Remove(item);
                OnPropertyChanged(nameof(IsEmpty));
                StatusText = "已提交裁决，正在应用";
            }
            else
            {
                item.SetError(result.Message ?? "裁决没有完成");
                StatusText = string.Empty;
            }
        }
        catch (Exception ex)
        {
            // 把错误留在卡片内，不弹窗：用户还在看这张卡，上下文不丢。
            item.SetError($"提交失败：{ex.Message}");
            StatusText = string.Empty;
        }
        finally
        {
            item.SetResolving(false);
        }
    }
}
