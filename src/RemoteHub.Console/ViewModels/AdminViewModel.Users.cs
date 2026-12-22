using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;

namespace RemoteHub.Console.ViewModels;

public sealed partial class AdminViewModel
{
    public static string[] Roles { get; } = { "User", "Admin" };

    public ObservableCollection<UserDto> Users { get; } = new();
    public ObservableCollection<PermissionDto> Permissions { get; } = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEditPermissions)), NotifyPropertyChangedFor(nameof(PermissionHeader))]
    private UserDto? _selectedUser;
    [ObservableProperty] private string _newUserLogin = "";
    [ObservableProperty] private string _newUserRole = "User";
    [ObservableProperty] private PermissionDto? _selectedPermission;
    [ObservableProperty] private NamedItem? _permTarget;

    /// <summary>Set from the PasswordBox code-behind.</summary>
    public string NewUserPassword { get; set; } = "";

    private async Task LoadUsersAsync() => Replace(Users, await Api.GetAsync<List<UserDto>>("api/admin/users"));

    private static string UserPath(UserDto u, string suffix = "") => "api/admin/users/" + u.Id + suffix;

    private UserDto RequireUser() => SelectedUser ?? throw new ApiException(0, "invalid", "계정을 선택하세요.");

    private const string AdminPermissionText = "Admin 계정은 모든 그룹을 제어할 수 있어 권한을 따로 설정하지 않습니다.";

    /// <summary>The permission editor works on one User account. An Admin already controls every group: the server refuses grants for it.</summary>
    public bool CanEditPermissions => SelectedUser is { Role: not "Admin" };
    public string PermissionHeader => SelectedUser == null ? "왼쪽 목록에서 계정을 먼저 선택하세요"
        : "선택한 계정: " + SelectedUser.Login + (CanEditPermissions ? "" : "\n" + AdminPermissionText);

    partial void OnSelectedUserChanged(UserDto? value) => _ = LoadPermissionsAsync(value);

    private Task LoadPermissionsAsync(UserDto? u)
    {
        Permissions.Clear();
        if (u == null) return Task.CompletedTask;
        PermTarget ??= NamedItem.NoGroup;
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
        return true;
    }, "계정을 만들었습니다.");

    private Task UpdateUserAsync(string role, bool disabled, string message) => Run(async () =>
    {
        var u = RequireUser();
        await Api.SendAsync(HttpMethod.Put, UserPath(u), new { role, disabled });
        await LoadUsersAsync();
        return true;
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
        var pw = _dialogs.Prompt("비밀번호 초기화", "새 비밀번호", "", true);
        if (string.IsNullOrEmpty(pw)) return false;
        await Api.SendAsync(HttpMethod.Post, UserPath(u, "/reset-password"), new { newPassword = pw });
        return true;
    }, "비밀번호를 초기화했습니다.");

    [RelayCommand]
    private Task UnlockUserAsync() => Run(async () =>
    {
        await Api.SendAsync(HttpMethod.Post, UserPath(RequireUser(), "/unlock"), null);
        await LoadUsersAsync();
        return true;
    }, "잠금을 해제했습니다.");

    // ---- permissions ----
    [RelayCommand]
    private void AddPermission()
    {
        if (SelectedUser == null) { StatusText = "권한을 부여할 계정을 먼저 선택하세요."; return; }
        if (!CanEditPermissions) { StatusText = AdminPermissionText; return; }
        if (PermTarget == null) { StatusText = "제어 권한을 줄 그룹을 선택하세요."; return; }
        if (Permissions.All(p => p.ScopeId != PermTarget.Id)) Permissions.Add(new PermissionDto { ScopeId = PermTarget.Id });
    }

    [RelayCommand]
    private void RemovePermission()
    {
        if (!CanEditPermissions) { StatusText = AdminPermissionText; return; }
        if (SelectedPermission != null) Permissions.Remove(SelectedPermission);
    }

    [RelayCommand]
    private Task SavePermissionsAsync() => Run(async () =>
    {
        var u = RequireUser();
        var body = Permissions.Select(p => new { scope = p.Scope, scopeId = p.ScopeId, level = p.Level }).ToList();
        await Api.SendAsync(HttpMethod.Put, UserPath(u, "/permissions"), body);
        return true;
    }, "권한을 저장했습니다.");

    public string DescribeTarget(PermissionDto p) =>
        GroupChoices.FirstOrDefault(x => x.Id == p.ScopeId)?.Name ?? p.ScopeId.ToString();
}
