using System.Collections.ObjectModel;
using System.Net.Http.Headers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;

namespace RemoteHub.Console.ViewModels;

public sealed partial class AdminViewModel
{
    public const int AuditPageSize = 100;
    /// <summary>A new release goes to a few PCs first; raise it once they are fine.</summary>
    public const int DefaultRollout = 10;
    public static int[] Rollouts { get; } = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100];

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
    [ObservableProperty] private int _releaseRollout = DefaultRollout;
    [ObservableProperty] private ReleaseDto? _selectedRelease;

    /// <summary>Set from the PasswordBox code-behind.</summary>
    public string ProtectionPassword { get; set; } = "";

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
        if (!_dialogs.Confirm("선택한 등록 코드를 삭제하시겠습니까?", "삭제")) return;
        await Api.SendAsync(HttpMethod.Delete, "api/admin/enroll-codes/" + c.Id, null);
        await LoadCodesAsync();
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
        foreach (var r in releases) r.IsLatest = releases.All(x => x.Id <= r.Id);
        Replace(Releases, releases);
    }

    [RelayCommand]
    private void PickPackage()
    {
        var files = _dialogs.PickFiles("MSI 패키지 (*.msi)|*.msi");
        if (files is { Length: > 0 }) ReleasePackagePath = files[0];
    }

    private const int MaxSignatureFileBytes = 64 * 1024;

    /// <summary>Takes the signature, and the version it was made for, from the file written with tools/sign-package.ps1.</summary>
    [RelayCommand]
    private Task PickSignatureAsync() => Run(async () =>
    {
        if (_dialogs.PickFiles("서명 파일 (*.txt)|*.txt") is not { Length: > 0 } files) return;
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
    });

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

        await using var file = File.OpenRead(ReleasePackagePath);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(ReleaseVersion.Trim()), "version");
        var pkg = new StreamContent(file);
        pkg.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(pkg, "package", Path.GetFileName(ReleasePackagePath));
        form.Add(new StringContent(ReleaseSignature.Trim()), "signature");
        form.Add(new StringContent(ReleaseRollout.ToString()), "rolloutPercent");
        await Api.SendMultipartAsync<ReleaseDto>("api/admin/releases", form);
        ReleaseVersion = ""; ReleasePackagePath = ""; ReleaseSignature = ReleaseSignaturePath = ""; ReleaseRollout = DefaultRollout;
        await LoadReleasesAsync();
    }, "릴리스를 업로드했습니다.");

    /// <summary>From the dropdown in the list. PCs start updating at once, so it asks first.</summary>
    public Task SetRolloutAsync(ReleaseDto r, int percent) => Run(async () =>
    {
        try
        {
            if (!_dialogs.Confirm(r.Version + " 버전의 배포 비율을 " + r.RolloutPercent + "%에서 " + percent + "%로 바꾸시겠습니까?", "배포 비율 변경")) return;
            await Api.SendAsync(HttpMethod.Put, "api/admin/releases/" + r.Id, new { rolloutPercent = percent });
            await LoadReleasesAsync();
            StatusText = "배포 비율을 변경했습니다.";
        }
        finally { Replace(Releases, Releases.ToList()); } // the dropdown shows the real value again after a refusal
    });

    // ---- settings ----
    [RelayCommand]
    private Task SaveSettingsAsync() => Run(async () =>
    {
        if (string.IsNullOrEmpty(ProtectionPassword) &&
            !_dialogs.Confirm("비밀번호가 비어 있습니다. Agent 제거 보호를 해제합니다. 계속하시겠습니까?", "Agent 보호 비밀번호")) return;
        await Api.SendAsync(HttpMethod.Put, "api/admin/settings", new { agentProtectionPassword = ProtectionPassword });
        ProtectionPassword = "";
    }, "Agent 보호 비밀번호를 저장했습니다. 모든 Agent에 전달됩니다.");
}
