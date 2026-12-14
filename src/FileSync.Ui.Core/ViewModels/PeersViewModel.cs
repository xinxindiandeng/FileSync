using System.Collections.ObjectModel;
using FileSync.Ipc;
using FileSync.Ui.Core.Connection;
using FileSync.Ui.Core.Mvvm;

namespace FileSync.Ui.Core.ViewModels;

/// <summary>
/// 设备页。添加设备必须先看到指纹再确认（§6.4），因此表单是显式的两步：
/// 填写 -&gt; 核对指纹 -&gt; 提交。演示版用一个输入框承载指纹确认。
/// </summary>
public sealed class PeersViewModel : PageViewModel
{
    private string _newDeviceId = string.Empty;
    private string _newAddress = string.Empty;
    private string _newFingerprint = string.Empty;
    private bool _isAddFormOpen;
    private string _statusText = string.Empty;

    public PeersViewModel(SyncClient client) : base(client)
    {
        AddCommand = new AsyncRelayCommand(AddAsync, CanAdd);
        ToggleAddCommand = new RelayCommand(() => IsAddFormOpen = !IsAddFormOpen);
    }

    public override string Key => "peers";
    public override string Title => "设备";

    public ObservableCollection<PeerItemViewModel> Peers { get; } = [];

    public AsyncRelayCommand AddCommand { get; }
    public RelayCommand ToggleAddCommand { get; }

    public string NewDeviceId
    {
        get => _newDeviceId;
        set
        {
            if (SetProperty(ref _newDeviceId, value))
            {
                AddCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string NewAddress { get => _newAddress; set => SetProperty(ref _newAddress, value); }

    public string NewFingerprint
    {
        get => _newFingerprint;
        set
        {
            if (SetProperty(ref _newFingerprint, value))
            {
                AddCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsAddFormOpen { get => _isAddFormOpen; private set => SetProperty(ref _isAddFormOpen, value); }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public bool IsEmpty => Peers.Count == 0;

    public override void Refresh()
    {
        var peers = Client.Snapshot().Peers;

        // 每秒推送重建整表会抹掉"确认移除"的二次确认状态，内容没变就不动。
        if (peers.SequenceEqual(_last))
        {
            return;
        }

        _last = [.. peers];
        // 在线设备优先，同组按名称排序：离线设备排在最前会让人误以为"同步断了"。
        var ordered = peers
            .OrderByDescending(p => string.Equals(p.State, "online", StringComparison.Ordinal))
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase);
        OverviewViewModel.Replace(Peers, ordered.Select(p => new PeerItemViewModel(p, RemoveAsync)));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private PeerDto[] _last = [];

    /// <summary>边界校验：设备 id 与指纹必填。这是信任边界，必须挡在这里。</summary>
    private bool CanAdd() =>
        !string.IsNullOrWhiteSpace(NewDeviceId) && !string.IsNullOrWhiteSpace(NewFingerprint);

    private async Task AddAsync()
    {
        if (!CanAdd())
        {
            StatusText = "请填写设备 ID 与指纹";
            return;
        }

        try
        {
            var result = await Client.AddPeerAsync(
                NewDeviceId.Trim(),
                string.IsNullOrWhiteSpace(NewAddress) ? null : NewAddress.Trim(),
                NewFingerprint.Trim(),
                CancellationToken.None);

            if (result.Ok)
            {
                StatusText = "设备已添加，等待首次握手";
                IsAddFormOpen = false;
                NewDeviceId = string.Empty;
                NewAddress = string.Empty;
                NewFingerprint = string.Empty;
            }
            else
            {
                StatusText = result.Message ?? "添加失败";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"添加失败：{ex.Message}";
        }
    }

    private async Task RemoveAsync(PeerItemViewModel peer)
    {
        try
        {
            var result = await Client.RemovePeerAsync(peer.DeviceId, CancellationToken.None);
            StatusText = result.Message ?? (result.Ok ? "设备已移除" : "移除失败");
            if (result.Ok)
            {
                Peers.Remove(peer);
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
        catch (Exception ex)
        {
            StatusText = $"移除失败：{ex.Message}";
        }
    }
}
