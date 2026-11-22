using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace FileSync.Ui.Core.Mvvm;

/// <summary>
/// 最小的 INotifyPropertyChanged 基类。
/// 不引入 MVVM 框架：本项目的绑定需求只有"属性变化通知"和"命令"两件事，
/// 一个 40 行的基类比一个第三方包更容易被审查。
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>触发属性变化通知。</summary>
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>
    /// 赋值并在值真的变化时通知。返回是否发生变化，
    /// 让调用方可以按需触发派生属性。
    /// </summary>
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
