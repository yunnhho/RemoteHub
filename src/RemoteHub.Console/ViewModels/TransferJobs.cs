using RemoteHub.Console.Services;

namespace RemoteHub.Console.ViewModels;

/// <summary>
/// Tells the server when the transfers of one click start and end: it then audits those two moments instead of every file.
/// Best-effort: without a registered job the server audits each file, so a transfer never waits for a retry here.
/// </summary>
internal sealed class TransferJobs(ApiClient api, string deviceId)
{
    private const int MaxPaths = 1000; // server limit; the server audits files outside the listed paths one by one
    private const int EndAttempts = 5;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);
    private readonly string _url = "api/devices/" + Uri.EscapeDataString(deviceId) + "/file-jobs";
    private readonly List<(Guid Id, List<int> Items)> _jobs = new();
    private Task _started = Task.CompletedTask;

    /// <summary>One job for each direction: a resume can mix uploads and downloads. Zips are not transfers.</summary>
    public Task StartAsync(IReadOnlyList<TransferItem> items) => _started = RegisterAsync(items);

    private async Task RegisterAsync(IReadOnlyList<TransferItem> items)
    {
        foreach (var g in items.Select((t, i) => (Item: t, Index: i)).Where(x => x.Item.RemotePath.Length > 0).GroupBy(x => x.Item.Direction).ToList())
        {
            var id = Guid.NewGuid();
            _jobs.Add((id, g.Select(x => x.Index).ToList())); // even if this fails: the server may have registered it
            await SendAsync(_url, new
            {
                id, direction = g.Key == FileTransferViewModel.UploadText ? "upload" : "download",
                count = g.Count(), paths = g.Select(x => x.Item.RemotePath).Take(MaxPaths),
            });
        }
    }

    /// <param name="results">In the order of the started items.</param>
    public async Task EndAsync(IReadOnlyList<(TransferPhase Phase, string Status)> results)
    {
        await _started; // everything may be cancelled before the server has answered; the end must not overtake the start
        foreach (var (id, items) in _jobs)
        {
            var mine = items.Select(i => results[i]).ToList();
            int failed = mine.Count(r => r.Phase == TransferPhase.Failed), cancelled = mine.Count(r => r.Phase == TransferPhase.Cancelled);
            var body = new
            {
                result = failed > 0 ? "failed" : cancelled > 0 ? "cancelled" : "completed",
                done = mine.Count - failed - cancelled, failed, cancelled,
                error = mine.FirstOrDefault(r => r.Phase == TransferPhase.Failed).Status,
            };
            for (int attempt = 1; !await SendAsync(_url + "/" + id + "/end", body) && attempt < EndAttempts; attempt++)
                await Task.Delay(RetryDelay);
        }
    }

    /// <summary>False when trying again may help.</summary>
    private async Task<bool> SendAsync(string url, object body)
    {
        try
        {
            await api.SendAsync(HttpMethod.Post, url, body);
            return true;
        }
        catch (ApiException ex) { return (int)ex.StatusCode is >= 400 and < 500 and not 408; }
        catch (ObjectDisposedException) { return true; } // logged out: the server ends the job itself
    }
}
