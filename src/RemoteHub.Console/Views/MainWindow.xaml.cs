using System.Diagnostics.CodeAnalysis;
using System.Windows;
using RemoteHub.Console.ViewModels;

namespace RemoteHub.Console.Views;

[ExcludeFromCodeCoverage]
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        ScreenFit.Limit(this);
        DataContext = _vm = vm;
        Loaded += async (_, _) => await _vm.LoadAsync();
    }

    private void OnTreeSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        _vm.SelectTreeNode(e.NewValue as TreeNodeVm);
}
