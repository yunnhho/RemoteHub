using System.Diagnostics.CodeAnalysis;
using System.Windows;
using RemoteHub.Console.ViewModels;

namespace RemoteHub.Console.Views;

[ExcludeFromCodeCoverage]
public partial class AdminWindow : Window
{
    private readonly AdminViewModel _vm;

    public AdminWindow(AdminViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        Loaded += async (_, _) => await _vm.LoadAllAsync();
        Closed += (_, _) => _vm.Dispose();
    }

    private void OnNewUserPasswordChanged(object sender, RoutedEventArgs e) => _vm.NewUserPassword = NewUserPasswordBox.Password;
    private void OnProtectionChanged(object sender, RoutedEventArgs e) => _vm.ProtectionPassword = ProtectionBox.Password;
}
