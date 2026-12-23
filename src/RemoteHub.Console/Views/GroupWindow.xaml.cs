using System.Diagnostics.CodeAnalysis;
using System.Windows;

namespace RemoteHub.Console.Views;

/// <summary>Add, rename and delete groups. Shares the <see cref="ViewModels.AdminViewModel"/> of the admin window that opens it.</summary>
[ExcludeFromCodeCoverage]
public partial class GroupWindow : Window
{
    public GroupWindow()
    {
        InitializeComponent();
        ScreenFit.Limit(this);
    }
}
