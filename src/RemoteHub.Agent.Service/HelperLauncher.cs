using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using RemoteHub.Protocol;

namespace RemoteHub.Agent.Service
{
    /// <summary>
    /// Command lines for RemoteHub.Agent.Helper.exe (DESIGN "원격 세션" step 3 and "썸네일"). The one-time token is not on
    /// the command line (process-creation auditing and EDR tools log command lines): it goes in <see cref="TokenVariable"/>.
    /// </summary>
    public static class HelperArgs
    {
        public const string ExeName = "RemoteHub.Agent.Helper.exe";
        /// <summary>Environment variable of the Helper process carrying the one-time relay/upload token.</summary>
        public const string TokenVariable = "REMOTEHUB_TOKEN";

        /// <param name="proxy">agent.json proxy; empty = direct (Helper treats "" as none)</param>
        public static string Relay(string serverUrl, string pin, string proxy, SessionStart s)
        {
            return CommandLine.Join(new[]
            {
                "--relay", "--server", serverUrl, "--pin", pin ?? "", "--session", s.SessionId,
                "--monitor", s.Monitor.ToString(CultureInfo.InvariantCulture),
                "--mode", s.Mode == SessionMode.View ? "view" : "control", "--admin", s.AdminLogin ?? "", "--proxy", proxy ?? "",
            });
        }

        public static string Thumbnails(string serverUrl, string pin, string proxy, ThumbnailRequest r)
        {
            int maxWidth = r.MaxWidth > 0 ? r.MaxWidth : 320;
            return CommandLine.Join(new[]
            {
                "--thumbnails", "--server", serverUrl, "--pin", pin ?? "", "--request", r.RequestId,
                "--max-width", maxWidth.ToString(CultureInfo.InvariantCulture), "--proxy", proxy ?? "",
            });
        }
    }

    public static class CommandLine
    {
        public static string Join(IEnumerable<string> args) { return string.Join(" ", args.Select(Quote)); }

        /// <summary>Quotes one argument so CommandLineToArgvW / the CRT parse it back unchanged.</summary>
        public static string Quote(string arg)
        {
            arg = arg ?? "";
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;
            var sb = new StringBuilder("\"");
            int backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') sb.Append('\\', backslashes * 2 + 1);
                else sb.Append('\\', backslashes);
                backslashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', backslashes * 2).Append('"');
            return sb.ToString();
        }
    }

    /// <summary>Starts the Helper in the active console session and tracks it per relay session.</summary>
    public sealed class HelperLauncher
    {
        private readonly string _exePath;
        private readonly Dictionary<string, Process> _bySession = new Dictionary<string, Process>();
        private readonly List<Task> _stopping = new List<Task>(); // also guarded by _bySession
        private Process _thumbnails;

        /// <summary>
        /// The relay connection is closed before the session end arrives here; the Helper then releases the keys and mouse
        /// buttons the Console held down and exits (up to about 100 ms). Killed earlier, they would stay pressed.
        /// </summary>
        private const int ExitGraceMs = 1000;
        private const int KillWaitMs = 2000;

        public HelperLauncher(string exePath) { _exePath = exePath; }

