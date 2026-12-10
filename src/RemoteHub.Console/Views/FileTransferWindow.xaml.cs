using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Input;
using RemoteHub.Console.ViewModels;

namespace RemoteHub.Console.Views;

[ExcludeFromCodeCoverage]
public partial class FileTransferWindow : Window
{
    private readonly FileTransferViewModel _vm;

    public FileTransferWindow(FileTransferViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        Loaded += async (_, _) => await _vm.InitAsync();
        Closed += (_, _) => _vm.Dispose();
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
