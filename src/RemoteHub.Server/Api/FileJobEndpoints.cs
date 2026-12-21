using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

public sealed record FileJobStartRequest(Guid Id, string? Direction, int Count, IReadOnlyList<string?>? Paths);
public sealed record FileJobEndRequest(string? Result, int Done, int Failed, int Cancelled, string? Error);

/// <summary>The Console announces the start and the end of an upload/download, see <see cref="FileJobs"/>.</summary>
public static class FileJobEndpoints
{
    private const int MaxPathLength = 1024; // a longer one is audited per file
    private const int MaxErrorLength = 500;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/devices/{deviceId:guid}/file-jobs", StartAsync);
        api.MapPost("/devices/{deviceId:guid}/file-jobs/{id:guid}/end", EndAsync);
    }

    private static async Task<IResult> StartAsync(Guid deviceId, FileJobStartRequest req, CurrentAdmin me, AppDb db, FileJobs jobs, TimeProvider clock)
    {
        if (req.Id == Guid.Empty || req.Direction is not (FileJobs.Upload or FileJobs.Download)
            || req.Paths is not { Count: > 0 and <= FileJobs.MaxPaths } || req.Count < req.Paths.Count
            || req.Paths.Any(p => p is null || p.TrimEnd('\\').Length <= "C:".Length || p.Length > MaxPathLength))
            return Api.BadRequest("invalid_request");
        var customerId = await db.Devices.Where(d => d.Id == deviceId).Select(d => (int?)d.CustomerId).FirstOrDefaultAsync();
        var level = customerId is { } c ? me.LevelFor(c) : AccessLevel.None;
        if (level == AccessLevel.None) return Api.NotFound();
        if (level != AccessLevel.Control) return Api.Error(403, "forbidden");
        if (jobs.Exists(req.Id)) return Api.Conflict("job_exists");
        var job = new FileJob(req.Id, deviceId, me.Id, me.Login, Tokens.Hash(me.Token), req.Direction,
            req.Paths.Select(p => p!.TrimEnd('\\')).ToList(), clock.GetUtcNow());
        return await jobs.StartAsync(job, req.Count) ? Results.NoContent() : Api.Error(503, "audit_unavailable");
    }

    private static async Task<IResult> EndAsync(Guid deviceId, Guid id, FileJobEndRequest req, CurrentAdmin me, FileJobs jobs)
    {
        var result = req.Result switch
        {
            "completed" => FileJobs.Completed, "cancelled" => FileJobs.Cancelled, "failed" => FileJobs.Failed, _ => null,
        };
        if (result is null) return Api.BadRequest("invalid_request");
        if (jobs.Get(id, deviceId, me.Id) is not { } job) return Api.NotFound();
        var error = req.Error is { Length: > MaxErrorLength } tooLong ? tooLong[..MaxErrorLength] : req.Error;
        await jobs.EndAsync(job, result, new { req.Done, req.Failed, req.Cancelled, error });
        return Results.NoContent();
    }
}
