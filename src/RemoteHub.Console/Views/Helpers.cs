using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;

namespace RemoteHub.Console.Views;

[ExcludeFromCodeCoverage]
public sealed class BytesToImageConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not byte[] { Length: > 0 } bytes) return null;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = new MemoryStream(bytes);
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException) { return null; }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

[ExcludeFromCodeCoverage]
public sealed class OnlineTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? "● 온라인" : "○ 오프라인";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

[ExcludeFromCodeCoverage]
public sealed class PermissionLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => AdminViewModel.Label(value as string ?? "");

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>[PermissionDto, AdminViewModel] → name of the customer or site.</summary>
[ExcludeFromCodeCoverage]
public sealed class PermissionTargetConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [PermissionDto p, AdminViewModel vm] ? vm.DescribeTarget(p) : "";

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

[ExcludeFromCodeCoverage]
public sealed class WpfDialogService : IDialogService
{
    private static Window? Owner => Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);

    public bool Confirm(string message, string title) =>
        Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    public void Info(string message, string title = "RemoteHub") => Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
    public void Error(string message, string title = "오류") => Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);

    private static MessageBoxResult Show(string m, string t, MessageBoxButton b, MessageBoxImage i) =>
        Owner is { } o ? MessageBox.Show(o, m, t, b, i) : MessageBox.Show(m, t, b, i);

    public string? Prompt(string title, string label, string defaultValue = "", bool isPassword = false) =>
        PromptDialog.Ask(Owner, title, label, defaultValue, isPassword);

    public string[]? PickFiles()
    {
        var d = new OpenFileDialog { Multiselect = true };
        return d.ShowDialog(Owner) == true ? d.FileNames : null;
    }

    public string? PickFolder()
    {
        var d = new OpenFolderDialog();
        return d.ShowDialog(Owner) == true ? d.FolderName : null;
    }

    public void CopyText(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { Error("클립보드를 사용할 수 없습니다. 다시 시도하세요."); }
    }
}

/// <summary>Tiny single-input dialog built in code (no XAML needed).</summary>
[ExcludeFromCodeCoverage]
public sealed class PromptDialog : Window
{
    private readonly TextBox? _text;
    private readonly PasswordBox? _password;

    private PromptDialog(string title, string label, string defaultValue, bool isPassword)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap });
        if (isPassword) { _password = new PasswordBox { Margin = new Thickness(2) }; panel.Children.Add(_password); }
        else { _text = new TextBox { Text = defaultValue, Margin = new Thickness(2) }; panel.Children.Add(_text); }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var ok = new Button { Content = "확인", IsDefault = true, MinWidth = 70 };
        var cancel = new Button { Content = "취소", IsCancel = true, MinWidth = 70 };
        ok.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => { (_text as UIElement ?? _password)!.Focus(); _text?.SelectAll(); };
    }

    public static string? Ask(Window? owner, string title, string label, string defaultValue, bool isPassword)
    {
        var d = new PromptDialog(title, label, defaultValue, isPassword) { Owner = owner };
        return d.ShowDialog() == true ? (d._text?.Text ?? d._password!.Password) : null;
    }
}
