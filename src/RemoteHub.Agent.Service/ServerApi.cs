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
    /// <summary>The server answered the enrollment request with an error status (401 = wrong, used or expired code).</summary>
    public sealed class EnrollException : HttpRequestException
    {
        public EnrollException(int statusCode, string message) : base(message) { StatusCode = statusCode; }
        public int StatusCode { get; private set; }
    }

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
        /// <exception cref="EnrollException">non-success status</exception>
        public static async Task<DeviceCredentials> EnrollAsync(AgentSettings settings, string machineName, string os, CancellationToken ct)
        {
            var body = Json.Serialize(new Dictionary<string, object> { { "code", settings.EnrollCode }, { "machineName", machineName }, { "os", os } });
            using (var http = CreateClient(settings, TimeSpan.FromSeconds(30)))
            using (var resp = await http.PostAsync("api/agent/enroll", new StringContent(body, Encoding.UTF8, "application/json"), ct).ConfigureAwait(false))
            {
                var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) throw new EnrollException((int)resp.StatusCode, "enroll failed: HTTP " + (int)resp.StatusCode + " " + Truncate(text));
                var d = Json.Parse(text);
                var id = Json.GetString(d, "deviceId");
                var token = Json.GetString(d, "deviceToken");
                if (id == null || token == null) throw new HttpRequestException("enroll response missing deviceId/deviceToken");
                return new DeviceCredentials(id, token);
            }
        }

        public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(30);

        /// <exception cref="TimeoutException">not complete within <paramref name="timeout"/></exception>
        public static async Task DownloadAsync(AgentSettings settings, string deviceToken, string relativePath, Stream destination,
            TimeSpan timeout, CancellationToken ct)
        {
            using (var http = CreateClient(settings, timeout))
            using (var req = new HttpRequestMessage(HttpMethod.Get, relativePath.TrimStart('/')))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Device", deviceToken);
                using (var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) throw new HttpRequestException("download failed: HTTP " + (int)resp.StatusCode);
                    // HttpClient.Timeout ends with the headers. Cancelling the copy is not enough on .NET Framework: a body that stops
                    // arriving is only given up when the response is closed.
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    using (limit.Token.Register(resp.Dispose))
                    {
                        limit.CancelAfter(timeout);
                        try
                        {
                            using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                await src.CopyToAsync(destination, 81920, limit.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
                        {
                            throw new TimeoutException("download not complete after " + timeout, ex);
                        }
                    }
                }
            }
        }

        private static string Truncate(string s) { return s == null || s.Length <= 200 ? s : s.Substring(0, 200); }
    }

    /// <summary>
    /// A downloaded, verified update MSI in its own random-named SYSTEM/Administrators-only folder. The file stays open
    /// (read-only, FileShare.Read) so it cannot be modified, replaced or deleted between verification and msiexec.
    /// Dispose releases the handle, deletes the folder and lets the next update start.
    /// </summary>
    public sealed class VerifiedPackage : IDisposable
    {
        private readonly string _dir;
        private readonly FileStream _handle;
        private readonly Action _release;

        internal VerifiedPackage(string path, string dir, FileStream handle, Action release)
        {
            Path = path;
            _dir = dir;
            _handle = handle;
            _release = release;
        }

        public string Path { get; private set; }

        public void Dispose()
        {
            _handle.Dispose();
            Updater.TryDeleteDir(_dir);
            _release();
        }
    }

    /// <summary>AG-06: download → SHA-256 → RSA PKCS#1 v1.5 SHA-256 signature (embedded public key) → msiexec.</summary>
    public sealed class Updater
    {
        /// <summary>See <see cref="ReleaseSignature.PublicKeyXml"/>.</summary>
        public const string PublicKeyXml = ReleaseSignature.PublicKeyXml;

        private readonly AgentPaths _paths;
        private readonly string _publicKeyXml;
        private readonly TimeSpan _downloadTimeout;
        private int _busy;

        /// <param name="downloadTimeout">for the whole package; default <see cref="ServerApi.DownloadTimeout"/></param>
        public Updater(AgentPaths paths, string publicKeyXml = PublicKeyXml, TimeSpan? downloadTimeout = null)
        {
            _paths = paths;
            _publicKeyXml = publicKeyXml;
            _downloadTimeout = downloadTimeout ?? ServerApi.DownloadTimeout;
        }

        public static bool IsNewer(string offered, string current)
        {
            Version a, b;
            return Version.TryParse(offered, out a) && Version.TryParse(current, out b) && a > b;
        }

        /// <summary>
        /// Checks the package hash and the signature over "&lt;version&gt;|&lt;sha256&gt;" (<see cref="ReleaseSignature"/>):
        /// the package must be the one signed for exactly this version. Never throws for bad input.
        /// </summary>
        public static bool Verify(byte[] package, string version, string sha256Hex, string signatureB64, string publicKeyXml = PublicKeyXml)
        {
            if (package == null) return false;
            using (var sha = SHA256.Create()) return VerifyHash(sha.ComputeHash(package), version, sha256Hex, signatureB64, publicKeyXml);
        }

        private static bool VerifyHash(byte[] hash, string version, string sha256Hex, string signatureB64, string publicKeyXml)
        {
            if (string.IsNullOrEmpty(sha256Hex)) return false;
            if (!string.Equals(BitConverter.ToString(hash).Replace("-", ""), sha256Hex.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            return ReleaseSignature.Verify(version, sha256Hex, signatureB64, publicKeyXml);
        }

        /// <summary>
        /// Downloads into a fresh random folder and verifies the bytes read through a handle that denies writers/deleters;
        /// returns the still-locked package, or null when there is nothing to do (not newer, or already in progress).
        /// </summary>
        /// <exception cref="InvalidDataException">hash or signature mismatch</exception>
        public async Task<VerifiedPackage> DownloadAndVerifyAsync(UpdateAvailable u, AgentSettings settings, string deviceToken, CancellationToken ct)
        {
            if (!IsNewer(u.Version, HeartbeatCollector.AgentVersion)) { Log.Info("update " + u.Version + " ignored (not newer)"); return null; }
            if (Interlocked.Exchange(ref _busy, 1) == 1) { Log.Info("update already in progress"); return null; }
            var dir = Path.Combine(_paths.UpdateDir, Guid.NewGuid().ToString("N"));
            FileStream held = null;
            VerifiedPackage result = null;
            try
            {
                Directory.CreateDirectory(_paths.UpdateDir);
                if (Directory.Exists(dir)) throw new IOException("update folder already exists: " + dir);
                Directory.CreateDirectory(dir, DataDir.LockedSecurity());
                var msi = Path.Combine(dir, "RemoteHub.Agent-" + SafeName(u.Version) + ".msi");
                using (var w = new FileStream(msi, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await ServerApi.DownloadAsync(settings, deviceToken, u.DownloadPath, w, _downloadTimeout, ct).ConfigureAwait(false);
                held = new FileStream(msi, FileMode.Open, FileAccess.Read, FileShare.Read);
                byte[] hash;
                using (var sha = SHA256.Create()) hash = sha.ComputeHash(held);
                if (!VerifyHash(hash, u.Version, u.Sha256Hex, u.SignatureB64, _publicKeyXml))
                    throw new InvalidDataException("hash or signature mismatch");
                result = new VerifiedPackage(msi, dir, held, () => Interlocked.Exchange(ref _busy, 0)); // busy until Install is done
                return result;
            }
            finally
            {
                if (result == null)
                {
                    if (held != null) held.Dispose();
                    TryDeleteDir(dir);
                    Interlocked.Exchange(ref _busy, 0);
                }
            }
        }

        public static readonly TimeSpan InstallWait = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Runs msiexec on the still-locked package and keeps the lock until msiexec exits (or <see cref="InstallWait"/>);
        /// a successful upgrade stops this service first, which releases it. Writes the upgrade marker that lets the old
        /// package's uninstall password check pass (<see cref="UninstallGuard"/>). Returning at all means it failed: gives msiexec's exit code, 0 = still running.
        /// </summary>
        public int Install(VerifiedPackage package, string version)
        {
            using (package)
            {
                var log = MsiLog(_paths, version);
                var args = "/i " + CommandLine.Quote(package.Path) + " /qn /norestart /l*v " + CommandLine.Quote(log);
                AgentSettings.AtomicWrite(_paths.UpgradeMarker, Encoding.ASCII.GetBytes(version));
                try
                {
                    Log.Info("starting msiexec " + args);
                    var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), args) { UseShellExecute = false, CreateNoWindow = true };
                    using (var p = Process.Start(psi))
                    {
                        if (p.WaitForExit((int)InstallWait.TotalMilliseconds))
                        {
                            Log.Warn("update " + version + ": msiexec exited with " + p.ExitCode + " and this service is still running (see " + log + ")");
                            return p.ExitCode;
                        }
                        Log.Warn("update " + version + ": msiexec still running after " + InstallWait.TotalMinutes + " min; releasing package lock");
                        return 0;
                    }
                }
                finally
                {
                    if (File.Exists(_paths.UpgradeMarker)) File.Delete(_paths.UpgradeMarker);
                }
            }
        }

        internal static string MsiLog(AgentPaths paths, string version) { return Path.Combine(paths.LogDir, "update-" + SafeName(version) + ".msi.txt"); }

        internal static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Warn("cannot delete " + dir, ex); }
        }

        private static string SafeName(string version)
        {
            var sb = new StringBuilder();
            foreach (var c in version ?? "") if (char.IsLetterOrDigit(c) || c == '.' || c == '-') sb.Append(c);
            return sb.Length == 0 ? "unknown" : sb.ToString();
        }
    }
}
