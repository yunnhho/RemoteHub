using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using RemoteHub.Console.ViewModels;

namespace RemoteHub.Console.Views;

[ExcludeFromCodeCoverage]
public partial class FileTransferWindow : Window
{
    private readonly FileTransferViewModel _vm;
    /// <summary>Short transfers finish before this and never open the progress window.</summary>
    private readonly DispatcherTimer _showProgress = new() { Interval = TimeSpan.FromSeconds(1) };
    private TransferProgressWindow? _progress;
    private bool _progressHidden; // hidden by the user: stays away until the running transfers end

    public FileTransferWindow(FileTransferViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        Loaded += async (_, _) => await _vm.InitAsync();
        Closed += (_, _) =>
        {
            _showProgress.Stop();
            _vm.Dispose();
        };
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(FileTransferViewModel.ActiveTransfer)) OnActiveTransferChanged(); };
        _showProgress.Tick += (_, _) => ShowProgress();
    }

    private void OnActiveTransferChanged()
    {
        if (_vm.ActiveTransfer == null)
        {
            _showProgress.Stop();
            _progress?.Close();
            _progressHidden = false;
        }
        else if (_progress != null) _progress.DataContext = _vm.ActiveTransfer;
        else if (!_progressHidden) _showProgress.Start();
    }

    private void ShowProgress()
    {
        if (ComponentDispatcher.IsThreadModal) return; // the 덮어쓰기 question is open: try again at the next tick
        _showProgress.Stop();
        if (_vm.ActiveTransfer == null || !IsLoaded) return;
        _progress = new TransferProgressWindow { Owner = this, DataContext = _vm.ActiveTransfer };
        _progress.Closed += (_, _) =>
        {
            _progress = null;
            _progressHidden = _vm.ActiveTransfer != null;
        };
        _progress.Show();
    }

    private void OnLocalDoubleClick(object sender, MouseButtonEventArgs e) => _vm.OpenLocal(_vm.SelectedLocal);
    private async void OnRemoteDoubleClick(object sender, MouseButtonEventArgs e) => await _vm.OpenRemoteAsync(_vm.SelectedRemote);

    private void OnLocalPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _vm.RefreshLocalCommand.Execute(null);
    }

    private void OnRemotePathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _vm.RefreshRemoteCommand.Execute(null);
    }
}
