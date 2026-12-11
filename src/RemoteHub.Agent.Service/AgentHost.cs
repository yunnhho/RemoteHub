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

        public async Task RunAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    TimeSpan delay;
                    try { delay = await RunOnceAsync(ct).ConfigureAwait(false); }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        Log.Error("agent loop failed", ex);
                        delay = _backoff.Next();
                    }
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (_runtime != null) _runtime.StopAll();
            }
        }

        /// <summary>One connect attempt (incl. config load and enrollment). Returns the delay before the next attempt.</summary>
        private async Task<TimeSpan> RunOnceAsync(CancellationToken ct)
        {
            AgentSettings settings;
            try { settings = AgentSettings.Load(_paths.AgentJson); }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Error("config load failed", ex);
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
                    Log.Info("connected to " + settings.ServerUrl + " as device " + creds.DeviceId);
                    up = Stopwatch.StartNew();
                    await new ControlSession(conn, _runtime, _collector.Collect).RunAsync(ct).ConfigureAwait(false);
                    Log.Info("control connection closed by server");
                }
            }
            catch (WsHandshakeException ex) when (ex.StatusCode == 401)
            {
                Log.Error("device token rejected (401, revoked?) - retrying every 60s");
                return _backoff.Next(unauthorized: true);
            }
            catch (WsHandshakeException ex) when (ex.StatusCode == 409)
            {
                Log.Error("connection refused (409): this PC's hardware differs from the one registered for this device token "
                          + "(cloned image?). Re-enroll this PC, or ask an admin to reset the hardware id - retrying every 60s");
                return _backoff.Next(unauthorized: true);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Warn("control connection failed", ex);
            }
            if (up != null && up.Elapsed >= StableConnection) _backoff.Reset();
            return _backoff.Next();
        }

        private async Task<DeviceCredentials> EnrollAsync(AgentSettings settings, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(settings.EnrollCode))
            {
                Log.Error("not enrolled and agent.json has no enrollCode");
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
                return null;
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

        public AgentRuntime(AgentPaths paths)
        {
            _paths = paths;
            _updater = new Updater(paths);
        }

        public void SetIdentity(AgentSettings settings, DeviceCredentials creds)
        {
            _settings = settings;
            _creds = creds;
        }

        public bool StartStream(SessionStart start) { return _helper.StartStream(_settings.ServerUrl, _settings.CertPin, _settings.Proxy, start); }

        public void Thumbnails(ThumbnailRequest request) { _helper.StartThumbnails(_settings.ServerUrl, _settings.CertPin, _settings.Proxy, request); }

        public void StartFileSession(SessionStart start)
        {
            var cts = new CancellationTokenSource();
            lock (_fileSessions) _fileSessions[start.SessionId] = cts;
            Task.Run(() => RunFileSessionAsync(_settings, start, cts));
        }

        private async Task RunFileSessionAsync(AgentSettings settings, SessionStart start, CancellationTokenSource cts)
        {
            try
            {
                var uri = settings.WsUri("/ws/relay?session_id=" + Uri.EscapeDataString(start.SessionId));
                var headers = new Dictionary<string, string> { { "Authorization", "Session " + start.AgentToken } };
                using (var transport = await WsClient.ConnectAsync(uri, headers, settings.CertPin, cts.Token, settings.ProxyUri).ConfigureAwait(false))
                using (var conn = new EnvelopeConnection(transport, Channel.File, start.SessionId))
                using (cts.Token.Register(conn.Dispose))
                {
                    Log.Info("file session " + start.SessionId + " connected");
                    await new FileSessionHandler(conn).RunAsync(cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!cts.IsCancellationRequested) { Log.Warn("file session " + start.SessionId + " failed", ex); }
            catch (Exception) { }
            finally
            {
                lock (_fileSessions) _fileSessions.Remove(start.SessionId);
                cts.Dispose();
                Log.Info("file session " + start.SessionId + " ended");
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
        }

        /// <summary>After a failed install or download the same offer is retried once this has passed (e.g. msiexec 1618).</summary>
        public static readonly TimeSpan UpdateRetryDelay = TimeSpan.FromHours(1);

        private volatile UpdateAvailable _lastOffer;

        public void Update(UpdateAvailable update)
        {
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
                        Log.Info("update " + update.Version + " deferred: a remote session is active");
                        package.Dispose();
                        return;
                    }
                    _updater.Install(package, update.Version);
                    // Still running: a successful upgrade would have stopped this service.
                    RetryLater(update);
                }
                catch (Exception ex)
                {
                    Log.Error("update " + update.Version + " failed", ex);
                    RetryLater(update);
                }
            });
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
