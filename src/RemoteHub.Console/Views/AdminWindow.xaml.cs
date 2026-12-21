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
        DataContext = _vm = vm;
        Loaded += async (_, _) => await _vm.LoadAllAsync();
        Closed += (_, _) => _vm.Dispose();
    }

    private void OnNewUserPasswordChanged(object sender, RoutedEventArgs e) => _vm.NewUserPassword = NewUserPasswordBox.Password;
    /// <summary>Deferred: the question must not open while the dropdown still holds the mouse.</summary>
    private void OnRolloutPicked(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: ReleaseDto r, SelectedItem: int percent } && percent != r.RolloutPercent)
            Dispatcher.InvokeAsync(() => _vm.SetRolloutAsync(r, percent));
    }

    private void OnGroupPicked(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: DeviceDto d, SelectedItem: NamedItem g } && g.Id != d.GroupId) _vm.EditGroup(d, g.Id);
    }

    private void OnManageGroups(object sender, RoutedEventArgs e) => new GroupWindow { Owner = this, DataContext = _vm }.ShowDialog();

    private void OnProtectionChanged(object sender, RoutedEventArgs e) => _vm.ProtectionPassword = ProtectionBox.Password;
}
