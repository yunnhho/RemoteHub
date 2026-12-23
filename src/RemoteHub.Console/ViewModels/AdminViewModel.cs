using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Protocol;

namespace RemoteHub.Console.ViewModels;

/// <summary>SV-07 admin window. Core + groups ("customers" on the server) and devices; other tabs live in partial files.</summary>
public sealed partial class AdminViewModel : ObservableObject, IDisposable
{
    private readonly AppSession _session;
    private readonly IDialogService _dialogs;
    private ApiClient Api => _session.Api;

    public ObservableCollection<NamedItem> Customers { get; } = new();
    /// <summary><see cref="NamedItem.NoGroup"/> and the groups: what a PC, an enroll code or a control permission can be set to.</summary>
    public ObservableCollection<NamedItem> GroupChoices { get; } = new() { NamedItem.NoGroup };
    public ObservableCollection<DeviceDto> Devices { get; } = new();

    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private NamedItem? _selectedCustomer;
    [ObservableProperty] private string _newCustomerName = "";

    [ObservableProperty] private DeviceDto? _selectedDevice;
    /// <summary>A group was picked in the list and is not saved yet.</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveGroupsCommand))] private bool _hasGroupEdits;

    public AdminViewModel(AppSession session, IDialogService dialogs)
    {
        _session = session;
        _dialogs = dialogs;
        session.Control.DeviceStatusReceived += OnDeviceStatus;
    }

    public void Dispose() => _session.Control.DeviceStatusReceived -= OnDeviceStatus;

    // ---- live updates ----
    private bool _reloading, _reloadAgain; // UI thread only

    private void OnDeviceStatus(DeviceStatus s) => _session.Post(() => _ = OnDeviceStatusAsync(s));

    /// <summary>
    /// A PC was enrolled, deleted, renamed, moved to another group, went on/offline, was updated or failed to: reload the device and code lists. Heartbeats of PCs shown correctly
    /// cost nothing. Nobody asked for this reload, so a failure goes to the status bar, not to a dialog.
    /// </summary>
    public async Task OnDeviceStatusAsync(DeviceStatus s)
    {
        var row = Devices.FirstOrDefault(d => d.Id == s.DeviceId);
        if (row == null ? s.Removed : !s.Removed && row.Online == s.Online && (!s.HasCustomerId || s.CustomerId == row.CustomerId)
            && (!s.HasName || s.Name == row.Name) && SameUpdate(row, s.LastHeartbeat)) return;
        _reloadAgain = true;
        if (_reloading) return; // the running reload goes round once more
        _reloading = true;
        try
        {
            while (_reloadAgain)
            {
                _reloadAgain = false;
                await LoadDevicesAsync();
                await LoadCodesAsync();
            }
        }
        catch (Exception ex) when (ex is ApiException or System.Text.Json.JsonException) { StatusText = "목록을 자동으로 갱신하지 못했습니다: " + ex.Message; }
        finally { _reloading = false; }
    }

    private static bool SameUpdate(DeviceDto row, Heartbeat? hb) =>
        hb == null || (hb.AgentVersion.Length == 0 || hb.AgentVersion == row.AgentVersion) && hb.UpdateFailure?.AtUnixMs == row.UpdateFailure?.AtUnixMs
            && (hb.UpdateFailure?.Code ?? 0) == (row.UpdateFailure?.Code ?? 0) && (hb.UpdateFailure?.GaveUp ?? false) == (row.UpdateFailure?.GaveUp ?? false);

    public async Task LoadAllAsync()
    {
        await Run(async () =>
        {
            await LoadCustomersAsync();
            await LoadDevicesAsync();
            await LoadUsersAsync();
            await LoadCodesAsync();
            await LoadReleasesAsync();
            await SearchAuditAsync();
        });
    }

    /// <param name="success">Shown when <paramref name="work"/> returns true; false = the user cancelled, so nothing is claimed.</param>
    private Task Run(Func<Task<bool>> work, string success) =>
        Run(async () => { StatusText = await work() ? success : ""; });

