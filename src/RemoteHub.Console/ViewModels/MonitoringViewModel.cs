using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Services;
using RemoteHub.Protocol;

namespace RemoteHub.Console.ViewModels;

public sealed record CustomerItem(string Id, string Name);

/// <summary>One cell of the monitoring wall: a PC and its primary monitor's last thumbnail.</summary>
public sealed partial class MonitoringTile : ObservableObject
{
    public DeviceRow Device { get; }
    [ObservableProperty] private byte[]? _jpeg;
    [ObservableProperty] private string _resolution = "";
    [ObservableProperty] private string _updatedText = "";
    [ObservableProperty] private string _errorText = "";

    public MonitoringTile(DeviceRow device) => Device = device;

    /// <summary>Primary monitor index from the last heartbeat, 0 when unknown.</summary>
    public int PrimaryIndex => Device.Monitors.FirstOrDefault(m => m.Primary)?.Index ?? 0;
}

/// <summary>
/// Customer monitoring wall: the customer's PCs in pages of 3x3, each showing its primary monitor as a periodically
/// refreshed thumbnail (no stream sessions: one short helper run per PC per refresh). Only the visible page is fetched.
/// The window calls <see cref="Tick"/> once a second.
/// </summary>
public sealed partial class MonitoringViewModel : ObservableObject, IDisposable
{
    public const int PageSize = 9;
    public const int ThumbnailWidth = 640;
    public static IReadOnlyList<int> RefreshChoices { get; } = [10, 30, 60];
    public static IReadOnlyList<int> RotateChoices { get; } = [15, 30, 60];

    private readonly AppSession _session;
    private readonly ObservableCollection<DeviceRow> _devices;
    private readonly IWindowService _windows;
    private readonly IDialogService _dialogs;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (byte[] Jpeg, string Resolution, DateTime At)> _cache = new();
    private List<DeviceRow> _customerDevices = new();
    private int _sinceRefresh, _sinceRotate;

    public ObservableCollection<CustomerItem> Customers { get; } = new();
    public ObservableCollection<MonitoringTile> Tiles { get; } = new();

    [ObservableProperty] private CustomerItem? _selectedCustomer;
    [ObservableProperty] private int _pageIndex;
    [ObservableProperty] private int _pageCount;
    [ObservableProperty] private string _pageText = "";
    [ObservableProperty] private int _refreshSeconds = 30;
    [ObservableProperty] private bool _autoRotate;
    [ObservableProperty] private int _rotateSeconds = 30;
    [ObservableProperty] private string _statusText = "";

    public MonitoringViewModel(AppSession session, ObservableCollection<DeviceRow> devices, IWindowService windows, IDialogService dialogs)
    {
        _session = session;
        _devices = devices;
        _windows = windows;
        _dialogs = dialogs;
        _devices.CollectionChanged += OnDevicesChanged;
        RebuildCustomers();
    }

    public void Dispose() => _devices.CollectionChanged -= OnDevicesChanged;

