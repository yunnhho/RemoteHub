using System.Collections.Concurrent;
using RemoteHub.Server.Data;

namespace RemoteHub.Server.Realtime;

/// <summary>One upload or download the user started in the Console: any number of files under <paramref name="paths"/>.</summary>
/// <param name="paths">Selected files and folders, as paths on the field PC.</param>
public sealed class FileJob(Guid id, Guid deviceId, int userId, string login, string tokenHash, string direction, IReadOnlyList<string> paths, DateTimeOffset now)
{
    public Guid Id { get; } = id;
    public Guid DeviceId { get; } = deviceId;
    public int UserId { get; } = userId;
    public string Login { get; } = login;
    public string TokenHash { get; } = tokenHash;
    public string Direction { get; } = direction;
    public IReadOnlyList<string> Paths { get; } = paths;
    public DateTimeOffset StartedAt { get; } = now;
    /// <summary>Last time its Console was connected.</summary>
    public DateTimeOffset LastSeen { get; set; } = now;

    /// <summary>".." could lead out of a listed folder, so such a path never counts as part of the job.</summary>
    public bool Contains(string path) => !path.Contains("..") && Paths.Any(p =>
        path.StartsWith(p, StringComparison.OrdinalIgnoreCase) && (path.Length == p.Length || path[p.Length] == '\\'));
}

/// <summary>
/// Audits a transfer as two rows, start and end, instead of rows for every file. A file that belongs to no open job
/// (an older Console, or a job that could not be registered) still gets its own rows, so nothing goes unrecorded.
/// </summary>
public sealed class FileJobs(ConsoleRegistry consoles, Audit audit)
{
    public const string Upload = "upload", Download = "download";
    public const string Completed = "정상완료", Cancelled = "취소", Failed = "실패";
    /// <summary>All of them are in the start row. More files or folders selected at once: the rest are audited one by one.</summary>
    public const int MaxPaths = 1000;
    /// <summary>A Console that was closed or lost its network does not report the end; a short outage does not end a job.</summary>
    public static readonly TimeSpan ConsoleGone = TimeSpan.FromMinutes(2);
    /// <summary>The report of the end was lost while the Console stayed connected: do not cover files forever.</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);
    private readonly ConcurrentDictionary<Guid, FileJob> _jobs = new();

    /// <summary>False when the start row could not be written: there is no job then.</summary>
    public async Task<bool> StartAsync(FileJob job, int count)
    {
        if (!await audit.TryWriteAsync(job.Login, "file.job_start", job.DeviceId,
                new { jobId = job.Id, job.Direction, count, job.Paths })) return false;
        _jobs[job.Id] = job;
        return true;
    }

    public bool Exists(Guid id) => _jobs.ContainsKey(id);

    /// <summary>The job while it is open and belongs to this user on this device.</summary>
    public FileJob? Get(Guid id, Guid deviceId, int userId) =>
        _jobs.TryGetValue(id, out var j) && j.DeviceId == deviceId && j.UserId == userId ? j : null;

    /// <summary>True when the start and end rows of an open job stand for this entry.</summary>
    public bool Covers(RelaySession s, AuditEntry entry)
    {
        if (entry.Transfer is not { } t) return false;
        if (t.Path is null) return s.JobTransfers.TryRemove(t.TransferId, out _); // completes a file, maybe just after the job's end
        if (!_jobs.Values.Any(j => j.DeviceId == s.DeviceId && j.TokenHash == s.TokenHash && j.Direction == t.Direction && j.Contains(t.Path))) return false;
        s.JobTransfers[t.TransferId] = 0;
        return true;
    }

    public async Task EndAsync(FileJob job, string result, object? detail = null)
    {
        if (!_jobs.TryRemove(job.Id, out _)) return; // ended meanwhile
        await audit.WriteAsync(job.Login, "file.job_end", job.DeviceId, new { jobId = job.Id, job.Direction, result, detail });
    }

    public async Task SweepAsync(DateTimeOffset now)
    {
        var connected = consoles.All.Select(c => c.TokenHash).ToHashSet();
        foreach (var job in _jobs.Values)
        {
            if (now - job.StartedAt >= MaxDuration) await EndAsync(job, Failed, new { error = "timeout" });
            else if (connected.Contains(job.TokenHash)) job.LastSeen = now;
            else if (now - job.LastSeen >= ConsoleGone) await EndAsync(job, Failed, new { error = "console_disconnected" });
        }
    }

    /// <summary>The server is stopping: jobs live in memory only.</summary>
    public Task EndAllAsync() => Task.WhenAll(_jobs.Values.Select(j => EndAsync(j, Failed, new { error = "server_stopped" })));
}
