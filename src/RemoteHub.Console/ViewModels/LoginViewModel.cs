using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;

namespace RemoteHub.Console.ViewModels;

public enum LoginStep { Credentials, TotpSetup, ChangePassword }

public sealed record LoginResult(ApiClient Api, ConsoleSettings Settings, string Login, string Role);

public sealed partial class LoginViewModel : ObservableObject
{
    private readonly SettingsStore _store;
    private readonly Func<ConsoleSettings, ApiClient> _apiFactory;
    private ApiClient? _api;
    private ConsoleSettings _settings = new();
    private string? _pendingToken;
    private bool _mustChangePassword;
    private string _role = "User";

    [ObservableProperty] private string _serverUrl;
    [ObservableProperty] private string _certPin;
    [ObservableProperty] private string _login = "";
    [ObservableProperty] private string _totpCode = "";
    [ObservableProperty] private string _newPassword = "";
    [ObservableProperty] private string _confirmPassword = "";
    [ObservableProperty] private string _errorMessage = "";
    [ObservableProperty] private string _totpSetupUri = "";
    [ObservableProperty] private string _totpSecret = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private LoginStep _step = LoginStep.Credentials;

    /// <summary>Set by the PasswordBox code-behind (PasswordBox cannot be data-bound).</summary>
    public string Password { get; set; } = "";

    public event Action<LoginResult>? LoggedIn;

    public LoginViewModel(SettingsStore store, Func<ConsoleSettings, ApiClient>? apiFactory = null)
    {
        _store = store;
        _apiFactory = apiFactory ?? ApiClient.Create;
        var s = store.Load();
        _serverUrl = s.ServerUrl;
        _certPin = s.CertPin;
    }

    public bool IsCredentialsStep => Step == LoginStep.Credentials;
    public bool IsTotpSetupStep => Step == LoginStep.TotpSetup;
    public bool IsChangePasswordStep => Step == LoginStep.ChangePassword;

    partial void OnStepChanged(LoginStep value)
    {
        OnPropertyChanged(nameof(IsCredentialsStep));
        OnPropertyChanged(nameof(IsTotpSetupStep));
        OnPropertyChanged(nameof(IsChangePasswordStep));
    }

    [RelayCommand]
    private async Task LoginAsync()
    {
        ErrorMessage = "";
        if (string.IsNullOrWhiteSpace(Login) || string.IsNullOrEmpty(Password)) { ErrorMessage = "아이디와 비밀번호를 입력하세요."; return; }
        _settings = new ConsoleSettings { ServerUrl = ServerUrl.Trim(), CertPin = CertPin };
        var invalid = _settings.Validate();
        if (invalid != null) { ErrorMessage = invalid; return; }

        await RunAsync(async () =>
        {
            _store.Save(_settings);
            _api?.Dispose();
            _api = _apiFactory(_settings);
            try
            {
                var r = await _api.LoginAsync(Login.Trim(), Password, TotpCode);
                _mustChangePassword = r.MustChangePassword;
                _role = r.Role;
                if (r.TotpSetupRequired && !string.IsNullOrEmpty(r.PendingToken))
                {
                    _pendingToken = r.PendingToken;
                    TotpSetupUri = r.TotpSetupUri ?? "";
                    TotpSecret = OtpAuth.GetSecret(r.TotpSetupUri) ?? "";
                    TotpCode = "";
                    Step = LoginStep.TotpSetup;
                }
                else if (!string.IsNullOrEmpty(r.Token)) AfterToken(r.Token);
                else ErrorMessage = "서버 응답에 인증 토큰이 없습니다.";
            }
            catch (ApiException ex) when (ex.Code == "totp_required") { ErrorMessage = "TOTP 인증 코드(6자리)를 입력하세요."; }
            catch (ApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized && ex.Code != "locked")
            {
                ErrorMessage = "아이디, 비밀번호 또는 인증 코드가 올바르지 않습니다.";
            }
        });
    }

    [RelayCommand]
    private async Task ConfirmTotpAsync()
    {
        ErrorMessage = "";
        if (string.IsNullOrWhiteSpace(TotpCode)) { ErrorMessage = "인증 앱에 표시된 6자리 코드를 입력하세요."; return; }
        await RunAsync(async () =>
        {
            var r = await _api!.ConfirmTotpAsync(_pendingToken!, TotpCode);
            _role = r.Role;
            _mustChangePassword = r.MustChangePassword;
            AfterToken(r.Token);
        });
    }

    [RelayCommand]
    private async Task ChangePasswordAsync()
    {
        ErrorMessage = "";
        if (string.IsNullOrEmpty(NewPassword)) { ErrorMessage = "새 비밀번호를 입력하세요."; return; }
        if (NewPassword != ConfirmPassword) { ErrorMessage = "새 비밀번호가 서로 일치하지 않습니다."; return; }
        if (NewPassword == Password) { ErrorMessage = "새 비밀번호는 현재 비밀번호와 달라야 합니다."; return; }
        await RunAsync(async () =>
        {
            await _api!.ChangePasswordAsync(Password, NewPassword);
            Complete();
        });
    }

    private void AfterToken(string token)
    {
        _api!.Token = token;
        if (_mustChangePassword) { Step = LoginStep.ChangePassword; ErrorMessage = "비밀번호를 변경해야 계속할 수 있습니다."; }
        else Complete();
    }

    private void Complete()
    {
        var result = new LoginResult(_api!, _settings, Login.Trim(), _role);
        _api = null; // ownership moves to the AppSession
        Password = ""; NewPassword = ""; ConfirmPassword = ""; TotpCode = "";
        Step = LoginStep.Credentials;
        LoggedIn?.Invoke(result);
    }

    [RelayCommand]
    private void Back()
    {
        ErrorMessage = "";
        Step = LoginStep.Credentials;
    }

    private async Task RunAsync(Func<Task> work)
    {
        IsBusy = true;
        try { await work(); }
        catch (ApiException ex) { ErrorMessage = ex.Message; }
        finally { IsBusy = false; }
    }
}
