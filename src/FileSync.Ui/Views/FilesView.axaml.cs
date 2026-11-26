using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FileSync.Ui.Core.ViewModels;

namespace FileSync.Ui.Views;

public partial class FilesView : UserControl
{
    public FilesView()
    {
        InitializeComponent();

        // 拖拽目标挂在根 Grid 上：列表、详情、空白处的投放都能冒泡到这里。
        // 这是从原来的「文件夹」页搬过来的能力 —— 合并页面时不能顺手把"添加目录"弄丢。
        var root = this.FindControl<Grid>("Root")!;
        DragDrop.SetAllowDrop(root, true);
        root.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        root.AddHandler(DragDrop.DropEvent, OnDrop);
    }

    /// <summary>系统文件夹选择器。Click 而不是 Command：存储服务住在视图层，VM 不依赖 Avalonia.Controls。</summary>
    private async void OnAddFolderClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null || DataContext is not FilesViewModel vm)
        {
            return;
        }

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { AllowMultiple = true });
        foreach (var folder in folders)
        {
            await vm.AddFolderAsync(folder.Path.LocalPath);
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not FilesViewModel vm)
        {
            return;
        }

        foreach (var item in e.DataTransfer.TryGetFiles() ?? [])
        {
            if (item is not null)
            {
                await vm.AddFolderAsync(item.Path.LocalPath);
            }
        }
    }
}
