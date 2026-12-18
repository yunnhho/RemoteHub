using System.Windows.Controls;
using System.Windows.Data;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Views;

namespace RemoteHub.Console.Tests;

/// <summary>The server sends UTC; every time on screen must be this PC's local time. Uses the bindings of the real windows.</summary>
public class LocalTimeTests
{
    private static readonly DateTimeOffset Utc = new(2026, 12, 17, 1, 54, 26, TimeSpan.Zero);

    [Fact]
    public void TimeColumns_ShowLocalTime() => RunSta(() =>
    {
        var main = new MainWindow(null!);
        var admin = new AdminWindow(null!);

        LastSeenText(main, new DeviceRow(new DeviceDto { LastSeen = Utc })).Should().Be(Utc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"));
        CellText(admin, "시각", new AuditEntryDto { At = Utc }).Should().Be(Utc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"));
        CellText(admin, "만료", new EnrollCodeDto { ExpiresAt = Utc }).Should().Be(Utc.LocalDateTime.ToString("yyyy-MM-dd HH:mm"));
        CellText(admin, "등록일", new ReleaseDto { CreatedAt = Utc }).Should().Be(Utc.LocalDateTime.ToString("yyyy-MM-dd HH:mm"));
    });

    [Fact]
    public void LastSeen_IsBlank_WhenNeverSeen() => RunSta(() =>
        LastSeenText(new MainWindow(null!), new DeviceRow(new DeviceDto())).Should().BeEmpty());

    /// <summary>마지막 접속 of the main window's detail pane, bound to <paramref name="row"/>.</summary>
    private static string LastSeenText(MainWindow window, DeviceRow row)
    {
        var shown = (TextBlock)window.FindName("LastSeenText");
        var cell = new TextBlock { DataContext = row };
        BindingOperations.SetBinding(cell, TextBlock.TextProperty, BindingOperations.GetBinding(shown, TextBlock.TextProperty));
        return cell.Text;
    }

    /// <summary>The clone warning was lost in a restyle once: it must stay bound in the table and in the detail pane.</summary>
    [Fact]
    public void DeviceWarning_IsShown_InTableAndDetailPane() => RunSta(() =>
    {
        var main = new MainWindow(null!);
        var idColumn = Descendants(main).OfType<DataGrid>().SelectMany(g => g.Columns).OfType<DataGridTemplateColumn>().Single(c => Equals(c.Header, "ID"));
        var cell = idColumn.CellTemplate.LoadContent();
        Descendants(cell).OfType<TextBlock>().Select(BoundPath).Should().Contain("Name").And.Contain("WarningText");
        BoundPath((TextBlock)main.FindName("WarningDetail")).Should().Be("WarningText");
    });

    private static string? BoundPath(TextBlock t) => BindingOperations.GetBinding(t, TextBlock.TextProperty)?.Path.Path;

    private static string CellText(System.Windows.DependencyObject window, string header, object row)
    {
        var column = Descendants(window).OfType<DataGrid>().SelectMany(g => g.Columns).OfType<DataGridTextColumn>().Single(c => Equals(c.Header, header));
        var cell = new TextBlock { DataContext = row };
        BindingOperations.SetBinding(cell, TextBlock.TextProperty, column.Binding);
        return cell.Text;
    }

    private static IEnumerable<object> Descendants(System.Windows.DependencyObject root)
    {
        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(root))
        {
            yield return child;
            if (child is System.Windows.DependencyObject d)
                foreach (var x in Descendants(d)) yield return x;
        }
    }

    /// <summary>WPF windows need an STA thread.</summary>
    private static void RunSta(Action test)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { test(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
}
