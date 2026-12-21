using System.Diagnostics.CodeAnalysis;
using System.Windows;

namespace RemoteHub.Console.Views;

/// <summary>Progress of the running transfer. Closing it only hides it; the transfer goes on.</summary>
[ExcludeFromCodeCoverage]
public partial class TransferProgressWindow : Window
{
    public TransferProgressWindow() => InitializeComponent();

    private void OnHide(object sender, RoutedEventArgs e) => Close();
}
