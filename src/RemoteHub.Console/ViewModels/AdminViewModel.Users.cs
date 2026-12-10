using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;

namespace RemoteHub.Console.ViewModels;

public sealed partial class AdminViewModel
{
    public static string[] Roles { get; } = { "User", "Admin" };
    public static string[] Scopes { get; } = { "customer", "site" };
    public static string[] Levels { get; } = { "view", "control" };

    public ObservableCollection<UserDto> Users { get; } = new();
    public ObservableCollection<PermissionDto> Permissions { get; } = new();
    public ObservableCollection<NamedItem> PermissionTargets { get; } = new();

    [ObservableProperty] private UserDto? _selectedUser;
    [ObservableProperty] private string _newUserLogin = "";
    [ObservableProperty] private string _newUserRole = "User";
    [ObservableProperty] private PermissionDto? _selectedPermission;
    [ObservableProperty] private string _permScope = "site";
    [ObservableProperty] private NamedItem? _permTarget;
    [ObservableProperty] private string _permLevel = "view";

    /// <summary>Set from the PasswordBox code-behind.</summary>
    public string NewUserPassword { get; set; } = "";

    private async Task LoadUsersAsync() => Replace(Users, await Api.GetAsync<List<UserDto>>("api/admin/users"));

    private static string UserPath(UserDto u, string suffix = "") => "api/admin/users/" + Uri.EscapeDataString(u.Id) + suffix;

    private UserDto RequireUser() => SelectedUser ?? throw new ApiException(0, "invalid", "계정을 선택하세요.");

    partial void OnSelectedUserChanged(UserDto? value) => _ = LoadPermissionsAsync(value);
    partial void OnPermScopeChanged(string value) => RefreshPermissionTargets();

    private void RefreshPermissionTargets()
    {
        Replace(PermissionTargets, PermScope == "customer" ? Customers : Sites);
        PermTarget = PermissionTargets.FirstOrDefault();
    }

    private Task LoadPermissionsAsync(UserDto? u)
    {
        Permissions.Clear();
        if (u == null) return Task.CompletedTask;
        RefreshPermissionTargets();
        return Run(async () => Replace(Permissions, await Api.GetAsync<List<PermissionDto>>(UserPath(u, "/permissions"))));
    }

    [RelayCommand]
    private Task RefreshUsersAsync() => Run(LoadUsersAsync);

    [RelayCommand]
    private Task CreateUserAsync() => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(NewUserLogin) || string.IsNullOrEmpty(NewUserPassword))
            throw new ApiException(0, "invalid", "아이디와 초기 비밀번호를 입력하세요.");
        await Api.SendAsync(HttpMethod.Post, "api/admin/users", new { login = NewUserLogin.Trim(), password = NewUserPassword, role = NewUserRole });
        NewUserLogin = "";
        NewUserPassword = "";
        await LoadUsersAsync();
    }, "계정을 만들었습니다. 첫 로그인 시 비밀번호 변경과 TOTP 등록이 필요합니다.");

    private Task UpdateUserAsync(string role, bool disabled, string message) => Run(async () =>
    {
        var u = RequireUser();
        await Api.SendAsync(HttpMethod.Put, UserPath(u), new { role, disabled });
        await LoadUsersAsync();
    }, message);

    [RelayCommand]
    private Task ToggleRoleAsync()
    {
        var u = SelectedUser;
        return u == null ? Run(() => throw new ApiException(0, "invalid", "계정을 선택하세요."))
            : UpdateUserAsync(u.Role == "Admin" ? "User" : "Admin", u.Disabled, "역할을 변경했습니다.");
    }

    [RelayCommand]
    private Task ToggleDisabledAsync()
    {
        var u = SelectedUser;
        return u == null ? Run(() => throw new ApiException(0, "invalid", "계정을 선택하세요."))
            : UpdateUserAsync(u.Role, !u.Disabled, u.Disabled ? "계정을 활성화했습니다." : "계정을 비활성화했습니다.");
    }

    [RelayCommand]
    private Task ResetPasswordAsync() => Run(async () =>
    {
        var u = RequireUser();
        var pw = _dialogs.Prompt("비밀번호 초기화", "새 임시 비밀번호 (다음 로그인 시 변경 강제)", "", true);
        if (string.IsNullOrEmpty(pw)) return;
        await Api.SendAsync(HttpMethod.Post, UserPath(u, "/reset-password"), new { newPassword = pw });
    }, "비밀번호를 초기화했습니다.");

    [RelayCommand]
    private Task ResetTotpAsync() => Run(async () =>
    {
        var u = RequireUser();
        if (!_dialogs.Confirm("'" + u.Login + "'의 TOTP를 초기화합니다. 다음 로그인 시 다시 등록해야 합니다.", "TOTP 초기화")) return;
        await Api.SendAsync(HttpMethod.Post, UserPath(u, "/reset-totp"), null);
    }, "TOTP를 초기화했습니다.");

    [RelayCommand]
    private Task UnlockUserAsync() => Run(async () =>
    {
        await Api.SendAsync(HttpMethod.Post, UserPath(RequireUser(), "/unlock"), null);
        await LoadUsersAsync();
    }, "잠금을 해제했습니다.");

    // ---- permissions ----
    [RelayCommand]
    private void AddPermission()
    {
        if (PermTarget == null) { StatusText = "권한을 부여할 대상을 선택하세요."; return; }
        var existing = Permissions.FirstOrDefault(p => p.Scope == PermScope && p.ScopeId == PermTarget.Id);
        if (existing != null) Permissions.Remove(existing);
        Permissions.Add(new PermissionDto { Scope = PermScope, ScopeId = PermTarget.Id, Level = PermLevel });
    }

    [RelayCommand]
    private void RemovePermission()
    {
        if (SelectedPermission != null) Permissions.Remove(SelectedPermission);
    }

    [RelayCommand]
    private Task SavePermissionsAsync() => Run(async () =>
    {
        var u = RequireUser();
        var body = Permissions.Select(p => new { scope = p.Scope, scopeId = Json.IdValue(p.ScopeId), level = p.Level }).ToList();
        await Api.SendAsync(HttpMethod.Put, UserPath(u, "/permissions"), body);
    }, "권한을 저장했습니다.");

    public string DescribeTarget(PermissionDto p)
    {
        var list = p.Scope == "customer" ? Customers : Sites;
        return list.FirstOrDefault(x => x.Id == p.ScopeId)?.Name ?? p.ScopeId;
    }
}
