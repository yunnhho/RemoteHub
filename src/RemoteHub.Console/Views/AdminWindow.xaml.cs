using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Controls;
using RemoteHub.Console.Models;
using RemoteHub.Console.ViewModels;

namespace RemoteHub.Console.Views;

[ExcludeFromCodeCoverage]
public partial class AdminWindow : Window
{
    private readonly AdminViewModel _vm;

    public AdminWindow(AdminViewModel vm)
    {
        InitializeComponent();
        ScreenFit.Limit(this);
        DataContext = _vm = vm;
        Loaded += async (_, _) => await _vm.LoadAllAsync();
        Closed += (_, _) => _vm.Dispose();
        vm?.PropertyChanged += (_, e) => // emptied after a save (a PasswordBox cannot be data-bound; tests open the window without a view model)
        {
            if (e.PropertyName == nameof(AdminViewModel.NewUserPassword)) Show(NewUserPasswordBox, vm.NewUserPassword);
            if (e.PropertyName == nameof(AdminViewModel.ProtectionPassword)) Show(ProtectionBox, vm.ProtectionPassword);
        };
    }

    /// <summary>Not while typing (the value came from the box): setting it would move the caret.</summary>
    private static void Show(PasswordBox box, string value)
    {
        if (box.Password != value) box.Password = value;
    }

    private void OnNewUserPasswordChanged(object sender, RoutedEventArgs e) => _vm.NewUserPassword = NewUserPasswordBox.Password;

    private void OnGroupPicked(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: DeviceDto d, SelectedItem: NamedItem g } && g.Id != d.GroupId) _vm.EditGroup(d, g.Id);
    }

    private void OnManageGroups(object sender, RoutedEventArgs e) => new GroupWindow { Owner = this, DataContext = _vm }.ShowDialog();

    private void OnProtectionChanged(object sender, RoutedEventArgs e) => _vm.ProtectionPassword = ProtectionBox.Password;
}
