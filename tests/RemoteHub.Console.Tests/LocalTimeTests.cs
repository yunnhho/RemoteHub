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

    /// <summary>The group dropdown of a row starts at the PC's group, and a pick reaches the view model; only the newest release has a target button.</summary>
    [Fact]
    public void AdminLists_GroupDropdownsAndReleaseTargets() => RunSta(() =>
    {
        using var h = new Harness();
        h.Http.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/admin/customers" => FakeHandler.Json("""[{"id":1,"name":"ACME"},{"id":2,"name":"Beta"}]"""),
            "/api/devices" => FakeHandler.Json("""[{"id":"d1","name":"PC-1","customerId":2,"customerName":"Beta","online":true},{"id":"d2","name":"PC-2","customerId":0}]"""),
            "/api/admin/releases" => FakeHandler.Json("""[{"id":2,"version":"1.0.1","allGroups":false,"groupIds":[0,2]},{"id":1,"version":"1.0.0","allGroups":true,"groupIds":[]}]"""),
            "/api/admin/audit/count" => FakeHandler.Json("""{"total":1234}"""),
            "/api/admin/audit" => FakeHandler.Json("""[{"id":1,"at":"2026-01-01T00:00:00Z","actor":"admin","action":"file.job_end"}]"""),
            _ => FakeHandler.Json("[]"),
        };
        var vm = new ViewModels.AdminViewModel(h.Session, h.Dialogs);
        vm.LoadAllAsync().GetAwaiter().GetResult();
        var root = (System.Windows.FrameworkElement)new AdminWindow(vm).Content;
        root.DataContext = vm;
        var tabs = Descendants(root).OfType<TabControl>().Single();
        List<ComboBox> Combos(string tab)
        {
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, tab));
            root.Measure(new System.Windows.Size(1080, 700));
            root.Arrange(new System.Windows.Rect(0, 0, 1080, 700));
            root.UpdateLayout();
            Snapshot(root, tab);
            return Visuals(root).OfType<DataGrid>().SelectMany(Visuals).OfType<ComboBox>().ToList();
        }

        var groups = Combos("원격PC");
        groups.Select(c => ((NamedItem)c.SelectedItem).Name).Should().Equal("Beta", "그룹 없음");
        vm.HasGroupEdits.Should().BeFalse("showing the list is no edit");
        groups[1].SelectedIndex = 1;
        (vm.Devices[1].GroupId, vm.HasGroupEdits).Should().Be((1, true));
        vm.RefreshDevicesCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Combos("원격PC").Select(c => ((NamedItem)c.SelectedItem).Name).Should().Equal("Beta", "ACME");

        Combos("릴리스");
        var targets = Visuals(root).OfType<DataGrid>().SelectMany(Visuals).OfType<Button>().Where(b => b.Name == "Pick").ToList();
        targets.Select(b => (((DockPanel)b.Parent).Children.OfType<TextBlock>().Single().Text, b.Visibility)).Should()
            .Equal(("그룹 없음, Beta", System.Windows.Visibility.Visible), ("전체", System.Windows.Visibility.Collapsed));
        targets[0].Command.Should().BeSameAs(vm.ChangeTargetCommand);
        targets[0].CommandParameter.Should().BeSameAs(vm.Releases[0]);
        var stops = Visuals(root).OfType<DataGrid>().SelectMany(Visuals).OfType<Button>().Where(b => b.Name == "Stop").ToList();
        stops.Select(b => b.Visibility).Should().Equal(System.Windows.Visibility.Collapsed, System.Windows.Visibility.Visible);
        stops[1].Command.Should().BeSameAs(vm.StopReleaseCommand);
        stops[1].CommandParameter.Should().BeSameAs(vm.Releases[1]);
        var dialog = (System.Windows.FrameworkElement)new ReleaseTargetDialog(vm.GroupChoices.ToList(), vm.Releases[0].Target).Content;
        dialog.Measure(new System.Windows.Size(440, 500));
        dialog.Arrange(new System.Windows.Rect(0, 0, 440, dialog.DesiredSize.Height));
        dialog.UpdateLayout();
        Snapshot(dialog, "배포 대상");
        Visuals(dialog).OfType<CheckBox>().Select(c => c.IsChecked).Should().Equal(false, true, false, true);
        Combos("감사 로그");
        Combos("계정");
        Combos("등록 코드");
    });

    /// <summary>To look at the tabs: set RH_SNAPSHOT_DIR to a folder.</summary>
    private static void Snapshot(System.Windows.FrameworkElement root, string name)
    {
        if (Environment.GetEnvironmentVariable("RH_SNAPSHOT_DIR") is not { Length: > 0 } dir) return;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1080, 700, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(root);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder { Frames = { System.Windows.Media.Imaging.BitmapFrame.Create(bitmap) } };
        using var file = File.Create(Path.Combine(dir, name + ".png"));
        png.Save(file);
    }

    internal static IEnumerable<System.Windows.DependencyObject> Visuals(System.Windows.DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var x in Visuals(child)) yield return x;
        }
    }

    private static string? BoundPath(TextBlock t) => BindingOperations.GetBinding(t, TextBlock.TextProperty)?.Path.Path;

    private static string CellText(System.Windows.DependencyObject window, string header, object row)
    {
        var column = Descendants(window).OfType<DataGrid>().SelectMany(g => g.Columns).OfType<DataGridTextColumn>().Single(c => Equals(c.Header, header));
        var cell = new TextBlock { DataContext = row };
        BindingOperations.SetBinding(cell, TextBlock.TextProperty, column.Binding);
        return cell.Text;
    }

    internal static IEnumerable<object> Descendants(System.Windows.DependencyObject root)
    {
        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(root))
        {
            yield return child;
            if (child is System.Windows.DependencyObject d)
                foreach (var x in Descendants(d)) yield return x;
        }
    }

    /// <summary>WPF windows need an STA thread.</summary>
    internal static void RunSta(Action test)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { test(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
}