    private void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildCustomers();
        RebuildPages(keepPage: true);
    }

    private void RebuildCustomers()
    {
        var wanted = _devices.GroupBy(d => d.CustomerId).Select(g => new CustomerItem(g.Key, g.First().CustomerName))
            .OrderBy(c => c.Name, StringComparer.CurrentCulture).ToList();
        if (wanted.SequenceEqual(Customers)) return;
        var keep = SelectedCustomer?.Id;
        Customers.Clear();
        foreach (var c in wanted) Customers.Add(c);
        // Records compare by value, so re-selecting the same customer raises no change (no page reset).
        SelectedCustomer = Customers.FirstOrDefault(c => c.Id == keep);
    }

    partial void OnSelectedCustomerChanged(CustomerItem? value)
    {
        PageIndex = 0;
        RebuildPages(keepPage: false);
    }

    private void RebuildPages(bool keepPage)
    {
        var id = SelectedCustomer?.Id;
        _customerDevices = _devices.Where(d => d.CustomerId == id)
            .OrderBy(d => d.SiteName, StringComparer.CurrentCulture)
            .ThenBy(d => d.Line, StringComparer.CurrentCulture)
            .ThenBy(d => d.Name, StringComparer.CurrentCulture).ToList();
        PageCount = Math.Max(1, (_customerDevices.Count + PageSize - 1) / PageSize);
        if (!keepPage || PageIndex >= PageCount) PageIndex = Math.Min(PageIndex, PageCount - 1);
        ShowPage(fetch: !keepPage);
    }

    [RelayCommand]
    private void NextPage() => GoTo((PageIndex + 1) % PageCount);

    [RelayCommand]
    private void PrevPage() => GoTo((PageIndex + PageCount - 1) % PageCount);

    private void GoTo(int page)
    {
        PageIndex = page;
        ShowPage(fetch: true);
    }

    /// <summary>Fills <see cref="Tiles"/> with the current page, cached images first; optionally fetches fresh ones.</summary>
    private void ShowPage(bool fetch)
    {
        var page = _customerDevices.Skip(PageIndex * PageSize).Take(PageSize).ToList();
        PageText = (PageIndex + 1) + " / " + PageCount;
        if (!page.SequenceEqual(Tiles.Select(t => t.Device)))
        {
            Tiles.Clear();
            foreach (var d in page)
            {
                var tile = new MonitoringTile(d);
                if (_cache.TryGetValue(d.Id, out var c)) Apply(tile, c.Jpeg, c.Resolution, c.At);
                Tiles.Add(tile);
            }
            fetch = true; // a page with new members needs their images
        }
        _sinceRefresh = 0;
        _sinceRotate = 0;
        if (fetch) _ = RefreshPageAsync();
    }

    /// <summary>Called once a second by the window: refresh and auto-rotate timing.</summary>
    public void Tick()
    {
        if (AutoRotate && PageCount > 1 && ++_sinceRotate >= RotateSeconds)
        {
            NextPage(); // shows the next page and refreshes it
            return;
        }
        if (++_sinceRefresh < RefreshSeconds) return;
        _sinceRefresh = 0;
        _ = RefreshPageAsync();
    }

    /// <summary>Requests a thumbnail for every online PC on the page, in parallel; results also fill the cache.</summary>
    public Task RefreshPageAsync() =>
        Task.WhenAll(Tiles.ToList().Where(t => t.Device.Online).Select(RefreshTileAsync));

    private async Task RefreshTileAsync(MonitoringTile tile)
    {
        string error;
        try
        {
            var result = await _session.Control.ThumbnailsAsync(tile.Device.Id, ThumbnailWidth);
            if (result.Error == null || result.Error.Code.Length == 0)
            {
                var thumb = result.Thumbnails.FirstOrDefault(t => t.Index == tile.PrimaryIndex) ?? result.Thumbnails.FirstOrDefault();
                if (thumb == null) { tile.ErrorText = "화면 없음"; return; }
                var entry = (thumb.Jpeg.ToByteArray(), thumb.Width + "x" + thumb.Height, DateTime.Now);
                _cache[tile.Device.Id] = entry;
                Apply(tile, entry.Item1, entry.Item2, entry.Item3);
                return;
            }
            error = ErrorText.ToKorean(result.Error);
        }
        catch (ControlException ex) { error = ex.Message; }
        tile.ErrorText = error; // keeps the last image
    }

    private static void Apply(MonitoringTile tile, byte[] jpeg, string resolution, DateTime at)
    {
        tile.Jpeg = jpeg;
        tile.Resolution = resolution;
        tile.UpdatedText = at.ToString("HH:mm:ss");
        tile.ErrorText = "";
    }

    [RelayCommand]
    private void Open(MonitoringTile? tile)
    {
        if (tile == null) return;
        if (!tile.Device.Online) { _dialogs.Error("장비가 오프라인입니다."); return; }
        _windows.OpenViewer(_session, tile.Device, SessionMode.View, tile.PrimaryIndex);
    }
}
