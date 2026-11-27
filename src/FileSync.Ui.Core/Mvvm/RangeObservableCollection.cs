using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace FileSync.Ui.Core.Mvvm;

/// <summary>
/// 支持「一批只通知一次」的集合。
/// <para>
/// <see cref="ObservableCollection{T}"/> 的 <c>Add</c> 每条发一次
/// <see cref="INotifyCollectionChanged.CollectionChanged"/>。列表控件收到一次就做一次
/// 插入 + 布局：把一页 4000 行改动逐条塞进去，就是 4000 次通知、4000 次布局。
/// 虚拟化只省「控件实例」，省不掉这条通知链 —— 所以两个都要做。
/// </para>
/// <para>
/// 这里发的是<b>带起点的范围 Add</b>（<c>NotifyCollectionChangedAction.Add</c> + 列表 + 索引），
/// 不是 Reset：Reset 会让列表控件丢掉滚动位置，翻页时视口会跳回顶部。
/// </para>
/// </summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    /// <summary>追加一批。只发一条范围通知；空批不发通知（否则翻页到底会白发一次）。</summary>
    public void AddRange(IEnumerable<T> items)
    {
        var list = items as IList<T> ?? items.ToList();
        if (list.Count == 0)
        {
            return;
        }

        CheckReentrancy();

        // 直接写底层 Items：走 base.InsertItem 每条都会发一次通知，那正是要避开的。
        var start = Items.Count;
        foreach (var item in list)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Add, (IList)list, start));
    }
}
