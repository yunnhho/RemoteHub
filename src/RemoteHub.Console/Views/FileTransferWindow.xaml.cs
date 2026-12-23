using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Controls;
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

    public FileTransferWindow(FileTransferViewModel vm)
    {
        InitializeComponent();
        ScreenFit.Limit(this);
        DataContext = _vm = vm;
        Loaded += async (_, _) => await _vm.InitAsync();
        Closed += (_, _) =>
        {
            _showProgress.Stop();
            _vm.Dispose();
        };
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(FileTransferViewModel.IsTransferring)) OnTransferringChanged(); };
        _vm.Finished += n => MessageDialog.Notify(n.Message, _vm.Title + " - " + n.Title, n.Failed ? DialogKind.Error : DialogKind.Info);
        _showProgress.Tick += (_, _) => ShowProgress();
    }

    /// <summary>Anything running or waiting: closing the window would stop it.</summary>
    public bool IsTransferring => _vm.IsTransferring;

    private void OnTransferringChanged()
    {
        if (_vm.IsTransferring)
        {
            _showProgress.Start();
            return;
        }
        _showProgress.Stop();
        _progress?.Close();
    }

    /// <summary>Once per run of transfers; when the user hides it, "진행 창" brings it back.</summary>
    private void ShowProgress()
    {
        if (ComponentDispatcher.IsThreadModal) return; // the 덮어쓰기 question is open: try again at the next tick
        _showProgress.Stop();
        if (!_vm.IsTransferring || !IsLoaded || _progress != null) return;
        _progress = new TransferProgressWindow { Owner = this, DataContext = _vm };
        _progress.Closed += (_, _) => _progress = null;
        _progress.Show();
    }

    private void OnShowProgress(object sender, RoutedEventArgs e)
    {
        ShowProgress();
        _progress?.Activate();
    }

    private void OnTransferSelectionChanged(object sender, SelectionChangedEventArgs e) => _vm.OnTransferSelectionChanged();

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
