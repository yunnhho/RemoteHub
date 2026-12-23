using System.Text.Json;

namespace RemoteHub.Console.Services;

/// <summary>Which server to use: console.json, deployed with the Console and not editable in the UI. Never passwords or tokens.</summary>
public sealed class ConsoleSettings
{
    public string ServerUrl { get; set; } = "https://localhost:8443";
    public string CertPin { get; set; } = "";

    /// <summary>Returns a Korean error message, or null when valid.</summary>
    public string? Validate()
    {
        if (!Uri.TryCreate(ServerUrl?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return "서버 주소는 https:// 로 시작하는 올바른 주소여야 합니다.";
        if (!Pins.All(p => p.Length == 64 && p.All(Uri.IsHexDigit)))
            return "인증서 지문은 SHA-256 16진수 64자리여야 합니다. 여러 개는 쉼표로 구분하세요.";
        return null;
    }

    public Uri BaseUri => new(ServerUrl.Trim().TrimEnd('/') + "/");

    /// <summary>Current and next certificate, comma separated (see CertPinning). Empty string = no pin (system validation).</summary>
    public string NormalizedPin => string.Join(',', Pins);

    private string[] Pins => (CertPin ?? "").Replace(":", "").Replace(" ", "").ToUpperInvariant()
        .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Maps https base + path to wss URI (path may contain a query).</summary>
    public Uri ToWebSocketUri(string pathAndQuery)
    {
        var b = new UriBuilder(new Uri(BaseUri, pathAndQuery.TrimStart('/')))
        {
            Scheme = "wss",
        };
        if (BaseUri.IsDefaultPort) b.Port = -1;
        return b.Uri;
    }
}

public sealed class SettingsStore
{
    private readonly string _path;

    public SettingsStore(string? path = null)
    {
        _path = path ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteHub", "console.json");
    }

    /// <summary>Missing file = defaults. Throws <see cref="InvalidDataException"/> (Korean message) when the file cannot be used.</summary>
    public ConsoleSettings Load()
    {
        try
        {
            if (!File.Exists(_path)) return new ConsoleSettings();
            return JsonSerializer.Deserialize<ConsoleSettings>(File.ReadAllText(_path), Json.Options) ?? new ConsoleSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("서버 설정 파일을 읽을 수 없습니다: " + _path, ex);
        }
    }
}
