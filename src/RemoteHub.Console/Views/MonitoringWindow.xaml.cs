using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using RemoteHub.Console.ViewModels;

namespace RemoteHub.Console.Views;

[ExcludeFromCodeCoverage]
public partial class MonitoringWindow : Window
{
    private readonly MonitoringViewModel _vm;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public MonitoringWindow(MonitoringViewModel vm)
    {
        InitializeComponent();
        ScreenFit.Limit(this);
        DataContext = _vm = vm;
        _timer.Tick += (_, _) => _vm.Tick();
        _timer.Start();
        Closed += (_, _) => { _timer.Stop(); _vm.Dispose(); };
    }

    private void OnTileMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is FrameworkElement { DataContext: MonitoringTile tile }) _vm.OpenCommand.Execute(tile);
    }
}
