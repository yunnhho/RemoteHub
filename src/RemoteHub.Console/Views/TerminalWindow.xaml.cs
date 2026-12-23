using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteHub.Console.ViewModels;

namespace RemoteHub.Console.Views;

[ExcludeFromCodeCoverage]
public partial class TerminalWindow : Window
{
    private readonly TerminalViewModel _vm;

    public TerminalWindow(TerminalViewModel vm)
    {
        InitializeComponent();
        ScreenFit.Limit(this);
        DataContext = _vm = vm;
        Loaded += async (_, _) =>
        {
            InputBox.Focus();
            await _vm.InitAsync();
        };
        _vm.ShellExited += Close;
        Closed += (_, _) => _vm.Dispose();
    }

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Up:
            case Key.Down:
                _vm.History(e.Key == Key.Up ? -1 : 1);
                InputBox.CaretIndex = InputBox.Text.Length;
                e.Handled = true;
                break;
        }
    }

    private void OnOutputChanged(object sender, TextChangedEventArgs e) => OutputBox.ScrollToEnd();
}
