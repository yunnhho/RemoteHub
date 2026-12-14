using System.Collections.ObjectModel;
using Google.Protobuf;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.ViewModels;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Tests;

public sealed class MonitoringTests
{
    private static DeviceRow Dev(string id, string customer, string site, string line, string name, bool online = true, int primary = 0) =>
        new(new DeviceDto
        {
            Id = id, Name = name, CustomerId = customer, CustomerName = "고객 " + customer, SiteId = site, SiteName = site, Line = line,
            Online = online, Permission = "view",
            Monitors = [new MonitorDto { Index = 0, Primary = primary == 0 }, new MonitorDto { Index = 1, Primary = primary == 1 }],
        });

    /// <summary>Customer A: 20 PCs (a00..a19, a05 offline), customer B: 2 PCs.</summary>
    private static async Task<(Harness H, ObservableCollection<DeviceRow> Devices, MonitoringViewModel Vm)> MakeAsync()
    {
        var h = new Harness();
        await h.StartAsync();
        var devices = new ObservableCollection<DeviceRow>();
        for (int i = 19; i >= 0; i--) devices.Add(Dev($"a{i:00}", "A", i < 10 ? "S1" : "S2", "L1", $"PC-{i:00}", online: i != 5));
        devices.Add(Dev("b1", "B", "S9", "L1", "B-PC1"));
        devices.Add(Dev("b2", "B", "S9", "L1", "B-PC2", primary: 1));
        return (h, devices, new MonitoringViewModel(h.Session, devices, h.Windows, h.Dialogs));
    }

    private static List<string> RequestedIds(Harness h) =>
        h.Server.Snapshot().Where(e => e.Type == MsgType.ThumbnailRequest).Select(e => e.Unpack(ThumbnailRequest.Parser).DeviceId).ToList();

    private static ThumbnailResult TwoMonitors(ThumbnailRequest t) => new()
    {
        RequestId = t.RequestId, DeviceId = t.DeviceId,
        Thumbnails =
        {
            new MonitorThumbnail { Index = 0, Width = 1920, Height = 1080, Jpeg = ByteString.CopyFrom(0, 0) },
            new MonitorThumbnail { Index = 1, Width = 1280, Height = 1024, Jpeg = ByteString.CopyFrom(1, 1) },
        },
    };