    /// <summary>Runs an admin action; failures are shown in Korean, never thrown into the UI thread.</summary>
    private async Task Run(Func<Task> work)
    {
        IsBusy = true;
        try
        {
            await work();
        }
        catch (ApiException ex) when (ex.StatusCode != System.Net.HttpStatusCode.Unauthorized)
        {
            StatusText = ex.Message;
            _dialogs.Error(ex.Message, "관리 작업 실패");
        }
        catch (ApiException) { /* 401: AppSession returns to the login window */ }
        finally { IsBusy = false; }
    }

    // ---- groups ----
    /// <summary>Refilling the lists empties every dropdown bound to them, so the picks are put back afterwards.</summary>
    private async Task LoadCustomersAsync()
    {
        var groups = await Api.GetAsync<List<NamedItem>>("api/admin/customers");
        var (code, target) = (CodeCustomer?.Id, PermTarget?.Id);
        Replace(Customers, groups);
        Replace(GroupChoices, groups.Prepend(NamedItem.NoGroup));
        CodeCustomer = GroupChoices.FirstOrDefault(g => g.Id == code) ?? NamedItem.NoGroup;
        PermTarget = GroupChoices.FirstOrDefault(g => g.Id == target);
        // Without a deleted group; a renamed one shows its new name.
        ReleaseTarget = ReleaseTarget with { GroupIds = ReleaseTarget.GroupIds.Where(id => GroupChoices.Any(g => g.Id == id)).ToList() };
        ShowDevices(Devices.ToList());
        Replace(Permissions, Permissions.Where(p => GroupChoices.Any(g => g.Id == p.ScopeId)).ToList());
    }

