using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using RemoteHub.Console.Models;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Services;

public sealed class ApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string Code { get; }
    public ApiException(HttpStatusCode status, string code, string message) : base(message)
    {
        StatusCode = status;
        Code = code;
    }
}

/// <summary>REST client for the server. Reports 401 on authenticated calls through <see cref="Unauthorized"/>.</summary>
public sealed class ApiClient : IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(10);
    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;
    public string? Token { get; set; }
    public event Action? Unauthorized;

    /// <param name="timeout">Per-request timeout for ordinary calls (default 30 s); release uploads use <see cref="UploadTimeout"/>.</param>
    public ApiClient(HttpMessageHandler handler, Uri baseAddress, TimeSpan? timeout = null)
    {
        _http = new HttpClient(handler, disposeHandler: true) { BaseAddress = baseAddress, Timeout = Timeout.InfiniteTimeSpan };
        _timeout = timeout ?? DefaultTimeout;
    }

    public static ApiClient Create(ConsoleSettings settings)
    {
        var pin = settings.NormalizedPin;
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (req, cert, chain, errors) => CertPinning.Validate(cert, errors, pin),
        };
        return new ApiClient(handler, settings.BaseUri);
    }

    // ---- auth ----
    public Task<LoginResponse> LoginAsync(string login, string password, CancellationToken ct = default) =>
        SendAsync<LoginResponse>(HttpMethod.Post, "api/auth/login", new { login, password }, ct, authFailureIsExpiry: false);

    /// <summary>An expired token on logout is not an expiry event: the user is leaving anyway.</summary>
    public Task LogoutAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Post, "api/auth/logout", null, ct, authFailureIsExpiry: false);

    // ---- queries ----
    public Task<List<TreeCustomer>> GetTreeAsync(CancellationToken ct = default) => GetAsync<List<TreeCustomer>>("api/tree", ct);
    public Task<List<DeviceDto>> GetDevicesAsync(CancellationToken ct = default) => GetAsync<List<DeviceDto>>("api/devices", ct);
    public Task<DeviceDto> GetDeviceAsync(string id, CancellationToken ct = default) => GetAsync<DeviceDto>("api/devices/" + Uri.EscapeDataString(id), ct);

    public Task<T> GetAsync<T>(string path, CancellationToken ct = default) => SendAsync<T>(HttpMethod.Get, path, null, ct);

    public async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct = default, bool authFailureIsExpiry = true)
    {
        using var resp = await SendRawAsync(method, path, body == null ? null : JsonContent.Create(body, options: Json.Options), ct, authFailureIsExpiry, _timeout);
        var result = await resp.Content.ReadFromJsonAsync<T>(Json.Options, ct);
        return result ?? throw new ApiException(resp.StatusCode, "empty", "서버 응답이 비어 있습니다.");
    }

    public async Task SendAsync(HttpMethod method, string path, object? body, CancellationToken ct = default, bool authFailureIsExpiry = true)
    {
        using var _ = await SendRawAsync(method, path, body == null ? null : JsonContent.Create(body, options: Json.Options), ct, authFailureIsExpiry, _timeout);
    }

    public async Task<T> SendMultipartAsync<T>(string path, MultipartFormDataContent content, CancellationToken ct = default)
    {
        using var resp = await SendRawAsync(HttpMethod.Post, path, content, ct, true, UploadTimeout);
        return await resp.Content.ReadFromJsonAsync<T>(Json.Options, ct)
            ?? throw new ApiException(resp.StatusCode, "empty", "서버 응답이 비어 있습니다.");
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct, bool authFailureIsExpiry, TimeSpan timeout)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        using var req = new HttpRequestMessage(method, path) { Content = content };
        if (!string.IsNullOrEmpty(Token)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, timeoutCts.Token);
        }
        catch (HttpRequestException ex)
        {
            throw new ApiException(0, "network", "서버에 연결할 수 없습니다. 서버 설정 파일(%APPDATA%\\RemoteHub\\console.json)의 주소와 인증서 지문을 확인하세요. (" + ex.Message + ")");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiException(HttpStatusCode.RequestTimeout, "timeout", "서버 응답 시간이 초과되었습니다.");
        }
        if (resp.IsSuccessStatusCode) return resp;

        var error = await ParseErrorAsync(resp, ct);
        resp.Dispose();
        if (error.StatusCode == HttpStatusCode.Unauthorized && authFailureIsExpiry) Unauthorized?.Invoke();
        throw error;
    }

    internal static async Task<ApiException> ParseErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        string code = "", message = "";
        try
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                code = Str(root, "code") ?? Str(root, "error") ?? "";
                message = Str(root, "message") ?? Str(root, "detail") ?? Str(root, "title") ?? "";
            }
        }
        catch (JsonException) { /* non-JSON error body: fall back to status text */ }
        if (message == code) message = CodeText(code); // the server had no text of its own
        // Unlike other server failures this one says what happened: nothing was changed.
        if (code == "audit_unavailable" && message.Length > 0) return new ApiException(resp.StatusCode, code, message);
        return new ApiException(resp.StatusCode, code, KoreanMessage(resp.StatusCode, message));
    }

    /// <summary>"" for a code without a text here: the status decides.</summary>
    private static string CodeText(string code) => code switch
    {
        "name_taken" => "이미 사용 중인 이름입니다. 다른 이름을 입력하세요.",
        "login_taken" => "이미 사용 중인 아이디입니다. 다른 아이디를 입력하세요.",
        "invalid_login" => "아이디는 영문, 숫자, 마침표(.), 밑줄(_), @, 하이픈(-)만으로 2~100자여야 합니다.",
        "invalid_name" => "이름이 비어 있거나 너무 깁니다. (최대 200자)",
        "version_exists" => "이미 업로드한 버전입니다. 버전을 확인하세요.",
        "invalid_version" => "버전 형식이 올바르지 않습니다. (예: 1.2.0)",
        "invalid_signature" => "서명 파일의 내용이 올바르지 않습니다.",
        "invalid_package" => "MSI 패키지 파일이 비어 있습니다.",
        "invalid_scope_id" => "없어진 그룹이 있습니다. 목록을 새로고침한 뒤 다시 저장하세요.",
        "audit_unavailable" => "서버가 감사 기록을 남길 수 없어 실행하지 않았습니다. 잠시 후 다시 시도하세요.",
        _ => "",
    };

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static string KoreanMessage(HttpStatusCode status, string serverMessage)
    {
        return status switch
        {
            HttpStatusCode.Unauthorized => "인증에 실패했거나 세션이 만료되었습니다.",
            HttpStatusCode.Forbidden => "이 작업을 수행할 권한이 없습니다.",
            HttpStatusCode.NotFound => "대상을 찾을 수 없습니다.",
            HttpStatusCode.Conflict => string.IsNullOrEmpty(serverMessage) ? "이미 존재하거나 충돌하는 항목입니다." : serverMessage,
            HttpStatusCode.Locked => "계정이 잠겨 있습니다. 잠시 후 다시 시도하거나 관리자에게 문의하세요.",
            HttpStatusCode.TooManyRequests => "요청이 너무 많습니다. 잠시 후 다시 시도하세요.",
            HttpStatusCode.BadRequest => string.IsNullOrEmpty(serverMessage) ? "요청 값이 올바르지 않습니다." : serverMessage,
            >= HttpStatusCode.InternalServerError => "서버 오류가 발생했습니다. (" + (int)status + ")",
            _ => string.IsNullOrEmpty(serverMessage) ? "요청이 실패했습니다. (" + (int)status + ")" : serverMessage,
        };
    }

    public void Dispose() => _http.Dispose();
}
