using System.Diagnostics.CodeAnalysis;
using System.Windows;
using RemoteHub.Console.ViewModels;

namespace RemoteHub.Console.Views;

[ExcludeFromCodeCoverage]
public partial class LoginWindow : Window
{
    private readonly LoginViewModel _vm;

    public LoginWindow(LoginViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        Loaded += (_, _) => LoginBox.Focus();
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e) => _vm.Password = PasswordBox.Password;

    private void OnNewPasswordChanged(object sender, RoutedEventArgs e)
    {
        _vm.NewPassword = NewPasswordBox.Password;
        _vm.ConfirmPassword = ConfirmPasswordBox.Password;
    }
}
