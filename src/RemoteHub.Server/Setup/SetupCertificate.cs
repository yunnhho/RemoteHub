using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RemoteHub.Server.Setup;

/// <summary>Self-signed TLS certificate for a new install. Agents and Consoles trust it by its SHA-256 pin, not by a CA.</summary>
public static class SetupCertificate
{
    private const int KeyBits = 2048;
    private const int ValidYears = 10;

    public static byte[] CreatePfx(string host, string password)
    {
        using var key = RSA.Create(KeyBits);
        var name = new X500DistinguishedNameBuilder();
        name.AddCommonName("RemoteHub Server"); // the host goes in the SAN: a CN is limited to 64 characters
        var request = new CertificateRequest(name.Build(), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(host, out var ip)) san.AddIpAddress(ip);
        else san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // server authentication
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(ValidYears));
        return cert.Export(X509ContentType.Pfx, password);
    }

    /// <summary>The pin Agents and Consoles compare: SHA-256 of the DER certificate, upper-case hex.</summary>
    public static string Pin(string pfxPath, string? password)
    {
        using var cert = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password);
        return Convert.ToHexString(SHA256.HashData(cert.RawData));
    }
}
