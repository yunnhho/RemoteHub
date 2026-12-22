using RemoteHub.Console.Models;

namespace RemoteHub.Console.Logic;

/// <summary>A PC a release is meant for that still runs an older version.</summary>
public sealed record PendingDevice(string Name, string Group, string Version, string Reason);

/// <summary>How far a release got, from the device list: PCs whose authentication was revoked never update and are not counted.</summary>
public sealed record RolloutStatus(int Total, IReadOnlyList<PendingDevice> Pending)
{
    public string Text => Total == 0 ? "대상 PC 없음" : $"완료 {Total - Pending.Count}/{Total}대";

    public static RolloutStatus Of(ReleaseDto release, IEnumerable<DeviceDto> devices)
    {
        var targets = devices.Where(d => !d.Revoked && (release.AllGroups || release.GroupIds.Contains(d.CustomerId))).ToList();
        return new(targets.Count, targets.Where(d => !HasIt(d, release)).OrderBy(d => d.Name)
            .Select(d => new PendingDevice(d.Name, d.CustomerName, d.AgentVersion ?? "", Reason(d))).ToList());
    }

    private static bool HasIt(DeviceDto d, ReleaseDto r) =>
        Version.TryParse(d.AgentVersion, out var has) && Version.TryParse(r.Version, out var wanted) && has >= wanted;

    private static string Reason(DeviceDto d)
    {
        var state = d.Online ? "" : "오프라인";
        if (d.UpdateFailure is not { } f) return d.Online ? "업데이트 대기 중" : state + " (켜지면 업데이트)";
        var stage = f.Stage switch { "download" => "다운로드 실패", "verify" => "파일 검증 실패", "install" => "설치 실패", _ => "실패" };
        var code = f.Code == 0 ? "" : $" (오류 {f.Code})";
        var next = f.GaveUp ? "재시도 중단" : "재시도 예정";
        return $"{f.Version} {stage}{code}, {f.Attempts}회, {next}" + (d.Online ? "" : ", " + state);
    }
}