        public static string DefaultExePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, HelperArgs.ExeName); }
        }

        /// <summary>
        /// Also works with nobody logged on: the Helper runs as SYSTEM and follows the input desktop to the logon screen.
        /// False when there is no console session, e.g. during a session switch (caller sends SessionEnd no_user_session).
        /// </summary>
        public bool StartStream(string serverUrl, string pin, string proxy, SessionStart s)
        {
            var session = Sessions.ActiveConsoleSessionId();
            if (session == null) return false;
            var p = Launch(session.Value, HelperArgs.Relay(serverUrl, pin, proxy, s), s.AgentToken);
            lock (_bySession)
            {
                Stop(s.SessionId);
                _bySession[s.SessionId] = p;
            }
            p.Exited += (sender, e) => Forget(s.SessionId, p);
            p.EnableRaisingEvents = true; // fires at once if it already exited
            Log.Info("helper started for session " + s.SessionId + " pid " + p.Id);
            return true;
        }

        /// <summary>At most one thumbnail Helper at a time: requests arriving while one runs are dropped (the server times them out).</summary>
        public void StartThumbnails(string serverUrl, string pin, string proxy, ThumbnailRequest r)
        {
            lock (_bySession)
            {
                if (_thumbnails != null)
                {
                    if (IsRunning(_thumbnails)) { Log.Info("thumbnail " + r.RequestId + " dropped: previous thumbnail helper still running"); return; }
                    _thumbnails.Dispose();
                    _thumbnails = null;
                }
                var session = Sessions.ActiveConsoleSessionId();
                if (session == null) { Log.Warn("thumbnail " + r.RequestId + ": no console session"); return; }
                _thumbnails = Launch(session.Value, HelperArgs.Thumbnails(serverUrl, pin, proxy, r), r.UploadToken);
            }
        }

        /// <summary>
        /// True while a stream Helper (remote session) is running. One that exited leaves the list by itself (<see cref="Forget"/>);
        /// asking the process under this lock could deadlock with that.
        /// </summary>
        public bool HasRunningStreams
        {
            get { lock (_bySession) return _bySession.Count > 0; }
        }

        private static bool IsRunning(Process p)
        {
            try { return !p.HasExited; }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException) { return false; }
        }

        /// <summary>Returns at once: the Helper ends (or is killed) in the background.</summary>
        public void Stop(string sessionId)
        {
            lock (_bySession)
            {
                Process p;
                if (!_bySession.TryGetValue(sessionId, out p)) return;
                _bySession.Remove(sessionId);
                _stopping.RemoveAll(t => t.IsCompleted);
                _stopping.Add(Task.Run(() => End(p, sessionId)));
            }
        }

        private static void End(Process p, string sessionId)
        {
            using (p)
            {
                try
                {
                    if (p.WaitForExit(ExitGraceMs)) { Log.Info("helper ended for session " + sessionId); return; }
                    p.Kill();
                    p.WaitForExit(KillWaitMs);
                    Log.Info("helper killed for session " + sessionId);
                }
                catch (Win32Exception ex) { Log.Warn("helper kill failed", ex); }
                catch (InvalidOperationException) { } // exited meanwhile
            }
        }

        /// <summary>A Helper exited on its own (relay closed): drop it so it does not linger until the next Stop.</summary>
        private void Forget(string sessionId, Process p)
        {
            lock (_bySession)
            {
                Process current;
                if (!_bySession.TryGetValue(sessionId, out current) || current != p) return; // already stopped or replaced
                _bySession.Remove(sessionId);
                p.Dispose();
            }
        }

        /// <summary>For the service stop: returns when the Helpers are gone, including those whose session just ended.</summary>
        public void StopAll()
        {
            Task[] stopping;
            lock (_bySession)
            {
                foreach (var id in _bySession.Keys.ToList()) Stop(id);
                stopping = _stopping.ToArray();
                StopThumbnails();
            }
            Task.WaitAll(stopping, ExitGraceMs + KillWaitMs);
        }

        private void StopThumbnails()
        {
            if (_thumbnails == null) return;
            try { if (!_thumbnails.HasExited) _thumbnails.Kill(); }
            catch (Win32Exception ex) { Log.Warn("thumbnail helper kill failed", ex); }
            catch (InvalidOperationException) { }
            _thumbnails.Dispose();
            _thumbnails = null;
        }

        /// <summary>
        /// SYSTEM token copy with TokenSessionId = console session → CreateProcessAsUser on winsta0\default.
        /// Below-normal priority: capture/encode must yield the CPU to the PC's production software (MES, equipment control).
        /// </summary>
        [ExcludeFromCodeCoverage]
        private Process Launch(uint sessionId, string args, string token)
        {
            // Debug path (`--console` as a normal user): no SYSTEM token to retarget, so start in our own session.
            if (!System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem)
            {
                var psi = new ProcessStartInfo(_exePath, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(_exePath) };
                psi.EnvironmentVariables[HelperArgs.TokenVariable] = token ?? "";
                return Process.Start(psi);
            }
            IntPtr self = IntPtr.Zero, dup = IntPtr.Zero, env = IntPtr.Zero, block = IntPtr.Zero;
            try
            {
                if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), NativeMethods.TOKEN_ALL_ACCESS, out self)) throw new Win32Exception();
                if (!NativeMethods.DuplicateTokenEx(self, NativeMethods.MAXIMUM_ALLOWED, IntPtr.Zero, NativeMethods.SecurityImpersonation, NativeMethods.TokenPrimary, out dup))
                    throw new Win32Exception();
                if (!NativeMethods.SetTokenInformation(dup, NativeMethods.TokenSessionId, ref sessionId, sizeof(uint))) throw new Win32Exception();
                NativeMethods.CreateEnvironmentBlock(out env, dup, false);
                block = Marshal.StringToHGlobalUni(EnvironmentBlock.With(EnvironmentBlock.Read(env), HelperArgs.TokenVariable, token ?? ""));
                var si = new NativeMethods.STARTUPINFO { cb = Marshal.SizeOf(typeof(NativeMethods.STARTUPINFO)), lpDesktop = @"winsta0\default" };
                NativeMethods.PROCESS_INFORMATION pi;
                var cmd = CommandLine.Quote(_exePath) + " " + args;
                if (!NativeMethods.CreateProcessAsUser(dup, _exePath, cmd, IntPtr.Zero, IntPtr.Zero, false, NativeMethods.CREATE_UNICODE_ENVIRONMENT | NativeMethods.BELOW_NORMAL_PRIORITY_CLASS,
                        block, Path.GetDirectoryName(_exePath), ref si, out pi))
                    throw new Win32Exception();
                try
                {
                    var p = Process.GetProcessById(pi.dwProcessId);
                    var unused = p.Handle; // open our own handle while pi.hProcess still pins the PID (no reuse races in HasExited/Kill)
                    return p;
                }
                finally
                {
                    NativeMethods.CloseHandle(pi.hThread);
                    NativeMethods.CloseHandle(pi.hProcess);
                }
            }
            finally
            {
                if (block != IntPtr.Zero) Marshal.FreeHGlobal(block);
                if (env != IntPtr.Zero) NativeMethods.DestroyEnvironmentBlock(env);
                if (dup != IntPtr.Zero) NativeMethods.CloseHandle(dup);
                if (self != IntPtr.Zero) NativeMethods.CloseHandle(self);
            }
        }
    }

    /// <summary>Unicode environment blocks for CreateProcessAsUser: "NAME=value\0...\0\0".</summary>
    public static class EnvironmentBlock
    {
        /// <summary>Entries of a native block (as made by CreateEnvironmentBlock); empty for IntPtr.Zero.</summary>
        public static List<string> Read(IntPtr block)
        {
            var entries = new List<string>();
            if (block == IntPtr.Zero) return entries;
            var offset = 0;
            while (true)
            {
                var entry = Marshal.PtrToStringUni(IntPtr.Add(block, offset));
                if (string.IsNullOrEmpty(entry)) return entries;
                entries.Add(entry);
                offset += (entry.Length + 1) * 2;
            }
        }

        /// <summary>Block text with <paramref name="name"/> set to <paramref name="value"/> (replacing an existing entry).</summary>
        public static string With(IEnumerable<string> entries, string name, string value)
        {
            var prefix = name + "=";
            var sb = new StringBuilder();
            foreach (var e in entries)
                if (!e.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) sb.Append(e).Append('\0');
            sb.Append(prefix).Append(value).Append('\0').Append('\0');
            return sb.ToString();
        }
    }
}