    /// <summary>After a rename or delete: the names are shown in the device, code and release lists too.</summary>
    private async Task ReloadGroupsAsync()
    {
        await LoadCustomersAsync();
        await LoadDevicesAsync();
        await LoadCodesAsync();
        await LoadReleasesAsync();
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    [RelayCommand]
    private Task AddCustomerAsync() => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(NewCustomerName)) throw new ApiException(0, "invalid", "그룹 이름을 입력하세요.");
        await Api.SendAsync(HttpMethod.Post, "api/admin/customers", new { name = NewCustomerName.Trim() });
        NewCustomerName = "";
        await LoadCustomersAsync();
        return true;
    }, "그룹을 추가했습니다.");

    [RelayCommand]
    private Task RenameCustomerAsync() => Run(async () =>
    {
        var c = SelectedCustomer ?? throw new ApiException(0, "invalid", "그룹을 선택하세요.");
        var name = _dialogs.Prompt("그룹 이름 변경", "새 이름", c.Name);
        if (string.IsNullOrWhiteSpace(name)) return false;
        await Api.SendAsync(HttpMethod.Put, "api/admin/customers/" + c.Id, new { name = name.Trim() });
        await ReloadGroupsAsync();
        return true;
    }, "그룹 이름을 변경했습니다.");

    [RelayCommand]
    private Task DeleteCustomerAsync() => Run(async () =>
    {
        var c = SelectedCustomer ?? throw new ApiException(0, "invalid", "그룹을 선택하세요.");
        if (!_dialogs.Confirm("그룹 '" + c.Name + "'을(를) 삭제하시겠습니까?\n그룹에 있던 PC는 '그룹 없음'이 되고, 이 그룹의 제어 권한도 함께 삭제됩니다.", "삭제")) return false;
        await Api.SendAsync(HttpMethod.Delete, "api/admin/customers/" + c.Id, null);
        await ReloadGroupsAsync();
        return true;
    }, "그룹을 삭제했습니다.");

    // ---- devices ----
    private async Task LoadDevicesAsync() => ShowDevices(await Api.GetDevicesAsync());

    /// <summary>Keeps the selected row and the groups picked but not saved yet (unless that group is gone).</summary>
    private void ShowDevices(List<DeviceDto> devices)
    {
        var selected = SelectedDevice?.Id;
        var edits = Devices.Where(d => d.GroupEdited).ToDictionary(d => d.Id, d => d.GroupId);
        foreach (var d in devices)
            d.GroupId = edits.TryGetValue(d.Id, out var g) && GroupChoices.Any(c => c.Id == g) ? g : d.CustomerId;
        Replace(Devices, devices);
        SelectedDevice = Devices.FirstOrDefault(d => d.Id == selected);
        HasGroupEdits = Devices.Any(d => d.GroupEdited);
        ShowRollouts();
    }

    /// <summary>From the dropdown in the list; sent by <see cref="SaveGroupsAsync"/>.</summary>
    public void EditGroup(DeviceDto d, int groupId)
    {
        d.GroupId = groupId;
        HasGroupEdits = Devices.Any(x => x.GroupEdited);
    }

    [RelayCommand(CanExecute = nameof(HasGroupEdits))]
    private Task SaveGroupsAsync() => Run(async () =>
    {
        try
        {
            foreach (var d in Devices.Where(d => d.GroupEdited).ToList()) await SaveDeviceAsync(d, d.Name, d.GroupId);
        }
        finally { await LoadDevicesAsync(); } // after a failure the ones not saved stay picked
        return true;
    }, "그룹을 저장했습니다.");

    [RelayCommand]
    private Task RefreshDevicesAsync() => Run(LoadDevicesAsync);

    private Task SaveDeviceAsync(DeviceDto d, string name, int customerId) =>
        Api.SendAsync(HttpMethod.Put, "api/admin/devices/" + Uri.EscapeDataString(d.Id),
            new { name, customerId });

    [RelayCommand]
    private Task RenameDeviceAsync() => Run(async () =>
    {
        var d = SelectedDevice ?? throw new ApiException(0, "invalid", "장비를 선택하세요.");
        var name = _dialogs.Prompt("장비 이름 변경", "새 이름", d.Name);
        if (string.IsNullOrWhiteSpace(name)) return false;
        await SaveDeviceAsync(d, name.Trim(), d.CustomerId);
        await LoadDevicesAsync();
        return true;
    }, "장비 이름을 변경했습니다.");

    private const string ReEnrollText = "되돌리려면 새 등록 코드를 발급해 현장 PC에서 Agent를 다시 등록해야 합니다.";

    [RelayCommand]
    private Task RevokeDeviceAsync() => Run(async () =>
    {
        var d = SelectedDevice ?? throw new ApiException(0, "invalid", "장비를 선택하세요.");
        if (!_dialogs.Confirm("'" + d.Name + "' 장비의 인증을 폐기하고 연결을 끊습니다. 계속하시겠습니까?\n\n" + ReEnrollText, "인증 폐기", defaultNo: true)) return false;
        await Api.SendAsync(HttpMethod.Post, "api/admin/devices/" + Uri.EscapeDataString(d.Id) + "/revoke", null);
        await LoadDevicesAsync();
        return true;
    }, "장비 인증을 폐기했습니다.");

    /// <summary>After a legitimate mainboard replacement (or once the clone is dealt with): the next PC to connect is pinned.</summary>
    [RelayCommand]
    private Task ResetHardwareAsync() => Run(async () =>
    {
        var d = SelectedDevice ?? throw new ApiException(0, "invalid", "장비를 선택하세요.");
        if (!_dialogs.Confirm("'" + d.Name + "' 장비에 등록된 하드웨어 식별값을 지웁니다. 다음에 접속하는 PC가 새로 등록됩니다.\n"
                + "복제된 PC가 있다면 먼저 그 PC를 끄거나 Agent를 제거하세요(같은 토큰이라 인증 폐기는 두 PC 모두 끊김). 계속하시겠습니까?", "하드웨어 초기화")) return false;
        await Api.SendAsync(HttpMethod.Post, "api/admin/devices/" + Uri.EscapeDataString(d.Id) + "/reset-hardware", null);
        await LoadDevicesAsync();
        return true;
    }, "하드웨어 식별값을 초기화했습니다.");

    [RelayCommand]
    private Task DeleteDeviceAsync() => Run(async () =>
    {
        var d = SelectedDevice ?? throw new ApiException(0, "invalid", "장비를 선택하세요.");
        if (!_dialogs.Confirm("'" + d.Name + "' 장비를 삭제하시겠습니까?\n\n" + ReEnrollText, "삭제", defaultNo: true)) return false;
        await Api.SendAsync(HttpMethod.Delete, "api/admin/devices/" + Uri.EscapeDataString(d.Id), null);
        await LoadDevicesAsync();
        return true;
    }, "장비를 삭제했습니다.");
}
