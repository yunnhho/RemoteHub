using System.Collections.ObjectModel;
using System.Net.Http.Headers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;

namespace RemoteHub.Console.ViewModels;

public sealed partial class AdminViewModel
{
    public const int AuditPageSize = 100;

    public ObservableCollection<EnrollCodeDto> Codes { get; } = new();
    public ObservableCollection<AuditEntryDto> Audit { get; } = new();
    public ObservableCollection<ReleaseDto> Releases { get; } = new();

    // enroll codes
    [ObservableProperty] private NamedItem? _codeCustomer = NamedItem.NoGroup;
    [ObservableProperty] private string _codeDeviceName = "";
    [ObservableProperty] private int _codeExpiresHours = 24;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasIssuedCode))] private string _issuedCode = "";
    [ObservableProperty] private string _issuedCodeNote = "";
    [ObservableProperty] private EnrollCodeDto? _selectedCode;

    public bool HasIssuedCode => IssuedCode.Length > 0;

    // audit
    [ObservableProperty] private DateTime? _auditFrom;
    [ObservableProperty] private DateTime? _auditTo;
    [ObservableProperty] private string _auditDevice = "";
    [ObservableProperty] private string _auditActor = "";
    [ObservableProperty] private string _auditAction = "";
    [ObservableProperty] private int _auditPage;
    [ObservableProperty] private bool _auditHasMore;
    [ObservableProperty] private string _auditPageText = "";
    [ObservableProperty] private string _auditTotalText = "";

    // releases
    [ObservableProperty] private string _releaseVersion = "";
    [ObservableProperty] private string _releasePackagePath = "";
    /// <summary>Read from <see cref="ReleaseSignaturePath"/>.</summary>
    [ObservableProperty] private string _releaseSignature = "";
    [ObservableProperty] private string _releaseSignaturePath = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReleaseTargetText))] private ReleaseTarget _releaseTarget = ReleaseTarget.Everyone;
    public string ReleaseTargetText => ReleaseTarget.Describe(GroupChoices);
    [ObservableProperty] private ReleaseDto? _selectedRelease;

    /// <summary>Kept equal to its PasswordBox by the code-behind.</summary>
    [ObservableProperty] private string _protectionPassword = "";

    // ---- enroll codes ----
    private async Task LoadCodesAsync()
    {
        var codes = await Api.GetAsync<List<EnrollCodeDto>>("api/admin/enroll-codes");
        var selected = SelectedCode?.Id;
        Replace(Codes, codes);
        SelectedCode = Codes.FirstOrDefault(c => c.Id == selected);
    }

    [RelayCommand]
    private Task CreateCodeAsync() => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(CodeDeviceName)) throw new ApiException(0, "invalid", "장비 이름을 입력하세요.");
        if (CodeExpiresHours <= 0) throw new ApiException(0, "invalid", "만료 시간은 1시간 이상이어야 합니다.");
        var r = await Api.SendAsync<EnrollCodeDto>(HttpMethod.Post, "api/admin/enroll-codes",
            new { customerId = (CodeCustomer ?? NamedItem.NoGroup).Id, deviceName = CodeDeviceName.Trim(), expiresHours = CodeExpiresHours });
        CodeDeviceName = "";
        IssuedCode = r.Code ?? "";
        IssuedCodeNote = "지금 한 번만 표시됩니다. 복사해서 안전한 곳에 전달하세요. 만료: " + r.ExpiresAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        await LoadCodesAsync();
        return true;
    }, "등록 코드를 발급했습니다.");

    [RelayCommand]
    private void CopyCode()
    {
        if (IssuedCode.Length == 0) return;
        _dialogs.CopyText(IssuedCode);
        StatusText = "등록 코드를 클립보드에 복사했습니다.";
    }

    [RelayCommand]
    private Task DeleteCodeAsync() => Run(async () =>
    {
        var c = SelectedCode ?? throw new ApiException(0, "invalid", "삭제할 코드를 선택하세요.");
        if (!_dialogs.Confirm("선택한 등록 코드를 삭제하시겠습니까?", "삭제")) return false;
        await Api.SendAsync(HttpMethod.Delete, "api/admin/enroll-codes/" + c.Id, null);
        await LoadCodesAsync();
        return true;
    }, "등록 코드를 삭제했습니다.");

    // ---- audit ----
    public static string BuildAuditQuery(DateTime? from, DateTime? to, string device, string actor, string action, int skip, int take)
    {
        var q = new List<string>();
        void Add(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) q.Add(k + "=" + Uri.EscapeDataString(v.Trim())); }
        Add("from", from?.ToUniversalTime().ToString("o"));
        Add("to", to?.AddDays(1).ToUniversalTime().ToString("o")); // inclusive end date
        Add(Guid.TryParse(device.Trim(), out _) ? "deviceId" : "deviceName", device); Add("actor", actor); Add("action", action);
        q.Add("skip=" + skip); q.Add("take=" + take);
        return "?" + string.Join("&", q);
    }

    private async Task LoadAuditPageAsync()
    {
        var query = BuildAuditQuery(AuditFrom, AuditTo, AuditDevice, AuditActor, AuditAction, AuditPage * AuditPageSize, AuditPageSize);
        var rows = await Api.GetAsync<List<AuditEntryDto>>("api/admin/audit" + query);
        var total = (await Api.GetAsync<AuditCountDto>("api/admin/audit/count" + query)).Total;
        Replace(Audit, rows);
        var pages = Math.Max(1, (total + AuditPageSize - 1) / AuditPageSize);
        AuditHasMore = AuditPage + 1 < pages;
        AuditPageText = (AuditPage + 1) + " / " + pages;
        AuditTotalText = "총 " + total.ToString("N0") + "건 " + pages.ToString("N0") + "페이지";
    }

    [RelayCommand]
    private Task SearchAuditAsync()
    {
        AuditPage = 0;
        return Run(LoadAuditPageAsync);
    }

    [RelayCommand]
    private Task NextAuditPageAsync()
    {
        AuditPage++;
        return Run(LoadAuditPageAsync);
    }

    [RelayCommand]
    private Task PrevAuditPageAsync()
    {
        if (AuditPage > 0) AuditPage--;
        return Run(LoadAuditPageAsync);
    }

    // ---- releases ----
    private async Task LoadReleasesAsync()
    {
        var releases = await Api.GetAsync<List<ReleaseDto>>("api/admin/releases");
        foreach (var r in releases)
        {
            r.IsLatest = releases.All(x => x.Id <= r.Id);
            r.TargetText = r.Target.Describe(GroupChoices);
        }
        var selected = SelectedRelease?.Id;
        Replace(Releases, releases);
        SelectedRelease = Releases.FirstOrDefault(r => r.Id == selected) ?? Releases.FirstOrDefault(r => r.IsLatest);
        ShowRollouts();
    }

    private void ShowRollouts()
    {
        foreach (var r in Releases) r.Rollout = RolloutStatus.Of(r, Devices);
    }

    [RelayCommand]
    private void PickPackage()
    {
        var files = _dialogs.PickFiles("MSI 패키지 (*.msi)|*.msi");
        if (files is { Length: > 0 }) ReleasePackagePath = files[0];
        StatusText = ""; // the result of an earlier action would read as this one's
    }

    private const int MaxSignatureFileBytes = 64 * 1024;

    /// <summary>Takes the signature, and the version it was made for, from the file written with tools/sign-package.ps1.</summary>
    [RelayCommand]
    private Task PickSignatureAsync() => Run(async () =>
    {
        if (_dialogs.PickFiles("서명 파일 (*.txt)|*.txt") is not { Length: > 0 } files) return false;
        ReleaseSignature = ReleaseSignaturePath = "";
        string text;
        try
        {
            if (new FileInfo(files[0]).Length > MaxSignatureFileBytes) throw new ApiException(0, "invalid", "서명 파일이 아닙니다: 파일이 너무 큽니다.");
            text = await File.ReadAllTextAsync(files[0]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ApiException(0, "invalid", "서명 파일을 읽을 수 없습니다: " + ex.Message); }
        var (version, signature) = ParseSignature(text);
        if (signature == null) throw new ApiException(0, "invalid", "파일에서 서명을 찾을 수 없습니다. sign-package.ps1이 만든 signature.txt를 선택하세요.");
        ReleaseSignature = signature;
        ReleaseSignaturePath = files[0];
        if (version != null) ReleaseVersion = version;
        return false; // the picked file shows; nothing was done yet
    }, "");

    /// <summary>"VERSION : …" and "SIGNATURE : …" lines, or a file with nothing but the signature.</summary>
    internal static (string? Version, string? Signature) ParseSignature(string text)
    {
        var values = text.Split('\n').Select(l => l.Split(':', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0].Trim().ToUpperInvariant()).ToDictionary(g => g.Key, g => g.First()[1].Trim());
        var signature = values.GetValueOrDefault("SIGNATURE") ?? text.Trim();
        var valid = signature.Length > 0 && Convert.TryFromBase64String(signature, new byte[signature.Length], out _);
        return (values.GetValueOrDefault("VERSION"), valid ? signature : null);
    }

    [RelayCommand]
    private Task UploadReleaseAsync() => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(ReleaseVersion)) throw new ApiException(0, "invalid", "버전을 입력하세요.");
        if (!File.Exists(ReleasePackagePath)) throw new ApiException(0, "invalid", "MSI 패키지 파일을 선택하세요.");
        if (string.IsNullOrWhiteSpace(ReleaseSignature)) throw new ApiException(0, "invalid", "서명 파일을 선택하세요.");
        var nobody = ReleaseTarget is { AllGroups: false, GroupIds.Count: 0 };
        if (!_dialogs.Confirm(ReleaseVersion.Trim() + (nobody ? " 버전을 업로드하시겠습니까? 대상이 없어 아직 배포하지 않습니다." : " 버전을 업로드하고 바로 배포하시겠습니까?")
                + "\n\n배포 대상: " + (ReleaseTarget.AllGroups ? "전체 PC" : ReleaseTargetText)
                + (nobody ? "" : "\n\n대상 PC는 바로 업데이트를 시작합니다. 업데이트된 PC는 이전 버전으로 돌아가지 않습니다."), "릴리스 업로드", defaultNo: true)) return false;

        await using var file = File.OpenRead(ReleasePackagePath);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(ReleaseVersion.Trim()), "version");
        var pkg = new StreamContent(file);
        pkg.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(pkg, "package", Path.GetFileName(ReleasePackagePath));
        form.Add(new StringContent(ReleaseSignature.Trim()), "signature");
        form.Add(new StringContent(ReleaseTarget.AllGroups ? "true" : "false"), "allGroups");
        form.Add(new StringContent(string.Join(',', ReleaseTarget.GroupIds)), "groupIds");
        await Api.SendMultipartAsync<ReleaseDto>("api/admin/releases", form);
        ReleaseVersion = ""; ReleasePackagePath = ""; ReleaseSignature = ReleaseSignaturePath = ""; ReleaseTarget = ReleaseTarget.Everyone;
        await LoadReleasesAsync();
        return true;
    }, "릴리스를 업로드했습니다.");

    [RelayCommand]
    private Task PickUploadTargetAsync() => Run(async () =>
    {
        await LoadCustomersAsync(); // another admin may have added or deleted a group
        ReleaseTarget = _dialogs.PickReleaseTarget(GroupChoices.ToList(), ReleaseTarget) ?? ReleaseTarget;
        return false;
    }, "");

    /// <summary>From the button in the list. PCs start updating at once, so it asks first.</summary>
    [RelayCommand]
    private Task ChangeTargetAsync(ReleaseDto picked) => Run(async () =>
    {
        // Another admin may have changed the groups or the target: a group missing here would be dropped from the release.
        await LoadCustomersAsync();
        await LoadReleasesAsync();
        var r = Releases.FirstOrDefault(x => x.Id == picked.Id) ?? picked;
        if (_dialogs.PickReleaseTarget(GroupChoices.ToList(), r.Target) is not { } target) return false;
        var current = r.GroupIds.Where(id => GroupChoices.Any(g => g.Id == id)); // without deleted groups
        if (target.AllGroups == r.AllGroups && target.GroupIds.ToHashSet().SetEquals(current)) return false;
        var text = target.Describe(GroupChoices);
        if (!_dialogs.Confirm(r.Version + " 버전의 배포 대상을 바꾸시겠습니까?\n\n현재: " + r.TargetText + "\n변경: " + text, "배포 대상 변경")) return false;
        await Api.SendAsync(HttpMethod.Put, "api/admin/releases/" + r.Id, new { allGroups = target.AllGroups, groupIds = target.GroupIds });
        await LoadReleasesAsync();
        return true;
    }, "배포 대상을 변경했습니다.");

    /// <summary>An older release still goes to every target PC the newest one does not cover, e.g. while a fix is on a pilot group.</summary>
    [RelayCommand]
    private Task StopReleaseAsync(ReleaseDto r) => Run(async () =>
    {
        if (!_dialogs.Confirm(r.Version + " 버전의 배포를 중지하시겠습니까?\n\n현재 대상: " + r.TargetText
                + "\n아직 업데이트되지 않은 PC는 이 버전을 받지 않습니다. 이미 설치된 PC는 그대로 둡니다.\n이전 버전이라 중지하면 되돌릴 수 없습니다.",
                "배포 중지", defaultNo: true)) return false;
        await Api.SendAsync(HttpMethod.Put, "api/admin/releases/" + r.Id, new { allGroups = false, groupIds = Array.Empty<int>() });
        await LoadReleasesAsync();
        return true;
    }, "이전 버전의 배포를 중지했습니다.");

    // ---- settings ----
    [RelayCommand]
    private Task SaveSettingsAsync() => Run(async () =>
    {
        if (string.IsNullOrEmpty(ProtectionPassword) &&
            !_dialogs.Confirm("비밀번호가 비어 있습니다. Agent 제거 보호를 해제합니다. 계속하시겠습니까?", "Agent 보호 비밀번호", defaultNo: true)) return false;
        await Api.SendAsync(HttpMethod.Put, "api/admin/settings", new { agentProtectionPassword = ProtectionPassword });
        ProtectionPassword = "";
        return true;
    }, "Agent 보호 비밀번호를 저장했습니다. 모든 Agent에 전달됩니다.");
}
