using System.Collections.ObjectModel;
using Google.Protobuf;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.ViewModels;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Tests;

public sealed class MonitoringTests
{
    private static DeviceRow Dev(string id, int customer, string name, bool online = true, int primary = 0) =>
        new(new DeviceDto
        {
            Id = id, Name = name, CustomerId = customer, CustomerName = customer == 0 ? "" : "고객 " + customer,
            Online = online, Permission = "view",
            Monitors = [new MonitorDto { Index = 0, Primary = primary == 0 }, new MonitorDto { Index = 1, Primary = primary == 1 }],
        });

    private static List<DeviceRow> Fleet()
    {
        var list = new List<DeviceRow>();
        for (int i = 19; i >= 0; i--) list.Add(Dev($"a{i:00}", 1, $"PC-{i:00}", online: i != 5));
        list.Add(Dev("b1", 2, "B-PC1"));
        list.Add(Dev("b2", 2, "B-PC2", primary: 1));
        return list;
    }

    private static readonly string[] APage1Online = ["a00", "a01", "a02", "a03", "a04", "a06", "a07", "a08"];

    /// <summary>
    /// Customer A: 20 PCs (a00..a19, a05 offline), customer B: 2 PCs. The wall opens on "전체", page 1 (all customer A), and fetches
    /// its 8 online PCs; this waits for those answers so every test starts quiet.
    /// </summary>
    private static async Task<(Harness H, ObservableCollection<DeviceRow> Devices, MonitoringViewModel Vm)> MakeAsync(
        Func<ThumbnailRequest, ThumbnailResult?>? answer = null)
    {
        var h = new Harness();
        await h.StartAsync();
        h.Server.OnThumbnail = answer;
        var devices = new ObservableCollection<DeviceRow>(Fleet());
        var vm = new MonitoringViewModel(h.Session, devices, h.Windows, h.Dialogs);
        await Harness.WaitUntil(() => RequestedIds(h).Count == 8);
        if (answer == null) await Harness.WaitUntil(() => vm.Tiles.Where(t => t.Device.Online).All(t => t.Jpeg != null));
        return (h, devices, vm);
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
    public async Task Opens_on_all_customers_and_pages_hold_nine_sorted_by_name()
    {
        var (h, _, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;

        vm.Customers.Select(c => c.Name).Should().Equal("전체", "고객 1", "고객 2");
        vm.SelectedCustomer.Should().Be(MonitoringViewModel.All);
        RequestedIds(h).Should().BeEquivalentTo(APage1Online, "only the visible page's online PCs; offline a05 is skipped");
        vm.SelectedCustomer = vm.Customers[1];
        vm.PageCount.Should().Be(3);
        vm.Tiles.Select(t => t.Device.Id).Should().Equal("a00", "a01", "a02", "a03", "a04", "a05", "a06", "a07", "a08");
        vm.Tiles.Single(t => t.Device.Id == "a05").Jpeg.Should().BeNull();
        vm.PageText.Should().Be("1 / 3");
        vm.NextPageCommand.Execute(null);
        vm.NextPageCommand.Execute(null);
        vm.Tiles.Select(t => t.Device.Id).Should().Equal("a18", "a19");
        vm.NextPageCommand.Execute(null);
        vm.PageIndex.Should().Be(0, "next on the last page wraps to the first");
        vm.PrevPageCommand.Execute(null);
        vm.PageIndex.Should().Be(2, "previous on the first page wraps to the last");

        vm.SelectedCustomer = vm.Customers[2];
        vm.PageIndex.Should().Be(0);
        vm.PageCount.Should().Be(1);
        vm.Tiles.Should().HaveCount(2);

        vm.SelectedCustomer = vm.Customers[0];                       // 전체: 22 PCs, group then name
        vm.PageCount.Should().Be(3);
        vm.NextPageCommand.Execute(null);
        vm.NextPageCommand.Execute(null);
        vm.Tiles.Select(t => t.Device.Id).Should().Equal("a18", "a19", "b1", "b2");
    }

    [Fact]
    public async Task Tiles_show_the_primary_monitor()
    {
        var (h, _, vm) = await MakeAsync(TwoMonitors);
        using var _h = h;
        using var _vm = vm;
        vm.SelectedCustomer = vm.Customers[2];
        await Harness.WaitUntil(() => vm.Tiles.All(t => t.Jpeg != null));
        vm.Tiles[0].Jpeg.Should().Equal(new byte[] { 0, 0 });
        vm.Tiles[1].Jpeg.Should().Equal(new byte[] { 1, 1 }, "b2's primary monitor is index 1");
        vm.Tiles[1].Resolution.Should().Be("1280x1024");
    }

    [Fact]
    public async Task Ticks_refresh_the_page_at_the_chosen_interval_and_auto_rotate_only_when_enabled()
    {
        var (h, _, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;

        vm.RefreshSeconds = 10;
        for (int i = 0; i < 9; i++) vm.Tick();
        RequestedIds(h).Should().HaveCount(8);
        vm.Tick();
        await Harness.WaitUntil(() => RequestedIds(h).Count == 16);

        vm.RefreshSeconds = 60;
        for (int i = 0; i < 59; i++) vm.Tick();
        vm.PageIndex.Should().Be(0, "auto rotate is off by default");

        vm.AutoRotate = true;
        vm.RotateSeconds = 15;
        for (int i = 0; i < 15; i++) vm.Tick();
        vm.PageIndex.Should().Be(1);
        string[] page2 = ["a09", "a10", "a11", "a12", "a13", "a14", "a15", "a16", "a17"];
        await Harness.WaitUntil(() => page2.All(RequestedIds(h).Contains), 5000); // rotating fetches the new page at once
        for (int i = 0; i < 30; i++) vm.Tick();
        vm.PageIndex.Should().Be(0, "wraps around");
    }

    [Fact]
    public async Task Returning_to_a_page_shows_cached_images_at_once_and_errors_show_on_the_tile()
    {
        var (h, _, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;

        h.Server.ThumbnailError = true;
        vm.NextPageCommand.Execute(null);
        vm.PrevPageCommand.Execute(null);
        vm.Tiles.Where(t => t.Device.Online).Should().OnlyContain(t => t.Jpeg != null, "cached images are shown before the new request answers");
        await Harness.WaitUntil(() => vm.Tiles.Where(t => t.Device.Online).All(t => t.ErrorText.Length > 0));
        vm.Tiles[0].ErrorText.Should().Contain("응답하지");
        vm.Tiles[0].Jpeg.Should().NotBeNull("a failed refresh keeps the last image");
    }

    [Fact]
    public async Task Reloading_the_device_list_keeps_customer_and_page_without_extra_requests()
    {
        var (h, devices, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;
        vm.SelectedCustomer = vm.Customers[1]; // a real customer leaves the list during a reload, "전체" does not
        await Harness.WaitUntil(() => RequestedIds(h).Count == 16);
        vm.NextPageCommand.Execute(null);
        await Harness.WaitUntil(() => RequestedIds(h).Count == 25);
        await Harness.WaitUntil(() => vm.Tiles.All(t => t.Jpeg != null));

        // MainViewModel.LoadAsync: Clear, then one Add per device.
        devices.Clear();
        foreach (var d in Fleet()) devices.Add(d);

        vm.SelectedCustomer!.Id.Should().Be(1);
        vm.PageIndex.Should().Be(1);
        vm.Tiles.Select(t => t.Device.Id).Should().Equal("a09", "a10", "a11", "a12", "a13", "a14", "a15", "a16", "a17");
        vm.Tiles.Should().OnlyContain(t => t.Jpeg != null, "images come from the cache");
        vm.Tick();
        await Task.Delay(100);
        RequestedIds(h).Should().HaveCount(25, "a reload alone fetches nothing; cached tiles wait for the refresh interval");
    }

    [Fact]
    public async Task Deleting_pcs_empties_the_wall_and_falls_back_to_all_customers()
    {
        var (h, devices, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;
        vm.SelectedCustomer = vm.Customers[2];
        devices.Remove(devices.First(d => d.Id == "b1"));
        vm.Tiles.Select(t => t.Device.Id).Should().Equal("b2");
        devices.Remove(devices.First(d => d.Id == "b2"));
        vm.SelectedCustomer.Should().Be(MonitoringViewModel.All, "the customer has no PC left");
        vm.Tiles.Should().HaveCount(9);

        vm.SelectedCustomer = vm.Customers[1];
        while (devices.Count > 0) devices.RemoveAt(0);
        vm.Tiles.Should().BeEmpty("the last PC of all is gone too");
    }

    [Fact]
    public async Task New_or_reconnected_pcs_are_fetched_on_the_next_tick()
    {
        var (h, devices, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;

        devices.Add(Dev("a000", 1, "PC-0"));            // sorts first on page 1
        vm.Tiles[0].Device.Id.Should().Be("a000");
        await Task.Delay(100);
        RequestedIds(h).Should().HaveCount(8, "list changes do not fetch by themselves");
        devices.First(d => d.Id == "a05").Online = true;
        vm.Tick();
        await Harness.WaitUntil(() => RequestedIds(h).Count == 10);
        RequestedIds(h).Skip(8).Should().BeEquivalentTo(new[] { "a000", "a05" });

        devices.Add(Dev("c1", 3, "C-PC1"));
        vm.Customers.Select(c => c.Name).Should().Equal("전체", "고객 1", "고객 2", "고객 3");
        vm.SelectedCustomer.Should().Be(MonitoringViewModel.All);

        devices.Add(Dev("n1", 0, "A-PC"));
        vm.Customers.Select(c => c.Name).Should().Equal("전체", "고객 1", "고객 2", "고객 3", "그룹 없음");
        vm.SelectedCustomer = vm.Customers[4];
        vm.Tiles.Select(t => t.Device.Id).Should().Equal("n1");
        devices[devices.Count - 1] = Dev("n1", 3, "A-PC"); // got a group
        vm.SelectedCustomer.Should().Be(MonitoringViewModel.All, "nothing is without a group any more");
        vm.Customers.Select(c => c.Name).Should().Equal("전체", "고객 1", "고객 2", "고객 3");
    }

    [Fact]
    public async Task A_pc_with_a_request_in_flight_is_not_asked_again_and_leaving_the_page_cancels()
    {
        var (h, _, vm) = await MakeAsync(_ => null); // server never answers
        using var _h = h;
        using var _vm = vm;

        vm.RefreshSeconds = 10;
        for (int i = 0; i < 10; i++) vm.Tick();
        await Task.Delay(100);
        RequestedIds(h).Should().HaveCount(8, "every PC on the page still waits for its first answer");

        vm.NextPageCommand.Execute(null);
        vm.PrevPageCommand.Execute(null);
        await Harness.WaitUntil(() => RequestedIds(h).Count == 8 + 9 + 8);
    }

    [Fact]
    public async Task Opening_a_tile_starts_a_view_session_on_the_primary_monitor_and_refuses_offline_pcs()
    {
        var (h, _, vm) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;
        vm.OpenCommand.Execute(vm.Tiles.Single(t => t.Device.Id == "a05"));
        h.Windows.Viewers.Should().BeEmpty();
        h.Dialogs.Errors.Should().ContainSingle().Which.Should().Contain("오프라인");

        vm.SelectedCustomer = vm.Customers[2];
        vm.OpenCommand.Execute(vm.Tiles[1]);
        h.Windows.Viewers.Should().Equal(("b2", SessionMode.View, 1));
    }
}
