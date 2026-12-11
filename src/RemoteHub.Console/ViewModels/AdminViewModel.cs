using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;

namespace RemoteHub.Console.ViewModels;

/// <summary>SV-07 admin window. Core + customers/sites/devices; other tabs live in partial files.</summary>
public sealed partial class AdminViewModel : ObservableObject
{
    private readonly AppSession _session;
    private readonly IDialogService _dialogs;
    private ApiClient Api => _session.Api;

    public ObservableCollection<NamedItem> Customers { get; } = new();
    public ObservableCollection<NamedItem> Sites { get; } = new();
    public ObservableCollection<DeviceDto> Devices { get; } = new();

    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private NamedItem? _selectedCustomer;
    [ObservableProperty] private string _newCustomerName = "";

    [ObservableProperty] private NamedItem? _selectedSite;
    [ObservableProperty] private NamedItem? _newSiteCustomer;
    [ObservableProperty] private string _newSiteName = "";

    [ObservableProperty] private DeviceDto? _selectedDevice;
    [ObservableProperty] private NamedItem? _deviceTargetSite;

    public AdminViewModel(AppSession session, IDialogService dialogs)
    {
        _session = session;
        _dialogs = dialogs;
    }

    public async Task LoadAllAsync()
    {
        await Run(async () =>
        {
            await LoadCustomersAndSitesAsync();
            await LoadDevicesAsync();
            await LoadUsersAsync();
            await LoadCodesAsync();
            await LoadReleasesAsync();
            await SearchAuditAsync();
        });
    }

    /// <summary>Runs an admin action; failures are shown in Korean, never thrown into the UI thread.</summary>
    private async Task Run(Func<Task> work, string? success = null)
    {
        IsBusy = true;
        try
        {
            await work();
            if (success != null) StatusText = success;
        }
        catch (ApiException ex) when (ex.StatusCode != System.Net.HttpStatusCode.Unauthorized)
        {
            StatusText = ex.Message;
            _dialogs.Error(ex.Message, "관리 작업 실패");
        }
        catch (ApiException) { /* 401: AppSession returns to the login window */ }
        finally { IsBusy = false; }
    }