    [Fact]
    public async Task Customers_come_from_the_device_list_and_pages_hold_nine_sorted_by_site_line_name()
    {
        var (h, _, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;

        vm.Customers.Select(c => c.Name).Should().Equal("고객 A", "고객 B");
        vm.SelectedCustomer = vm.Customers[0];

        vm.PageCount.Should().Be(3);
        vm.Tiles.Select(t => t.Device.Id).Should().Equal("a00", "a01", "a02", "a03", "a04", "a05", "a06", "a07", "a08");
        vm.PageText.Should().Be("1 / 3");
        vm.NextPageCommand.Execute(null);
        vm.NextPageCommand.Execute(null);
        vm.Tiles.Select(t => t.Device.Id).Should().Equal("a18", "a19");
        vm.NextPageCommand.Execute(null);
        vm.PageIndex.Should().Be(0, "next on the last page wraps to the first");
        vm.PrevPageCommand.Execute(null);
        vm.PageIndex.Should().Be(2, "previous on the first page wraps to the last");

        vm.SelectedCustomer = vm.Customers[1];
        vm.PageIndex.Should().Be(0);
        vm.PageCount.Should().Be(1);
        vm.Tiles.Should().HaveCount(2);
    }

    [Fact]
    public async Task Showing_a_page_fetches_thumbnails_of_its_online_pcs_only_and_keeps_the_primary_monitor()
    {
        var (h, _, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;
        h.Server.OnThumbnail = TwoMonitors;

        vm.SelectedCustomer = vm.Customers[1];
        await Harness.WaitUntil(() => vm.Tiles.All(t => t.Jpeg != null));
        vm.Tiles[0].Jpeg.Should().Equal(0, 0);
        vm.Tiles[1].Jpeg.Should().Equal(new byte[] { 1, 1 }, "b2's primary monitor is index 1");
        vm.Tiles[1].Resolution.Should().Be("1280x1024");

        vm.SelectedCustomer = vm.Customers[0];
        await Harness.WaitUntil(() => RequestedIds(h).Count == 10);
        RequestedIds(h).Skip(2).Should().BeEquivalentTo(new[] { "a00", "a01", "a02", "a03", "a04", "a06", "a07", "a08" }, "offline a05 is skipped");
        vm.Tiles.Single(t => t.Device.Id == "a05").Jpeg.Should().BeNull();
    }

    [Fact]
    public async Task Ticks_refresh_the_page_at_the_chosen_interval_and_auto_rotate_only_when_enabled()
    {
        var (h, _, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;
        vm.SelectedCustomer = vm.Customers[1];
        await Harness.WaitUntil(() => RequestedIds(h).Count == 2);

        vm.RefreshSeconds = 10;
        for (int i = 0; i < 9; i++) vm.Tick();
        RequestedIds(h).Should().HaveCount(2);
        vm.Tick();
        await Harness.WaitUntil(() => RequestedIds(h).Count == 4);

        vm.SelectedCustomer = vm.Customers[0];
        for (int i = 0; i < 60; i++) vm.Tick();
        vm.PageIndex.Should().Be(0, "auto rotate is off by default");

        vm.AutoRotate = true;
        vm.RotateSeconds = 15;
        for (int i = 0; i < 15; i++) vm.Tick();
        vm.PageIndex.Should().Be(1);
        for (int i = 0; i < 30; i++) vm.Tick();
        vm.PageIndex.Should().Be(0, "wraps around");
    }

    [Fact]
    public async Task Returning_to_a_page_shows_cached_images_at_once_and_errors_show_on_the_tile()
    {
        var (h, _, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;
        vm.SelectedCustomer = vm.Customers[1];
        await Harness.WaitUntil(() => vm.Tiles.All(t => t.Jpeg != null));

        h.Server.ThumbnailError = true;
        vm.SelectedCustomer = vm.Customers[0];
        vm.SelectedCustomer = vm.Customers[1];
        vm.Tiles.Should().OnlyContain(t => t.Jpeg != null, "cached images are shown before the new request answers");
        await Harness.WaitUntil(() => vm.Tiles.All(t => t.ErrorText.Length > 0));
        vm.Tiles[0].ErrorText.Should().Contain("응답하지");
        vm.Tiles[0].Jpeg.Should().NotBeNull("a failed refresh keeps the last image");
    }

    [Fact]
    public async Task Device_list_changes_reach_the_pages()
    {
        var (h, devices, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;
        vm.SelectedCustomer = vm.Customers[1];

        devices.Add(Dev("b0", "B", "S9", "L1", "B-PC0"));
        vm.Tiles.Select(t => t.Device.Id).Should().Equal("b0", "b1", "b2");
        devices.Add(Dev("c1", "C", "S1", "L1", "C-PC1"));
        vm.Customers.Select(c => c.Name).Should().Equal("고객 A", "고객 B", "고객 C");
        vm.SelectedCustomer!.Id.Should().Be("B", "the selection survives the customer list update");

        devices.First(d => d.Id == "b1").Online = false;
        await Harness.WaitUntil(() => RequestedIds(h).Count >= 2);
        var before = RequestedIds(h).Count;
        await vm.RefreshPageAsync();
        RequestedIds(h).Skip(before).Should().BeEquivalentTo(new[] { "b0", "b2" });
    }

    [Fact]
    public async Task Opening_a_tile_starts_a_view_session_on_the_primary_monitor_and_refuses_offline_pcs()
    {
        var (h, _, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;
        vm.SelectedCustomer = vm.Customers[1];
        vm.OpenCommand.Execute(vm.Tiles[1]);
        h.Windows.Viewers.Should().Equal(("b2", SessionMode.View, 1));

        vm.SelectedCustomer = vm.Customers[0];
        vm.OpenCommand.Execute(vm.Tiles.Single(t => t.Device.Id == "a05"));
        h.Windows.Viewers.Should().HaveCount(1);
        h.Dialogs.Errors.Should().ContainSingle().Which.Should().Contain("오프라인");
    }
}
