using System.Diagnostics.CodeAnalysis;
using System.Windows;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;
using RemoteHub.Console.Views;
using RemoteHub.Protocol;

namespace RemoteHub.Console;

[ExcludeFromCodeCoverage]
public partial class App : Application, IWindowService
{
    private readonly WpfDialogService _dialogs = new();
    private readonly TransferCloseGuard _closeGuard;
    private AppSession? _session;
    private Window? _loginWindow;

    public App() => _closeGuard = new TransferCloseGuard(_dialogs);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        ShowLogin();
    }

    /// <summary>Last line of defence: log and show instead of crashing the console.</summary>
    private void OnUnhandled(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        System.Diagnostics.Trace.TraceError("Unhandled UI exception: " + e.Exception);
        MessageDialog.Show(WpfDialogService.Owner, "예기치 않은 오류가 발생했습니다: " + e.Exception.Message, "RemoteHub", DialogKind.Error);
        e.Handled = true;
    }

    private void ShowLogin()
    {
        var vm = new LoginViewModel(new SettingsStore());
        var window = new LoginWindow(vm);
        vm.LoggedIn += result => OnLoggedIn(result, window);
        window.Closed += (_, _) => { if (_session == null && _loginWindow == window) Shutdown(); };
        _loginWindow = window;
        window.Show();
    }

    private void OnLoggedIn(LoginResult result, Window loginWindow)
    {
        var session = new AppSession(result.Settings, result.Api, result.Login, result.Role)
        {
            Post = a => Dispatcher.BeginInvoke(a),
        };
        _session = session;
        session.Expired += () => { if (_session == session) ReturnToLogin("세션이 만료되었거나 인증이 거부되었습니다. 다시 로그인하세요."); };
        session.StartControl();

        var mainVm = new MainViewModel(session, _dialogs, this);
        var main = new MainWindow(mainVm);
        mainVm.LogoutRequested += () => ReturnToLogin(null);
        main.Closed += (_, _) => { if (_session == session) { _session = null; LogoutOnExit(session); session.Dispose(); _closeGuard.Off = true; Shutdown(); } };
        _closeGuard.Watch(main, () => Windows.OfType<FileTransferWindow>().Any(w => w.IsTransferring), "프로그램을 닫으시겠습니까?");
        main.Show();
        _loginWindow = null;
        loginWindow.Close();
    }

    /// <summary>Program closing = logout (the token is valid until then). Best effort, 2 s cap: unreachable server or
    /// a crash leaves the token to expire after AdminTokenStore.UnusedTimeout without a console.</summary>
    private static void LogoutOnExit(AppSession session)
    {
        try { Task.Run(() => session.Api.LogoutAsync()).Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { } // ApiException / network errors: nothing more to do while exiting
    }

    private void ReturnToLogin(string? message)
    {
        var old = _session;
        _session = null;
        _closeGuard.Off = true;
        foreach (var w in Windows.OfType<Window>().ToList()) w.Close();
        _closeGuard.Off = false;
        old?.Dispose();
        if (message != null) MessageDialog.Show(null, message, "RemoteHub", DialogKind.Info);
        ShowLogin();
    }

    // ---- IWindowService ----
    private readonly HashSet<string> _viewerDevices = new();

    /// <summary>One remote window per PC: a second one would fight the first for the session.</summary>
    public void OpenViewer(AppSession session, DeviceRow device, SessionMode mode, int monitor)
    {
        if (!_viewerDevices.Add(device.Id))
        {
            _dialogs.Error("'" + device.Name + "' PC는 이미 원격 접속 창이 열려 있습니다.\n열려 있는 창을 사용하세요.", "중복 접속");
            return;
        }
        var window = new ViewerWindow(new ViewerViewModel(session, device, mode, monitor, _dialogs, windows: this));
        window.Closed += (_, _) => _viewerDevices.Remove(device.Id);
        window.Show();
    }

    private readonly SingleWindows _single = new();

    public void OpenFiles(AppSession session, DeviceRow device) =>
        _single.Show("files:" + device.Id, () =>
        {
            var window = new FileTransferWindow(new FileTransferViewModel(session, device, _dialogs));
            _closeGuard.Watch(window, () => window.IsTransferring, "창을 닫으시겠습니까?");
            return window;
        });

    public void OpenTerminal(AppSession session, DeviceRow device) =>
        _single.Show("terminal:" + device.Id, () => new TerminalWindow(new TerminalViewModel(session, device)));

    public void OpenAdmin(AppSession session) =>
        _single.Show("admin", () => new AdminWindow(new AdminViewModel(session, _dialogs)));

    public void OpenMonitoring(AppSession session, System.Collections.ObjectModel.ObservableCollection<DeviceRow> devices) =>
        _single.Show("monitoring", () => new MonitoringWindow(new MonitoringViewModel(session, devices, this, _dialogs)));
}
