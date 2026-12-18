using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Agent.Service
{
    /// <summary>
    /// status.json {state, error, at}: result of the last connection attempt, read by the client setup program to tell the
    /// installer whether this PC really reached the server. Never contains tokens or enrollment codes.
    /// </summary>
    public static class AgentStatus
    {
        public const string Connected = "connected";
        public const string InvalidCode = "invalid_code";
        public const string CertMismatch = "cert_mismatch";
        public const string Unreachable = "unreachable";
        public const string Revoked = "revoked";
        public const string HardwareConflict = "hardware_conflict";
        public const string Error = "error";
        private const int Unauthorized = 401, Conflict = 409;

        public static string Classify(Exception ex)
        {
            var enroll = ex as EnrollException;
            // 409 = the code's device name was taken by another device meanwhile: like a bad code, it needs a new one
            if (enroll != null) return enroll.StatusCode == Unauthorized || enroll.StatusCode == Conflict ? InvalidCode : Error;
            var ws = ex as WsHandshakeException;
            if (ws != null) return ws.StatusCode == Unauthorized ? Revoked : ws.StatusCode == Conflict ? HardwareConflict : Unreachable;
            bool network = false;
            for (var e = ex; e != null; e = e.InnerException)
            {
                var web = e as WebException;
                if (e is AuthenticationException || (web != null && web.Status == WebExceptionStatus.TrustFailure)) return CertMismatch;
                if (web != null || e is SocketException || e is IOException) network = true;
            }
            return network ? Unreachable : Error;
        }

        /// <summary>Best effort: a status that cannot be written must not stop the agent.</summary>
        public static void Write(AgentPaths paths, string state, Exception ex = null)
        {
            var d = new Dictionary<string, object>
            {
                { "state", state },
                { "error", ex == null ? "" : ex.GetType().Name + ": " + ex.Message },
                { "at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
            };
            try { AgentSettings.AtomicWrite(paths.StatusJson, Encoding.UTF8.GetBytes(Json.Serialize(d))); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.Warn("cannot write status.json", e); }
        }
    }
}
