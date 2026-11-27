using System.Collections.ObjectModel;
using FileSync.Ipc;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Mvvm;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 一张文件夹权限卡：访问级别 + 设备白名单 + 应用。
///
/// 与合并页的共享卡片是同一条链（<c>folders.setShare</c>），但这里是"一览式"的权限中心，
/// 用户不必先在一个文件夹里选中它才能看到谁能访问。
/// </summary>
public sealed class PermissionCardViewModel : ObservableObject
{
    private static readonly ShareChoice[] Choices =
    [
        new("read", "只读共享", "已配对设备可以浏览并预览这个目录"),
        new("none", "不共享", "对端连这个目录是否存在都看不到"),
    ];

    private readonly SyncClient _client;
    private string _name = string.Empty;
    private string _path = string.Empty;
    private string _stateText = string.Empty;
    private string _summary = string.Empty;
    private string _statusText = string.Empty;
    private string? _signature;
    private ShareChoice _selectedAccess = Choices[0];
    private bool _isApplying;

    public PermissionCardViewModel(SyncClient client)
    {
        _client = client;
        ApplyCommand = new AsyncRelayCommand(ApplyAsync, () => !IsApplying);
    }

    public string FolderId { get; private set; } = string.Empty;
    public string Name { get => _name; private set => SetProperty(ref _name, value); }
    public string Path { get => _path; private set => SetProperty(ref _path, value); }
    public string StateText { get => _stateText; private set => SetProperty(ref _stateText, value); }

    /// <summary>daemon 算好的可读摘要（含访问级别与授权设备数/名字）。</summary>
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (SetProperty(ref _statusText, value))
            {
                OnPropertyChanged(nameof(HasStatus));
            }
        }
    }

    public bool HasStatus => _statusText.Length > 0;

    public ObservableCollection<ShareTargetViewModel> Targets { get; } = [];

    public IReadOnlyList<ShareChoice> Options => Choices;

    public ShareChoice SelectedAccess
    {
        get => _selectedAccess;
        set
        {
            // ComboBox 在 ItemsSource 未就绪时会把 null 写回（双向绑定），挡住它。
            if (value is null || !SetProperty(ref _selectedAccess, value))
            {
                return;
            }

            OnPropertyChanged(nameof(HasTargets));
        }
    }

    /// <summary>"不共享"时白名单没有意义，别让用户白勾一遍。</summary>
    public bool HasTargets => _selectedAccess.Key != "none";

    public bool IsApplying
    {
        get => _isApplying;
        private set
        {
            if (SetProperty(ref _isApplying, value))
            {
                ApplyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public AsyncRelayCommand ApplyCommand { get; }

    /// <summary>服务端状态没变就不重建：否则每秒推送会把用户正在勾的白名单冲掉。</summary>
    public void SyncFrom(FolderDto folder)
    {
        FolderId = folder.Id;
        Name = folder.Name;
        Path = folder.Path;
        StateText = FolderItemViewModel.StateTextOf(folder.State);

        var checkedIds = string.Join(',', folder.ShareTargets.Where(t => t.Checked).Select(t => t.DeviceId));
        var signature = $"{folder.Id}|{folder.Share}|{checkedIds}";
        if (string.Equals(signature, _signature, StringComparison.Ordinal))
        {
            return;
        }

        _signature = signature;
        _selectedAccess = Choices.FirstOrDefault(c => c.Key == folder.Share) ?? Choices[0];
        OnPropertyChanged(nameof(SelectedAccess));
        OnPropertyChanged(nameof(HasTargets));

        Targets.Clear();
        foreach (var target in folder.ShareTargets)
        {
            Targets.Add(new ShareTargetViewModel(target.DeviceId, target.Name, target.Checked));
        }

        Summary = folder.ShareText;
        StatusText = string.Empty;
    }

    private async Task ApplyAsync()
    {
        if (string.IsNullOrEmpty(FolderId))
        {
            return;
        }

        IsApplying = true;
        try
        {
            var with = Targets.Where(t => t.IsChecked).Select(t => t.DeviceId).ToArray();
            var result = await _client.SetShareAsync(FolderId, SelectedAccess.Key, with, CancellationToken.None);
            StatusText = result.Message ?? (result.Ok ? "权限已更新" : "没有更新成功");
        }
        catch (Exception ex)
        {
            StatusText = $"更新失败：{ex.Message}";
        }
        finally
        {
            IsApplying = false;
        }
    }
}

/// <summary>
/// 「权限」页：两条准入线放在一页里说清 ——
/// ① 谁能连上本机（已配对设备，未配对在 TLS 握手就被拒）；
/// ② 每台设备能看见哪些目录（共享白名单）。
/// 全部只读共享：本项目的对端协议没有"写回对端"的语义，界面不能暗示有。
/// </summary>
public sealed class PermissionsViewModel : PageViewModel
{
    private string _folderOrder = string.Empty;
    private string _peerSignature = string.Empty;

    public PermissionsViewModel(SyncClient client) : base(client)
    {
    }

    public override string Key => "permissions";

    public override string Title => "权限";

    public ObservableCollection<PermissionCardViewModel> Folders { get; } = [];

    /// <summary>已配对设备（准入名单）。</summary>
    public ObservableCollection<PeerItemViewModel> Peers { get; } = [];

    public bool HasFolders => Folders.Count > 0;
    public bool HasNoFolders => Folders.Count == 0;
    public bool HasPeers => Peers.Count > 0;
    public bool HasNoPeers => Peers.Count == 0;

    public string FolderCountText => $"{Folders.Count} 个同步文件夹";

    public override void Refresh()
    {
        var snapshot = Client.Snapshot();

        SyncFolders(snapshot.Folders);
        SyncPeers(snapshot.Peers);
    }

    public override Task LoadAsync(CancellationToken ct)
    {
        Refresh();
        return Task.CompletedTask;
    }

    private void SyncFolders(IReadOnlyList<FolderDto> folders)
    {
        var order = string.Join('|', folders.Select(f => f.Id));
        if (!string.Equals(order, _folderOrder, StringComparison.Ordinal))
        {
            _folderOrder = order;
            Folders.Clear();
            foreach (var folder in folders)
            {
                var card = new PermissionCardViewModel(Client);
                card.SyncFrom(folder);
                Folders.Add(card);
            }

            OnPropertyChanged(nameof(HasFolders));
            OnPropertyChanged(nameof(HasNoFolders));
            OnPropertyChanged(nameof(FolderCountText));
            return;
        }

        foreach (var folder in folders)
        {
            Folders.FirstOrDefault(c => c.FolderId == folder.Id)?.SyncFrom(folder);
        }
    }

    private void SyncPeers(IReadOnlyList<PeerDto> peers)
    {
        var signature = string.Join('|', peers.Select(p => $"{p.DeviceId}:{p.Name}:{p.State}:{p.Address}"));
        if (string.Equals(signature, _peerSignature, StringComparison.Ordinal))
        {
            return;
        }

        _peerSignature = signature;
        Peers.Clear();
        foreach (var peer in peers)
        {
            Peers.Add(new PeerItemViewModel(peer));
        }

        OnPropertyChanged(nameof(HasPeers));
        OnPropertyChanged(nameof(HasNoPeers));
    }
}
