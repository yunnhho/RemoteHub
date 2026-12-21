using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Protocol;

namespace RemoteHub.Console.ViewModels;

public sealed record CustomerItem(int Id, string Name);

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
    /// <summary>First entry of the group list: every PC. Real group ids start at 1, 0 = PCs without a group.</summary>
    public static readonly CustomerItem All = new(-1, "전체");
    public const int ThumbnailWidth = 640;
    public static IReadOnlyList<int> RefreshChoices { get; } = [10, 30, 60];
    public static IReadOnlyList<int> RotateChoices { get; } = [15, 30, 60];

    private readonly AppSession _session;
    private readonly ObservableCollection<DeviceRow> _devices;
    private readonly IWindowService _windows;
    private readonly IDialogService _dialogs;
    // UI thread in the app; test continuations run on the pool, hence the concurrent collections.
    private readonly ConcurrentDictionary<string, (byte[] Jpeg, string Resolution, DateTime At)> _cache = new();
    private readonly ConcurrentDictionary<string, CancellationToken> _inFlight = new(); // device id → page generation asking
    private CancellationTokenSource _pageCts = new();
    private List<DeviceRow> _customerDevices = new();
    private int? _customerId;        // survives the list being cleared and refilled (MainViewModel.LoadAsync)
    private int _sinceRefresh, _sinceRotate;
    private int _wantedPage;          // PageIndex can be clamped while a reload is half done; this is what the user chose

    public ObservableCollection<CustomerItem> Customers { get; } = new();
    public ObservableCollection<MonitoringTile> Tiles { get; } = new();

    [ObservableProperty] private CustomerItem? _selectedCustomer;
    [ObservableProperty] private int _pageIndex;
    [ObservableProperty] private int _pageCount;
    [ObservableProperty] private string _pageText = "";
    [ObservableProperty] private int _refreshSeconds = 30;
    [ObservableProperty] private bool _autoRotate;
    [ObservableProperty] private int _rotateSeconds = 30;

    public MonitoringViewModel(AppSession session, ObservableCollection<DeviceRow> devices, IWindowService windows, IDialogService dialogs)
    {
        _session = session;
        _devices = devices;
        _windows = windows;
        _dialogs = dialogs;
        _devices.CollectionChanged += OnDevicesChanged;
        SyncCustomers();
        SelectedCustomer = All;
    }

    public void Dispose()
    {
        _devices.CollectionChanged -= OnDevicesChanged;
        _pageCts.Cancel();
    }

    /// <summary>
    /// List changes (pushes, reloads) only re-lay the pages: no fetch here, or a 50-device reload would fire a request
    /// burst per Add. Tiles without an image are fetched by the next <see cref="Tick"/>.
    /// </summary>
    private void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncCustomers();
        var restore = Customers.FirstOrDefault(c => c.Id == _customerId);
        if (restore != null && SelectedCustomer?.Id != restore.Id) SelectedCustomer = restore; // back after a Clear
        else
        {
            var deleted = e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace;
            if (deleted && restore == null) SelectedCustomer = All; // its last PC was deleted or moved to another group
            LayOut(deleted);
        }
    }

    /// <summary>In-place update: clearing would make the ComboBox write null back and reset the page.</summary>
    private void SyncCustomers()
    {
        var wanted = _devices.GroupBy(d => d.CustomerId).Select(g => new CustomerItem(g.Key, g.Key == NamedItem.NoGroup.Id ? NamedItem.NoGroupName : g.First().CustomerName))
            .OrderBy(c => c.Id == NamedItem.NoGroup.Id).ThenBy(c => c.Name, StringComparer.CurrentCulture).Prepend(All).ToList();
        for (int i = Customers.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Customers[i])) Customers.RemoveAt(i);
        for (int i = 0; i < wanted.Count; i++)
            if (i >= Customers.Count || Customers[i] != wanted[i]) Customers.Insert(i, wanted[i]);
    }

    partial void OnSelectedCustomerChanged(CustomerItem? value)
    {
        if (value == null) return; // the list was emptied; keep the page until the customer is back
        var samePage = value.Id == _customerId;
        _customerId = value.Id;
        if (!samePage) _wantedPage = 0;
        LayOut();
        if (samePage) return; // restored after a reload: cached images, next refresh as scheduled
        ResetTimers();
        _ = RefreshPageAsync();
    }

    private void LayOut(bool deleted = false)
    {
        _customerDevices = _devices.Where(d => _customerId == All.Id || d.CustomerId == _customerId)
            .OrderBy(d => d.CustomerId == NamedItem.NoGroup.Id).ThenBy(d => d.CustomerName, StringComparer.CurrentCulture)
            .ThenBy(d => d.Name, StringComparer.CurrentCulture).ToList();
        if (_customerDevices.Count == 0 && _devices.Count == 0 && !deleted) return; // mid-reload: keep what is shown
        PageCount = Math.Max(1, (_customerDevices.Count + PageSize - 1) / PageSize);
        PageIndex = Math.Min(_wantedPage, PageCount - 1);
        PageText = (PageIndex + 1) + " / " + PageCount;
        var page = _customerDevices.Skip(PageIndex * PageSize).Take(PageSize).ToList();
        if (page.SequenceEqual(Tiles.Select(t => t.Device))) return;
        _pageCts.Cancel(); // answers for PCs no longer shown are not wanted
        _pageCts = new CancellationTokenSource();
        Tiles.Clear();
        foreach (var d in page)
        {
            var tile = new MonitoringTile(d);
            if (_cache.TryGetValue(d.Id, out var c)) Apply(tile, c.Jpeg, c.Resolution, c.At);
            Tiles.Add(tile);
        }
    }

    [RelayCommand]
    private void NextPage() => GoTo((PageIndex + 1) % PageCount);

    [RelayCommand]
    private void PrevPage() => GoTo((PageIndex + PageCount - 1) % PageCount);

    /// <summary>Page change by the user or auto-rotate: show cached images, then fetch the whole page.</summary>
    private void GoTo(int page)
    {
        _wantedPage = page;
        LayOut();
        ResetTimers();
        _ = RefreshPageAsync();
    }

    private void ResetTimers() => _sinceRefresh = _sinceRotate = 0;

    /// <summary>Called once a second by the window: auto-rotate, periodic refresh, and first images for new/reconnected PCs.</summary>
    public void Tick()
    {
        if (AutoRotate && PageCount > 1 && ++_sinceRotate >= RotateSeconds)
        {
            NextPage();
            return;
        }
        if (++_sinceRefresh >= RefreshSeconds)
        {
            _sinceRefresh = 0;
            _ = RefreshPageAsync();
            return;
        }
        var missing = Tiles.Where(t => t.Device.Online && t.Jpeg == null && t.ErrorText.Length == 0).ToList();
        if (missing.Count > 0) _ = Task.WhenAll(missing.Select(t => RefreshTileAsync(t, _pageCts.Token)));
    }

    /// <summary>Requests a thumbnail for every online PC on the page, in parallel; results also fill the cache.</summary>
    public Task RefreshPageAsync()
    {
        var ct = _pageCts.Token;
        return Task.WhenAll(Tiles.ToList().Where(t => t.Device.Online).Select(t => RefreshTileAsync(t, ct)));
    }

    /// <summary>One request per PC at a time: with a 10 s interval and the server's 20 s answer deadline they would pile up.</summary>
    private async Task RefreshTileAsync(MonitoringTile tile, CancellationToken ct)
    {
        var id = tile.Device.Id;
        // A request of a page we already left (cancelled, finishing on another thread) must not block the new one.
        var mine = KeyValuePair.Create(id, ct);
        while (!_inFlight.TryAdd(id, ct)) // loop: the old request may finish between the calls
        {
            if (!_inFlight.TryGetValue(id, out var other)) continue;
            if (!other.IsCancellationRequested) return;
            _inFlight.TryRemove(KeyValuePair.Create(id, other));
        }
        string error;
        try
        {
            var result = await _session.Control.ThumbnailsAsync(id, ThumbnailWidth, ct);
            if (result.Error == null || result.Error.Code.Length == 0)
            {
                var thumb = result.Thumbnails.FirstOrDefault(t => t.Index == tile.PrimaryIndex) ?? result.Thumbnails.FirstOrDefault();
                if (thumb == null) { tile.ErrorText = "화면 없음"; return; }
                var entry = (thumb.Jpeg.ToByteArray(), thumb.Width + "x" + thumb.Height, DateTime.Now);
                _cache[id] = entry;
                Apply(tile, entry.Item1, entry.Item2, entry.Item3);
                return;
            }
            error = ErrorText.ToKorean(result.Error);
        }
        catch (OperationCanceledException) { return; } // page left or window closed
        catch (ControlException ex) { error = ex.Message; }
        catch (Exception ex) // fire-and-forget: never leave a faulted task; show it on the tile instead
        {
            System.Diagnostics.Trace.TraceWarning("monitoring thumbnail " + id + ": " + ex);
            error = "화면을 가져오지 못했습니다.";
        }
        finally { _inFlight.TryRemove(mine); }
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
        _windows.OpenViewer(_session, tile.Device, tile.Device.OpenMode, tile.PrimaryIndex);
    }
}
