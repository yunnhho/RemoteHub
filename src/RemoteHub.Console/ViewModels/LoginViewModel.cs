using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Services;

namespace RemoteHub.Console.ViewModels;

public sealed record LoginResult(ApiClient Api, ConsoleSettings Settings, string Login, string Role);

public sealed partial class LoginViewModel(SettingsStore store, Func<ConsoleSettings, ApiClient>? apiFactory = null) : ObservableObject
{
    private readonly Func<ConsoleSettings, ApiClient> _apiFactory = apiFactory ?? ApiClient.Create;

    [ObservableProperty] private string _login = "";
    [ObservableProperty] private string _errorMessage = "";
    [ObservableProperty] private bool _isBusy;

    /// <summary>Set by the PasswordBox code-behind (PasswordBox cannot be data-bound).</summary>
    public string Password { get; set; } = "";

    public event Action<LoginResult>? LoggedIn;

    [RelayCommand]
    private async Task LoginAsync()
    {
        ErrorMessage = "";
        if (string.IsNullOrWhiteSpace(Login) || string.IsNullOrEmpty(Password)) { ErrorMessage = "아이디와 비밀번호를 입력하세요."; return; }

        IsBusy = true;
        ApiClient? api = null;
        try
        {
            var settings = store.Load(); // read per attempt: fixing console.json needs no restart
            if (settings.Validate() is { } invalid) { ErrorMessage = invalid; return; }
            api = _apiFactory(settings);
            var r = await api.LoginAsync(Login.Trim(), Password);
            if (string.IsNullOrEmpty(r.Token)) { ErrorMessage = "서버 응답에 인증 토큰이 없습니다."; return; }
            api.Token = r.Token;
            var result = new LoginResult(api, settings, Login.Trim(), r.Role);
            api = null; // ownership moves to the AppSession
            Password = "";
            LoggedIn?.Invoke(result);
        }
        catch (InvalidDataException ex) { ErrorMessage = ex.Message; }
        catch (ApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            ErrorMessage = "아이디 또는 비밀번호가 올바르지 않습니다.";
        }
        catch (ApiException ex) { ErrorMessage = ex.Message; }
        finally
        {
            api?.Dispose();
            IsBusy = false;
        }
    }
}
