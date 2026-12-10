using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Agent.Service
{
    /// <summary>HTTPS calls to the server: enrollment and update download. Cert pin and proxy from agent.json.</summary>
    public static class ServerApi
    {
        public static HttpClient CreateClient(AgentSettings settings, TimeSpan timeout)
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (msg, cert, chain, errors) => CertPinning.Validate(cert, errors, settings.CertPin),
            };
            if (settings.ProxyUri != null)
            {
                handler.Proxy = new WebProxy(settings.ProxyUri);
                handler.UseProxy = true;
            }
            return new HttpClient(handler) { BaseAddress = new Uri(settings.ServerUrl + "/"), Timeout = timeout };
        }

        /// <summary>POST /api/agent/enroll {code, machineName, os} → {deviceId, deviceToken}.</summary>
        /// <exception cref="HttpRequestException">non-success status (message carries the status code)</exception>
        public static async Task<DeviceCredentials> EnrollAsync(AgentSettings settings, string machineName, string os, CancellationToken ct)
        {
            var body = Json.Serialize(new Dictionary<string, object> { { "code", settings.EnrollCode }, { "machineName", machineName }, { "os", os } });
            using (var http = CreateClient(settings, TimeSpan.FromSeconds(30)))
            using (var resp = await http.PostAsync("api/agent/enroll", new StringContent(body, Encoding.UTF8, "application/json"), ct).ConfigureAwait(false))
            {
                var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) throw new HttpRequestException("enroll failed: HTTP " + (int)resp.StatusCode + " " + Truncate(text));
                var d = Json.Parse(text);
                var id = Json.GetString(d, "deviceId");
                var token = Json.GetString(d, "deviceToken");
                if (id == null || token == null) throw new HttpRequestException("enroll response missing deviceId/deviceToken");
                return new DeviceCredentials(id, token);
            }
        }

        public static async Task DownloadAsync(AgentSettings settings, string deviceToken, string relativePath, string destination, CancellationToken ct)
        {
            using (var http = CreateClient(settings, TimeSpan.FromMinutes(30)))
            using (var req = new HttpRequestMessage(HttpMethod.Get, relativePath.TrimStart('/')))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Device", deviceToken);
                using (var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) throw new HttpRequestException("download failed: HTTP " + (int)resp.StatusCode);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var dst = File.Create(destination))
                        await src.CopyToAsync(dst, 81920, ct).ConfigureAwait(false);
                }
            }
        }

        private static string Truncate(string s) { return s == null || s.Length <= 200 ? s : s.Substring(0, 200); }
    }

    /// <summary>AG-06: download → SHA-256 → RSA PKCS#1 v1.5 SHA-256 signature (embedded public key) → msiexec.</summary>
    public sealed class Updater
    {
        /// <summary>Dev key (3072-bit). Private half: secrets\update-signing-key.xml, signed by tools\sign-package.ps1.</summary>
        public const string PublicKeyXml =
            "<RSAKeyValue><Modulus>vHMnfAvCCgja54fd3bVDSnSdGd7NcrDOTnQhhfPW9OG7eAyQf3ZKT7A0mgeTjGF5A3Am972Nyc4+IA//V/Yk9LmCshBp96fTX58VzlBMk2psXgPovvY2qj0aTOX1oXeDgLHbFGDId2AMz7sb+Rq8QfRzpjGwiYie3jCBf1TnxGRc882IeljhDuOs10HwzkOxU0zk7alAn++TfRM7YJxgxHIvnB6CL1S/i2s9fxU2/EV53DiR4BxuJeWFlavKBvU/zuOSLq61Jq7jZSfuVopVPfCMABF/51kQzxOJt27cZb7ryYWRxuZLZCAxJYATN+QXYxki31gEwO1qcEVg7EKO0BMOsMacfYIGdbxQ8KT+Mf5iSOA8SEIJltinA4KzlgBk5nTkNbpjsAEY+0nAwYoZGwWXW9iT9n4JlaO8l6a8xrGvMycSkD9u5k55SuK88cyF43dEb+WWSZGMqb0LsiyIfv/8HINIPaqucEZxs7GDvAROCP+CykrSIK3hvvAI5aLp</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>";

        private readonly AgentPaths _paths;
        private readonly string _publicKeyXml;
        private int _busy;

        public Updater(AgentPaths paths, string publicKeyXml = PublicKeyXml)
        {
            _paths = paths;
            _publicKeyXml = publicKeyXml;
        }

        public static bool IsNewer(string offered, string current)
        {
            Version a, b;
            return Version.TryParse(offered, out a) && Version.TryParse(current, out b) && a > b;
        }

        /// <summary>Checks hash and signature of the package bytes. Never throws for bad input.</summary>
        public static bool Verify(byte[] package, string sha256Hex, string signatureB64, string publicKeyXml = PublicKeyXml)
        {
            if (package == null || string.IsNullOrEmpty(sha256Hex) || string.IsNullOrEmpty(signatureB64)) return false;
            using (var sha = SHA256.Create())
                if (!string.Equals(BitConverter.ToString(sha.ComputeHash(package)).Replace("-", ""), sha256Hex.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;
            byte[] sig;
            try { sig = Convert.FromBase64String(signatureB64); }
            catch (FormatException) { return false; }
            using (var rsa = new RSACng())
            {
                rsa.FromXmlString(publicKeyXml);
                return rsa.VerifyData(package, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
        }

        /// <summary>Downloads and verifies; returns the MSI path or null (reason logged). Failures are retried on the next connection.</summary>
        public async Task<string> DownloadAndVerifyAsync(UpdateAvailable u, AgentSettings settings, string deviceToken, CancellationToken ct)
        {
            if (!IsNewer(u.Version, HeartbeatCollector.AgentVersion)) { Log.Info("update " + u.Version + " ignored (not newer)"); return null; }
            if (Interlocked.Exchange(ref _busy, 1) == 1) { Log.Info("update already in progress"); return null; }
            try
            {
                var msi = Path.Combine(_paths.UpdateDir, "RemoteHub.Agent-" + SafeName(u.Version) + ".msi");
                await ServerApi.DownloadAsync(settings, deviceToken, u.DownloadPath, msi, ct).ConfigureAwait(false);
                if (Verify(File.ReadAllBytes(msi), u.Sha256Hex, u.SignatureB64, _publicKeyXml)) return msi;
                Log.Error("update " + u.Version + " rejected: hash or signature mismatch");
                File.Delete(msi);
                return null;
            }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }

        /// <summary>Detached msiexec; the MSI stops/restarts this service.</summary>
        public void Install(string msi, string version)
        {
            var log = Path.Combine(_paths.LogDir, "update-" + SafeName(version) + ".msi.txt");
            var args = "/i " + CommandLine.Quote(msi) + " /qn /norestart /l*v " + CommandLine.Quote(log);
            Log.Info("starting msiexec " + args);
            using (Process.Start(new ProcessStartInfo("msiexec.exe", args) { UseShellExecute = false, CreateNoWindow = true })) { }
        }

        private static string SafeName(string version)
        {
            var sb = new StringBuilder();
            foreach (var c in version ?? "") if (char.IsLetterOrDigit(c) || c == '.' || c == '-') sb.Append(c);
            return sb.Length == 0 ? "unknown" : sb.ToString();
        }
    }
}
