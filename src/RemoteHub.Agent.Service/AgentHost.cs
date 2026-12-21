using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Agent.Service
{
    /// <summary>AG-01: load config → enroll if needed → keep /ws/agent connected with backoff.</summary>
    public sealed class AgentHost
    {
        private readonly AgentPaths _paths;
        private readonly Backoff _backoff = new Backoff();
        private readonly HeartbeatCollector _collector = new HeartbeatCollector();
        private AgentRuntime _runtime;
        private DeviceCredentials _unsaved; // enrolled but device.dat not written yet: the one-time code is already spent

        /// <summary>A connection must stay up this long before the reconnect backoff starts over.</summary>
        public static readonly TimeSpan StableConnection = TimeSpan.FromSeconds(30);

        public AgentHost(AgentPaths paths) { _paths = paths; }

        /// <summary>Abandoned upload parts are checked at start and once a day.</summary>
        public static readonly TimeSpan PartSweepInterval = TimeSpan.FromDays(1);

        public async Task RunAsync(CancellationToken ct)
        {
            if (_runtime == null) _runtime = new AgentRuntime(_paths);
            _ = Task.Run(() => SweepPartsAsync(ct));
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    TimeSpan delay;
                    try { delay = await RunOnceAsync(ct).ConfigureAwait(false); }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        Log.Error("agent loop failed", ex);
                        AgentStatus.Write(_paths, AgentStatus.Classify(ex), ex);
                        delay = _backoff.Next();
                    }
                    Liveness.Touch(_paths);
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            // Stopping disposes the connection, so the pending receive fails with ObjectDisposedException or IOException. Thrown from OnStop,
            // it would make Windows keep the disconnected service "running" and fail an MSI update or removal (1921).
            catch (Exception ex) when (ct.IsCancellationRequested) { Log.Info("connection ended by stop: " + ex.GetType().Name); }
            finally
            {
                if (_runtime != null) _runtime.StopAll();
            }
        }

        private async Task SweepPartsAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try { _runtime.SweepParts(); }
                    catch (Exception ex) { Log.Error("upload part cleanup failed", ex); }
                    await Task.Delay(PartSweepInterval, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        /// <summary>One connect attempt (incl. config load and enrollment). Returns the delay before the next attempt.</summary>
        private async Task<TimeSpan> RunOnceAsync(CancellationToken ct)
        {
            AgentSettings settings;
            try { settings = AgentSettings.Load(_paths.AgentJson); }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Error("config load failed", ex);
                AgentStatus.Write(_paths, AgentStatus.Error, ex);
                return Backoff.Max;
            }

            var creds = _unsaved ?? DeviceStore.Load(_paths.DeviceDat) ?? await EnrollAsync(settings, ct).ConfigureAwait(false);
            if (creds == null) return _backoff.Next();
            if (_unsaved != null) SaveEnrollment(settings);
            if (_runtime == null) _runtime = new AgentRuntime(_paths);
            _runtime.SetIdentity(settings, creds);

            Stopwatch up = null;
            try
            {
                var headers = new Dictionary<string, string> { { "Authorization", "Device " + creds.DeviceToken } };
                if (HardwareId.Value != null) headers[HardwareId.Header] = HardwareId.Value;
                using (var transport = await WsClient.ConnectAsync(settings.WsUri("/ws/agent"), headers, settings.CertPin, ct, settings.ProxyUri).ConfigureAwait(false))
                using (var conn = new EnvelopeConnection(transport, Channel.Control))
                using (ct.Register(conn.Dispose))
                {
                    _runtime.SetConnectedCertificate(transport.ServerCertFingerprint);
                    Log.Info("connected to " + settings.ServerUrl + " as device " + creds.DeviceId);
                    AgentStatus.Write(_paths, AgentStatus.Connected);
                    DropUnusedCode(settings);
                    up = Stopwatch.StartNew();
                    await new ControlSession(conn, _runtime, () => { Liveness.Touch(_paths); return _collector.Collect(); }).RunAsync(ct).ConfigureAwait(false);
                    Log.Info("control connection closed by server");
                    AgentStatus.Write(_paths, AgentStatus.Unreachable);
                }
            }
            // A code next to refused credentials means someone re-enrolls this PC (device.dat survives an uninstall). No "revoked" status
            // here: setup would show it as the result. The old credentials stay until the server accepts the code.
            catch (WsHandshakeException ex) when ((ex.StatusCode == 401 || ex.StatusCode == 409) && !string.IsNullOrEmpty(settings.EnrollCode))
            {
                Log.Warn("device token refused (" + ex.StatusCode + ") - enrolling with the new code");
                if (await EnrollAsync(settings, ct).ConfigureAwait(false) == null) return _backoff.Next();
                SaveEnrollment(settings);
                return TimeSpan.Zero;
            }
            catch (WsHandshakeException ex) when (ex.StatusCode == 401)
            {
                Log.Error("device token rejected (401, revoked?) - retrying every 60s");
                AgentStatus.Write(_paths, AgentStatus.Revoked, ex);
                return _backoff.Next(unauthorized: true);
            }
            catch (WsHandshakeException ex) when (ex.StatusCode == 409)
            {
                Log.Error("connection refused (409): this PC's hardware differs from the one registered for this device token "
                          + "(cloned image?). Re-enroll this PC, or ask an admin to reset the hardware id - retrying every 60s");
                AgentStatus.Write(_paths, AgentStatus.HardwareConflict, ex);
                return _backoff.Next(unauthorized: true);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Warn("control connection failed", ex);
                AgentStatus.Write(_paths, AgentStatus.Classify(ex), ex);
            }
            if (up != null && up.Elapsed >= StableConnection) _backoff.Reset();
            return _backoff.Next();
        }

        private async Task<DeviceCredentials> EnrollAsync(AgentSettings settings, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(settings.EnrollCode))
            {
                Log.Error("not enrolled and agent.json has no enrollCode");
                AgentStatus.Write(_paths, AgentStatus.InvalidCode);
                return null;
            }
            try
            {
                _unsaved = await ServerApi.EnrollAsync(settings, Environment.MachineName, HeartbeatCollector.OsDescription(), ct).ConfigureAwait(false);
                Log.Info("enrolled as device " + _unsaved.DeviceId);
                return _unsaved;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is TaskCanceledException && !ct.IsCancellationRequested)
            {
                Log.Error("enrollment failed", ex);
                AgentStatus.Write(_paths, AgentStatus.Classify(ex), ex);
                return null;
            }
        }

        /// <summary>The server accepted the stored credentials: a code left on disk would let a later revoked or cloned PC enroll itself again.</summary>
        private void DropUnusedCode(AgentSettings settings)
        {
            if (string.IsNullOrEmpty(settings.EnrollCode)) return;
            try
            {
                settings.EnrollCode = null;
                settings.Save(_paths.AgentJson);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Error("removing the unused enrollment code failed (will retry on the next connection)", ex);
            }
        }

        /// <summary>Persists fresh credentials; on failure they stay in memory and saving is retried on the next attempt.</summary>
        private void SaveEnrollment(AgentSettings settings)
        {
            try
            {
                DeviceStore.Save(_paths.DeviceDat, _unsaved);
                _unsaved = null;
                settings.EnrollCode = null;
                settings.Save(_paths.AgentJson);
            }
            catch (Exception ex)
            {
                Log.Error("saving enrollment failed (will retry)", ex);
            }
        }
    }

    /// <summary>Real <see cref="IAgentActions"/>: Helper processes, FILE relay connections, power, config, updates.</summary>
    public sealed class AgentRuntime : IAgentActions
    {
        private readonly AgentPaths _paths;
        private readonly HelperLauncher _helper = new HelperLauncher(HelperLauncher.DefaultExePath);
        private readonly Updater _updater;
        private readonly Dictionary<string, CancellationTokenSource> _fileSessions = new Dictionary<string, CancellationTokenSource>();
        private volatile AgentSettings _settings;
        private volatile DeviceCredentials _creds;

        private readonly PartRegistry _parts;

        public AgentRuntime(AgentPaths paths)
        {
            _paths = paths;
            _updater = new Updater(paths);
            _parts = new PartRegistry(paths.PartsList);
        }

        /// <summary>Deletes upload parts nobody resumed for 7 days (see <see cref="PartRegistry"/>).</summary>
        public void SweepParts() { _parts.Sweep(DateTime.UtcNow); }

        /// <summary>Per connection attempt: also gives updates that gave up (see <see cref="MaxInstallFailures"/>) a new chance.</summary>
        public void SetIdentity(AgentSettings settings, DeviceCredentials creds)
        {
            _settings = settings;
            _creds = creds;
            _installFailures.Clear();
        }

        private volatile string _connectedCert;

        /// <summary>Certificate of the current /ws/agent connection (it passed the pin check).</summary>
        public void SetConnectedCertificate(string fingerprint) { _connectedCert = fingerprint; }

        public bool StartStream(SessionStart start) { return _helper.StartStream(_settings.ServerUrl, _settings.CertPin, _settings.Proxy, start); }

        public void Thumbnails(ThumbnailRequest request) { _helper.StartThumbnails(_settings.ServerUrl, _settings.CertPin, _settings.Proxy, request); }

        public void StartRelaySession(SessionStart start)
        {
            var cts = new CancellationTokenSource();
            lock (_fileSessions) _fileSessions[start.SessionId] = cts;
            Task.Run(() => RunRelaySessionAsync(_settings, start, cts));
        }

        private async Task RunRelaySessionAsync(AgentSettings settings, SessionStart start, CancellationTokenSource cts)
        {
            var terminal = start.Kind == SessionKind.Terminal;
            var name = (terminal ? "terminal" : "file") + " session " + start.SessionId;
            try
            {
                var uri = settings.WsUri("/ws/relay?session_id=" + Uri.EscapeDataString(start.SessionId));
                var headers = new Dictionary<string, string> { { "Authorization", "Session " + start.AgentToken } };
                using (var transport = await WsClient.ConnectAsync(uri, headers, settings.CertPin, cts.Token, settings.ProxyUri).ConfigureAwait(false))
                using (var conn = new EnvelopeConnection(transport, terminal ? Channel.Terminal : Channel.File, start.SessionId))
                using (cts.Token.Register(conn.Dispose))
                {
                    Log.Info(name + " connected (admin " + start.AdminLogin + ")");
                    if (terminal) await new TerminalSessionHandler(conn).RunAsync(cts.Token).ConfigureAwait(false);
                    else await new FileSessionHandler(conn, parts: _parts).RunAsync(cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!cts.IsCancellationRequested) { Log.Warn(name + " failed", ex); }
            catch (Exception) { }
            finally
            {
                lock (_fileSessions) _fileSessions.Remove(start.SessionId);
                cts.Dispose();
                Log.Info(name + " ended");
            }
        }

        public void EndSession(string sessionId)
        {
            Log.Info("session end " + sessionId);
            _helper.Stop(sessionId);
            CancellationTokenSource cts;
            lock (_fileSessions)
                if (_fileSessions.TryGetValue(sessionId, out cts)) cts.Cancel();
        }

        public void SendSas()
        {
            Log.Info("SendSAS");
            SystemControl.SendSas();
        }

        public void Power(PowerAction action)
        {
            Log.Info("power command " + action);
            if (action == PowerAction.Reboot) SystemControl.Reboot();
            else if (action == PowerAction.Logoff && !SystemControl.LogoffConsole()) Log.Warn("logoff: no console session");
        }

        public void ApplyConfig(AgentConfig config)
        {
            ProtectionStore.Save(_paths.ProtectDat, config.ProtectionPasswordHash);
            ApplyCertPins(config);
        }

        /// <summary>
        /// Server certificate renewal: the server lists the current and the next pin; storing them lets this agent
        /// connect after the switch. A list without the certificate this connection uses is ignored, so a typo cannot
        /// lock the agent out.
        /// </summary>
        private void ApplyCertPins(AgentConfig config)
        {
            var settings = _settings;
            var pins = CertPinning.ParsePins(string.Join(",", config.CertPins));
            var merged = MergePins(settings == null ? null : settings.CertPin, pins, _connectedCert);
            if (merged == null) return;
            try
            {
                settings.CertPin = merged;
                settings.Save(_paths.AgentJson);
                Log.Info("server certificate pins updated: " + merged);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Error("saving certificate pins failed", ex);
            }
        }

        /// <summary>New pin string to store, or null to keep the current one (no list, unchanged, or missing the live certificate).</summary>
        public static string MergePins(string current, string[] offered, string connectedFingerprint)
        {
            if (offered == null || offered.Length == 0) return null;
            if (string.IsNullOrEmpty(connectedFingerprint) || Array.IndexOf(offered, connectedFingerprint.ToUpperInvariant()) < 0)
            {
                Log.Warn("server certificate pin list ignored: it does not include the certificate of this connection");
                return null;
            }
            var merged = string.Join(",", offered);
            return string.Equals(merged, string.Join(",", CertPinning.ParsePins(current)), StringComparison.Ordinal) ? null : merged;
        }

        /// <summary>After a failed install or download the same offer is retried once this has passed (e.g. msiexec 1618).</summary>
        public static readonly TimeSpan UpdateRetryDelay = TimeSpan.FromHours(1);
        /// <summary>
        /// Failed installs of one version before giving up on it until the next connection or a newer release
        /// (each retry downloads the whole package again).
        /// </summary>
        public const int MaxInstallFailures = 5;

        private volatile UpdateAvailable _lastOffer;
        private readonly InstallFailures _installFailures = new InstallFailures(MaxInstallFailures);

        public void Update(UpdateAvailable update)
        {
            if (_installFailures.GaveUp(update.Version))
            {
                Log.Warn("update " + update.Version + " ignored: failed " + MaxInstallFailures + " times (retried after reconnect or for a newer release)");
                return;
            }
            _lastOffer = update;
            var settings = _settings;
            var creds = _creds;
            Task.Run(async () =>
            {
                try
                {
                    var package = await _updater.DownloadAndVerifyAsync(update, settings, creds.DeviceToken, CancellationToken.None).ConfigureAwait(false);
                    if (package == null) return;
                    // msiexec restarts this service, which kills helpers and file sessions. The server holds offers
                    // while a session is active and offers again when the last one ends; this covers one starting
                    // during the download.
                    if (HasActiveSessions())
                    {
                        // Also offered again when the last session ends; the timer covers a session that outlives
                        // this connection's offers.
                        Log.Info("update " + update.Version + " deferred: a remote session is active");
                        package.Dispose();
                        RetryLater(update);
                        return;
                    }
                    _updater.Install(package, update.Version);
                    // Still running: a successful upgrade would have stopped this service.
                    RetryAfterFailure(update);
                }
                catch (Exception ex)
                {
                    Log.Error("update " + update.Version + " failed", ex);
                    RetryAfterFailure(update);
                }
            });
        }

        private void RetryAfterFailure(UpdateAvailable update)
        {
            var failures = _installFailures.Record(update.Version);
            if (failures >= MaxInstallFailures)
            {
                Log.Error("update " + update.Version + " failed " + failures + " times; giving up until the next connection or a newer release");
                return;
            }
            RetryLater(update);
        }

        /// <summary>Retries the offer after <see cref="UpdateRetryDelay"/> unless a newer offer arrived meanwhile.</summary>
        private void RetryLater(UpdateAvailable update)
        {
            Log.Info("update " + update.Version + " will be retried in " + UpdateRetryDelay.TotalMinutes + " min");
            Task.Delay(UpdateRetryDelay).ContinueWith(_ =>
            {
                if (ReferenceEquals(_lastOffer, update)) Update(update);
            }, TaskScheduler.Default);
        }

        private bool HasActiveSessions()
        {
            if (_helper.HasRunningStreams) return true;
            lock (_fileSessions) return _fileSessions.Values.Any(c => !c.IsCancellationRequested); // cancelled = ending
        }

        public void StopAll()
        {
            _helper.StopAll();
            lock (_fileSessions)
                foreach (var cts in _fileSessions.Values) cts.Cancel();
        }
    }
}