    // ---- customers & sites ----
    private async Task LoadCustomersAndSitesAsync()
    {
        var customers = await Api.GetAsync<List<NamedItem>>("api/admin/customers");
        var sites = await Api.GetAsync<List<NamedItem>>("api/admin/sites");
        Replace(Customers, customers);
        Replace(Sites, sites);
        var names = customers.ToDictionary(c => c.Id, c => c.Name);
        foreach (var s in sites) s.CustomerName = names.GetValueOrDefault(s.CustomerId, "");
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    [RelayCommand]
    private Task AddCustomerAsync() => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(NewCustomerName)) throw new ApiException(0, "invalid", "고객사 이름을 입력하세요.");
        await Api.SendAsync(HttpMethod.Post, "api/admin/customers", new { name = NewCustomerName.Trim() });
        NewCustomerName = "";
        await LoadCustomersAndSitesAsync();
    }, "고객사를 추가했습니다.");

    [RelayCommand]
    private Task RenameCustomerAsync() => Run(async () =>
    {
        var c = SelectedCustomer ?? throw new ApiException(0, "invalid", "고객사를 선택하세요.");
        var name = _dialogs.Prompt("고객사 이름 변경", "새 이름", c.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        await Api.SendAsync(HttpMethod.Put, "api/admin/customers/" + Uri.EscapeDataString(c.Id), new { name = name.Trim() });
        await LoadCustomersAndSitesAsync();
    }, "고객사 이름을 변경했습니다.");

    [RelayCommand]
    private Task DeleteCustomerAsync() => Run(async () =>
    {
        var c = SelectedCustomer ?? throw new ApiException(0, "invalid", "고객사를 선택하세요.");
        if (!_dialogs.Confirm("고객사 '" + c.Name + "'을(를) 삭제하시겠습니까?", "삭제")) return;
        await Api.SendAsync(HttpMethod.Delete, "api/admin/customers/" + Uri.EscapeDataString(c.Id), null);
        await LoadCustomersAndSitesAsync();
    }, "고객사를 삭제했습니다.");

    [RelayCommand]
    private Task AddSiteAsync() => Run(async () =>
    {
        if (NewSiteCustomer == null || string.IsNullOrWhiteSpace(NewSiteName))
            throw new ApiException(0, "invalid", "고객사를 선택하고 사이트 이름을 입력하세요.");
        await Api.SendAsync(HttpMethod.Post, "api/admin/sites", new { customerId = Json.IdValue(NewSiteCustomer.Id), name = NewSiteName.Trim() });
        NewSiteName = "";
        await LoadCustomersAndSitesAsync();
    }, "사이트를 추가했습니다.");

    [RelayCommand]
    private Task RenameSiteAsync() => Run(async () =>
    {
        var s = SelectedSite ?? throw new ApiException(0, "invalid", "사이트를 선택하세요.");
        var name = _dialogs.Prompt("사이트 이름 변경", "새 이름", s.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        await Api.SendAsync(HttpMethod.Put, "api/admin/sites/" + Uri.EscapeDataString(s.Id), new { customerId = Json.IdValue(s.CustomerId), name = name.Trim() });
        await LoadCustomersAndSitesAsync();
    }, "사이트 이름을 변경했습니다.");

    [RelayCommand]
    private Task DeleteSiteAsync() => Run(async () =>
    {
        var s = SelectedSite ?? throw new ApiException(0, "invalid", "사이트를 선택하세요.");
        if (!_dialogs.Confirm("사이트 '" + s.Name + "'을(를) 삭제하시겠습니까?", "삭제")) return;
        await Api.SendAsync(HttpMethod.Delete, "api/admin/sites/" + Uri.EscapeDataString(s.Id), null);
        await LoadCustomersAndSitesAsync();
    }, "사이트를 삭제했습니다.");

    // ---- devices ----
    private async Task LoadDevicesAsync() => Replace(Devices, await Api.GetDevicesAsync());

    [RelayCommand]
    private Task RefreshDevicesAsync() => Run(LoadDevicesAsync);

    private Task SaveDeviceAsync(DeviceDto d, string name, string siteId, string line) =>
        Api.SendAsync(HttpMethod.Put, "api/admin/devices/" + Uri.EscapeDataString(d.Id),
            new { name, siteId = Json.IdValue(siteId), line });

    [RelayCommand]
    private Task RenameDeviceAsync() => Run(async () =>
    {
        var d = SelectedDevice ?? throw new ApiException(0, "invalid", "장비를 선택하세요.");
        var name = _dialogs.Prompt("장비 이름 변경", "새 이름", d.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        await SaveDeviceAsync(d, name.Trim(), d.SiteId, d.Line ?? "");
        await LoadDevicesAsync();
    }, "장비 이름을 변경했습니다.");

    [RelayCommand]
    private Task SetDeviceLineAsync() => Run(async () =>
    {
        var d = SelectedDevice ?? throw new ApiException(0, "invalid", "장비를 선택하세요.");
        var line = _dialogs.Prompt("라인 지정", "라인 이름 (비우면 해제)", d.Line ?? "");
        if (line == null) return;
        await SaveDeviceAsync(d, d.Name, d.SiteId, line.Trim());
        await LoadDevicesAsync();
    }, "라인을 변경했습니다.");

    [RelayCommand]
    private Task MoveDeviceAsync() => Run(async () =>
    {
        var d = SelectedDevice ?? throw new ApiException(0, "invalid", "장비를 선택하세요.");
        var site = DeviceTargetSite ?? throw new ApiException(0, "invalid", "이동할 사이트를 선택하세요.");
        await SaveDeviceAsync(d, d.Name, site.Id, d.Line ?? "");
        await LoadDevicesAsync();
    }, "장비를 이동했습니다.");

    [RelayCommand]
    private Task RevokeDeviceAsync() => Run(async () =>
    {
        var d = SelectedDevice ?? throw new ApiException(0, "invalid", "장비를 선택하세요.");
        if (!_dialogs.Confirm("'" + d.Name + "' 장비의 인증을 폐기하고 연결을 끊습니다. 계속하시겠습니까?", "인증 폐기")) return;
        await Api.SendAsync(HttpMethod.Post, "api/admin/devices/" + Uri.EscapeDataString(d.Id) + "/revoke", null);
        await LoadDevicesAsync();
    }, "장비 인증을 폐기했습니다.");

    /// <summary>After a legitimate mainboard replacement (or once the clone is dealt with): the next PC to connect is pinned.</summary>
    [RelayCommand]
    private Task ResetHardwareAsync() => Run(async () =>
    {
        var d = SelectedDevice ?? throw new ApiException(0, "invalid", "장비를 선택하세요.");
        if (!_dialogs.Confirm("'" + d.Name + "' 장비에 등록된 하드웨어 식별값을 지웁니다. 다음에 접속하는 PC가 새로 등록됩니다.\n"
                + "복제된 PC가 있다면 먼저 그 PC를 끄거나 Agent를 제거하세요(같은 토큰이라 인증 폐기는 두 PC 모두 끊김). 계속하시겠습니까?", "하드웨어 초기화")) return;
        await Api.SendAsync(HttpMethod.Post, "api/admin/devices/" + Uri.EscapeDataString(d.Id) + "/reset-hardware", null);
        await LoadDevicesAsync();
    }, "하드웨어 식별값을 초기화했습니다.");

    [RelayCommand]
    private Task DeleteDeviceAsync() => Run(async () =>
    {
        var d = SelectedDevice ?? throw new ApiException(0, "invalid", "장비를 선택하세요.");
        if (!_dialogs.Confirm("'" + d.Name + "' 장비를 삭제하시겠습니까?", "삭제")) return;
        await Api.SendAsync(HttpMethod.Delete, "api/admin/devices/" + Uri.EscapeDataString(d.Id), null);
        await LoadDevicesAsync();
    }, "장비를 삭제했습니다.");
}
