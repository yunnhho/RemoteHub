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

/// <summary>MonitorInfo → "모니터 1 (주) 1920x1080", numbered like the main window.</summary>
public sealed class MonitorNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is RemoteHub.Protocol.MonitorInfo m ? MonitorTile.NameOf(m.Index, m.Primary) + " " + m.Width + "x" + m.Height : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>[PermissionDto, AdminViewModel] → name of the group.</summary>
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
    internal static Window? Owner => Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);

    public bool Confirm(string message, string title, bool defaultNo = false) => MessageDialog.Show(Owner, message, title, DialogKind.Question, defaultNo);

    public (ConflictChoice Choice, bool ForAll) AskConflict(string path, bool several) => ConflictDialog.Ask(Owner, path, several);
    public void Info(string message, string title = "RemoteHub") => MessageDialog.Show(Owner, message, title, DialogKind.Info);
    public void Error(string message, string title = "오류") => MessageDialog.Show(Owner, message, title, DialogKind.Error);

    public string? Prompt(string title, string label, string defaultValue = "", bool isPassword = false) =>
        PromptDialog.Ask(Owner, title, label, defaultValue, isPassword);

    public string? PromptPassword(string title, string label, Func<string, Task<string?>> check) =>
        PromptDialog.Ask(Owner, title, label, "", isPassword: true, check);

    public ReleaseTarget? PickReleaseTarget(IReadOnlyList<NamedItem> groups, ReleaseTarget current) =>
        ReleaseTargetDialog.Ask(Owner, groups, current);

    public string[]? PickFiles(string filter)
    {
        var d = new OpenFileDialog { Multiselect = true, Filter = filter };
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
