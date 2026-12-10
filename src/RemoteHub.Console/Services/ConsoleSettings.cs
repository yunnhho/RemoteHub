using System.Text.Json;

namespace RemoteHub.Console.Services;

/// <summary>Only server URL and certificate pin are persisted. Never passwords or tokens.</summary>
public sealed class ConsoleSettings
{
    public string ServerUrl { get; set; } = "https://localhost:8443";
    public string CertPin { get; set; } = "";

    /// <summary>Returns a Korean error message, or null when valid.</summary>
    public string? Validate()
    {
        if (!Uri.TryCreate(ServerUrl?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return "서버 주소는 https:// 로 시작하는 올바른 주소여야 합니다.";
        var pin = NormalizedPin;
        if (pin.Length != 0 && (pin.Length != 64 || !pin.All(Uri.IsHexDigit)))
            return "인증서 지문은 SHA-256 16진수 64자리여야 합니다.";
        return null;
    }

    public Uri BaseUri => new(ServerUrl.Trim().TrimEnd('/') + "/");

    /// <summary>Empty string = no pin (system validation).</summary>
    public string NormalizedPin => (CertPin ?? "").Replace(":", "").Replace(" ", "").Trim().ToUpperInvariant();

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

    public ConsoleSettings Load()
    {
        try
        {
            if (!File.Exists(_path)) return new ConsoleSettings();
            return JsonSerializer.Deserialize<ConsoleSettings>(File.ReadAllText(_path), Json.Options) ?? new ConsoleSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new ConsoleSettings(); // corrupt/unreadable settings fall back to defaults
        }
    }

    public void Save(ConsoleSettings settings)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, JsonSerializer.Serialize(
            new ConsoleSettings { ServerUrl = settings.ServerUrl.Trim(), CertPin = settings.NormalizedPin }, Json.Options));
    }
}
