using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Protocol;

namespace RemoteHub.Console.ViewModels;

public sealed partial class TreeNodeVm : ObservableObject
{
    public string Name { get; }
    public TreeSelection? Selection { get; }
    public ObservableCollection<TreeNodeVm> Children { get; } = new();
    /// <summary>Devices under this node, ignoring search and status filters.</summary>
    [ObservableProperty] private int _count;
    public TreeNodeVm(string name, TreeSelection? selection) { Name = name; Selection = selection; }

    public IEnumerable<TreeNodeVm> SelfAndDescendants() => Children.SelectMany(c => c.SelfAndDescendants()).Prepend(this);
}

public sealed partial class MonitorTile : ObservableObject
{
    public int Index { get; }
    public string Title { get; }
    public bool CanControl { get; }
    [ObservableProperty] private byte[]? _jpeg;
    [ObservableProperty] private string _resolution = "";

    /// <summary>The Agent counts from 0, people from 1.</summary>
    public static string NameOf(int index, bool primary) => "모니터 " + (index + 1) + (primary ? " (주)" : "");

    public MonitorTile(MonitorDto m, bool canControl)
    {
        Index = m.Index;
        Title = NameOf(m.Index, m.Primary);
        _resolution = m.Width > 0 ? m.Width + "x" + m.Height : "";
        CanControl = canControl;
    }
}

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppSession _session;
    private readonly IDialogService _dialogs;
    private readonly IWindowService _windows;
    private TreeSelection? _selection;
    private readonly HashSet<string> _pendingDevices = new();   // unknown ids being fetched (heartbeats can repeat meanwhile)

    public ObservableCollection<DeviceRow> Devices { get; } = new();
    /// <summary>Devices matching search / online-only / tree selection. The grid binds here (sorting is done by the DataGrid).</summary>
    public ObservableCollection<DeviceRow> FilteredDevices { get; } = new();
    public ObservableCollection<TreeNodeVm> TreeRoots { get; } = new();
    public ObservableCollection<MonitorTile> Tiles { get; } = new();

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FilterAll)), NotifyPropertyChangedFor(nameof(FilterOnline)), NotifyPropertyChangedFor(nameof(FilterConnected))]
    private StatusFilter _statusFilter;
    [ObservableProperty] private int _allCount;
    [ObservableProperty] private int _onlineCount;
    [ObservableProperty] private int _connectedCount;
    [ObservableProperty] private DeviceRow? _selectedDevice;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _connectionText = "서버 연결 중…";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isLoadingThumbnails;

    public bool IsAdmin => _session.IsAdmin;
    public string UserText => _session.Login + " (" + _session.Role + ")";

    public event Action? LogoutRequested;

    public MainViewModel(AppSession session, IDialogService dialogs, IWindowService windows)
    {
        _session = session;
        _dialogs = dialogs;
        _windows = windows;
        session.Control.DeviceStatusReceived += s => session.Post(() => OnDeviceStatus(s));
        session.Control.ConnectionChanged += up => session.Post(() => OnConnectionChanged(up));
    }

    private bool _wasDisconnected;

    private void OnConnectionChanged(bool up)
    {
        ConnectionText = up ? "서버 연결됨" : "서버 연결 끊김 - 재연결 중…";
        if (up && _wasDisconnected) _ = DropDeletedDevicesAsync();
        _wasDisconnected = !up;
    }

    /// <summary>
    /// After a reconnect: the server sends the status of every device again, but nothing about one deleted meanwhile. Only rows
    /// shown before the question are dropped: a PC enrolled just now may be missing in the answer.
    /// </summary>
    private async Task DropDeletedDevicesAsync()
    {
        var shown = Devices.Select(d => d.Id).ToHashSet();
        try
        {
            var existing = (await _session.Api.GetDevicesAsync()).Select(d => d.Id).ToHashSet();
            _session.Post(() =>
            {
                foreach (var row in Devices.Where(d => shown.Contains(d.Id) && !existing.Contains(d.Id)).ToList()) RemoveDevice(row);
            });
        }
        catch (Exception ex) when (ex is ApiException or System.Text.Json.JsonException) { /* the list stays as it is; 새로고침 reads it again */ }
    }

    private void RemoveDevice(DeviceRow row)
    {
        if (SelectedDevice == row) SelectedDevice = null;
        Devices.Remove(row);
        ApplyFilter();
    }

    // the three filter chips are radio buttons: one bool each
    public bool FilterAll { get => StatusFilter == StatusFilter.All; set { if (value) StatusFilter = StatusFilter.All; } }
    public bool FilterOnline { get => StatusFilter == StatusFilter.Online; set { if (value) StatusFilter = StatusFilter.Online; } }
    public bool FilterConnected { get => StatusFilter == StatusFilter.Connected; set { if (value) StatusFilter = StatusFilter.Connected; } }

    partial void OnSearchTextChanged(string value) => ApplyFilter();
    partial void OnStatusFilterChanged(StatusFilter value) => ApplyFilter();

    /// <summary>Incremental sync of <see cref="FilteredDevices"/> so selection and sort order survive live updates.</summary>
    public void ApplyFilter()
    {
        var wanted = Devices.Where(d => DeviceFilter.Matches(d, SearchText, StatusFilter, _selection)).ToList();
        var keep = new HashSet<DeviceRow>(wanted);
        for (int i = FilteredDevices.Count - 1; i >= 0; i--)
            if (!keep.Contains(FilteredDevices[i])) FilteredDevices.RemoveAt(i);
        var present = new HashSet<DeviceRow>(FilteredDevices);
        foreach (var d in wanted)
            if (!present.Contains(d)) FilteredDevices.Add(d);
        UpdateCounts();
    }

    /// <summary>Chip and tree counts. ponytail: nodes x devices per push, fine for ~50 PCs.</summary>
    private void UpdateCounts()
    {
        AllCount = Devices.Count;
        OnlineCount = Devices.Count(d => d.Online);
        ConnectedCount = Devices.Count(d => d.IsConnected);
        foreach (var node in TreeRoots.SelectMany(r => r.SelfAndDescendants()))
            node.Count = Devices.Count(d => DeviceFilter.Matches(d, null, StatusFilter.All, node.Selection));
    }

    partial void OnSelectedDeviceChanged(DeviceRow? value)
    {
        Tiles.Clear();
        if (value == null) return;
        foreach (var m in value.Monitors) Tiles.Add(new MonitorTile(m, value.CanControl));
        if (Tiles.Count == 0) Tiles.Add(new MonitorTile(new MonitorDto { Index = 0, Primary = true }, value.CanControl));
        if (value.Online) _ = RefreshThumbnailsAsync();
    }

    public void SelectTreeNode(TreeNodeVm? node)
    {
        _selection = node?.Selection;
        ApplyFilter();
    }

    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            var tree = await _session.Api.GetTreeAsync();
            var devices = await _session.Api.GetDevicesAsync();
            ApplyTree(tree);
            Devices.Clear();
            foreach (var d in devices) Devices.Add(new DeviceRow(d));
            FilteredDevices.Clear();
            ApplyFilter();
            StatusText = "장비 " + Devices.Count + "대";
        }
        catch (ApiException ex) { if (ex.StatusCode != System.Net.HttpStatusCode.Unauthorized) StatusText = ex.Message; }
        finally { IsBusy = false; }
    }

    public void ApplyTree(IEnumerable<TreeCustomer> tree)
    {
        TreeRoots.Clear();
        var root = new TreeNodeVm("전체", null);
        foreach (var c in tree) root.Children.Add(new TreeNodeVm(c.Name, new TreeSelection(c.Id)));
        root.Children.Add(new TreeNodeVm(NamedItem.NoGroupName, new TreeSelection(NamedItem.NoGroup.Id)));
        TreeRoots.Add(root);
    }

    public void OnDeviceStatus(DeviceStatus s)
    {
        var row = Devices.FirstOrDefault(d => d.Id == s.DeviceId);
        if (s.Removed)
        {
            if (row != null) RemoveDevice(row);
            return;
        }
        row?.ApplyStatus(s);
        if (row != null) ApplyFilter();
        // Also for another group: its name and this account's right to control the PC change with it.
        if (row == null || (s.HasCustomerId && s.CustomerId != row.CustomerId) || (s.HasName && s.Name != row.Name)) _ = LoadDeviceAsync(s.DeviceId);
    }

    /// <summary>Adds the PC, or replaces its row after a rename or a move to another group.</summary>
    private void ShowDevice(DeviceRow row)
    {
        var groups = TreeRoots.FirstOrDefault()?.Children;
        if (groups != null && groups.All(n => n.Selection?.CustomerId != row.CustomerId))
            groups.Insert(groups.Count - 1, new TreeNodeVm(row.CustomerName, new TreeSelection(row.CustomerId))); // before 그룹 없음
        var old = Devices.FirstOrDefault(d => d.Id == row.Id);
        var selected = old != null && SelectedDevice == old;
        if (old == null) Devices.Add(row);
        else Devices[Devices.IndexOf(old)] = row;
        ApplyFilter();
        if (selected) SelectedDevice = row;
    }

    private async Task LoadDeviceAsync(string id)
    {
        lock (_pendingDevices) if (!_pendingDevices.Add(id)) return;
        try
        {
            var dto = await _session.Api.GetDeviceAsync(id);
            _session.Post(() => ShowDevice(new DeviceRow(dto)));
        }
        catch (Exception ex) when (ex is ApiException or System.Text.Json.JsonException) { /* not visible to this account / bad body */ }
        finally { lock (_pendingDevices) _pendingDevices.Remove(id); }
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private async Task RefreshThumbnailsAsync()
    {
        var dev = SelectedDevice;
        if (dev == null || !dev.Online) { StatusText = "오프라인 장비는 썸네일을 가져올 수 없습니다."; return; }
        IsLoadingThumbnails = true;
        try
        {
            var result = await _session.Control.ThumbnailsAsync(dev.Id, 320);
            if (SelectedDevice != dev) return; // selection changed while waiting
            if (result.Error != null && result.Error.Code.Length > 0) { StatusText = ErrorText.ToKorean(result.Error); return; }
            foreach (var t in result.Thumbnails)
            {
                var tile = Tiles.FirstOrDefault(x => x.Index == t.Index);
                if (tile == null) { tile = new MonitorTile(new MonitorDto { Index = t.Index }, dev.CanControl); Tiles.Add(tile); }
                tile.Jpeg = t.Jpeg.ToByteArray();
                tile.Resolution = t.Width + "x" + t.Height;
            }
            StatusText = "썸네일을 갱신했습니다.";
        }
        catch (ControlException ex) { StatusText = ex.Message; }
        finally { IsLoadingThumbnails = false; }
    }

    /// <summary>A monitor thumbnail of the selected PC: open on that monitor.</summary>
    [RelayCommand]
    private void Open(MonitorTile? tile) => OpenOn(SelectedDevice, tile?.Index);

    /// <summary>A row's 접속 button: the row's PC (not the selection), on its primary monitor.</summary>
    [RelayCommand]
    private void OpenDevice(DeviceRow? row) => OpenOn(row, null);

    /// <summary>Control mode when permitted, else view; the window switches modes itself.</summary>
    private void OpenOn(DeviceRow? dev, int? monitor)
    {
        if (dev == null) return;
        if (!dev.Online) { _dialogs.Error("장비가 오프라인입니다."); return; }
        _windows.OpenViewer(_session, dev, dev.OpenMode, monitor ?? dev.PrimaryMonitor);
    }

    [RelayCommand]
    private void OpenFiles()
    {
        var dev = SelectedDevice;
        if (dev == null) return;
        if (!dev.Online) { _dialogs.Error("장비가 오프라인입니다."); return; }
        if (!dev.CanControl) { _dialogs.Error("파일 전송에는 제어 권한이 필요합니다."); return; }
        _windows.OpenFiles(_session, dev);
    }

    /// <summary>SYSTEM shell on the PC: Admin role only (the server enforces it too).</summary>
    [RelayCommand]
    private void OpenTerminal()
    {
        var dev = SelectedDevice;
        if (dev == null) return;
        if (!IsAdmin) { _dialogs.Error("터미널은 관리자(Admin)만 사용할 수 있습니다."); return; }
        if (!dev.Online) { _dialogs.Error("장비가 오프라인입니다."); return; }
        _windows.OpenTerminal(_session, dev);
    }

    [RelayCommand]
    private Task RebootAsync() => PowerAsync(PowerAction.Reboot, "재부팅", "을(를) 재부팅하시겠습니까? 사용자가 저장하지 않은 작업은 사라집니다.");

    [RelayCommand]
    private Task LogoffAsync() => PowerAsync(PowerAction.Logoff, "로그오프", "의 현재 사용자를 로그오프하시겠습니까?");

    private async Task PowerAsync(PowerAction action, string title, string question)
    {
        var dev = SelectedDevice;
        if (dev == null) return;
        if (!dev.Online) { _dialogs.Error("장비가 오프라인입니다."); return; }
        if (!dev.CanControl) { _dialogs.Error("이 작업에는 제어 권한이 필요합니다."); return; }
        if (!_dialogs.Confirm("'" + dev.Name + "' 장비" + question, title)) return;
        try
        {
            var r = await _session.Control.PowerAsync(dev.Id, action);
            if (r.Ok) StatusText = "'" + dev.Name + "' " + title + " 명령을 보냈습니다.";
            else _dialogs.Error(ErrorText.ToKorean(r.Error), title + " 실패");
        }
        catch (ControlException ex) { _dialogs.Error(ex.Message, title + " 실패"); }
    }

    /// <summary>Shares the live device list, so status pushes and new devices reach the monitoring wall too.</summary>
    [RelayCommand]
    private void OpenMonitoring() => _windows.OpenMonitoring(_session, Devices);

    [RelayCommand]
    private void OpenAdmin()
    {
        if (IsAdmin) _windows.OpenAdmin(_session);
    }

    [RelayCommand]
    private async Task ChangePasswordAsync()
    {
        const string title = "비밀번호 변경";
        const int minLength = 10; // the server checks it too
        var expired = false;
        var current = _dialogs.PromptPassword(title, "현재 비밀번호", async entered =>
        {
            if (entered.Length == 0) return "현재 비밀번호를 입력하세요.";
            try { await _session.Api.SendAsync(HttpMethod.Post, "api/auth/verify-password", new { password = entered }); }
            catch (ApiException ex)
            {
                expired = ex.StatusCode == System.Net.HttpStatusCode.Unauthorized; // back to the login window
                return expired ? null : ex.Message;
            }
            return null;
        });
        if (current == null || expired) return;
        var next = _dialogs.PromptPassword(title, "새 비밀번호 (" + minLength + "자 이상)", entered =>
            Task.FromResult(entered.Length < minLength ? "비밀번호는 " + minLength + "자 이상이어야 합니다." : null));
        if (next == null) return;
        var again = _dialogs.PromptPassword(title, "새 비밀번호 확인", entered =>
            Task.FromResult(entered != next ? "새 비밀번호와 다릅니다. 다시 입력하세요." : null));
        if (again == null) return;
        try
        {
            await _session.Api.SendAsync(HttpMethod.Post, "api/auth/change-password", new { currentPassword = current, newPassword = next });
            _dialogs.Info("비밀번호를 바꿨습니다. 다른 PC에 로그인되어 있던 이 계정은 로그아웃됩니다.", title);
        }
        catch (ApiException ex) { if (ex.StatusCode != System.Net.HttpStatusCode.Unauthorized) _dialogs.Error(ex.Message, title); }
    }

    [RelayCommand]
    private async Task LogoutAsync()
    {
        try { await _session.Api.LogoutAsync(); }
        catch (ApiException) { /* token may already be invalid; local logout proceeds */ }
        LogoutRequested?.Invoke();
    }
}
