using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Agent.Service
{
    /// <summary>
    /// Agent side of a TERMINAL session (DESIGN "터미널"): cmd/PowerShell as SYSTEM with redirected stdio. No PTY (Win7
    /// has no ConPTY), so full-screen programs and Ctrl+C do not work; the console restarts the shell instead
    /// (<see cref="MsgType.TerminalOpen"/> again), which kills the old shell's process tree.
    /// </summary>
    public sealed class TerminalSessionHandler
    {
        /// <summary>The shell and its kill-on-close job (zero when the job could not be set up: taskkill instead).</summary>
        private sealed class Shell
        {
            public Process Process;
            public IntPtr Job;
        }

        private const int ReadBufferChars = 4096;
        private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(10);
        private readonly EnvelopeConnection _conn;
        private readonly Encoding _encoding = Encoding.GetEncoding((int)NativeMethods.GetOEMCP()); // what cmd writes to a pipe
        private Shell _shell;

        public TerminalSessionHandler(EnvelopeConnection conn) { _conn = conn; }

        /// <summary>Process id of the running shell, 0 when none (tests).</summary>
        public int ShellProcessId { get { var s = Volatile.Read(ref _shell); return s == null ? 0 : s.Process.Id; } }

        public async Task RunAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var env = await _conn.ReceiveAsync(ct).ConfigureAwait(false);
                    if (env == null) return;
                    if (env.Type == MsgType.TerminalOpen) await OpenAsync(env.Unpack(TerminalOpen.Parser).Shell, ct).ConfigureAwait(false);
                    else if (env.Type == MsgType.TerminalInput) await InputAsync(env.Unpack(TerminalInput.Parser).Text, ct).ConfigureAwait(false);
                    else Log.Warn("terminal: ignored message " + env.Type);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                Kill(Interlocked.Exchange(ref _shell, null));
            }
        }

        private async Task OpenAsync(TerminalShell shell, CancellationToken ct)
        {
            Kill(Interlocked.Exchange(ref _shell, null));
            Process p;
            try
            {
                p = Process.Start(StartInfo(shell));
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException)
            {
                Log.Warn("terminal: shell start failed", ex);
                var error = new Error { Code = "shell_failed", Message = "셸을 시작할 수 없습니다: " + ex.Message };
                await _conn.SendAsync(MsgType.TerminalExit, new TerminalExit { ExitCode = -1, Error = error }, ct).ConfigureAwait(false);
                return;
            }
            var sh = new Shell { Process = p, Job = CreateKillJob(p) };
            Log.Info("terminal: " + shell + " started, pid " + p.Id + (sh.Job == IntPtr.Zero ? " (no job object)" : ""));
            Volatile.Write(ref _shell, sh);
            var pumps = Task.WhenAll(PumpAsync(p.StandardOutput, ct), PumpAsync(p.StandardError, ct));
            var _ = ReportExitAsync(sh, pumps, ct);
        }

        private ProcessStartInfo StartInfo(TerminalShell shell)
        {
            var sys = Environment.SystemDirectory;
            // No "-Command -": reading stdin interactively, PowerShell writes its prompt (current path) and echoes the line, like cmd.
            var psi = shell == TerminalShell.Powershell
                ? new ProcessStartInfo(Path.Combine(sys, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo -NoProfile -ExecutionPolicy Bypass")
                : new ProcessStartInfo(Path.Combine(sys, "cmd.exe"));
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = _encoding;
            psi.StandardErrorEncoding = _encoding;
            psi.WorkingDirectory = Path.GetPathRoot(sys);
            return psi;
        }

        private async Task PumpAsync(StreamReader reader, CancellationToken ct)
        {
            var buf = new char[ReadBufferChars];
            try
            {
                int n;
                while ((n = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                    await _conn.SendAsync(MsgType.TerminalOutput, new TerminalOutput { Text = new string(buf, 0, n) }, ct).ConfigureAwait(false);
            }
            catch (IOException) { } // pipe closed: the shell is gone
        }

        /// <summary>Only the current shell reports its exit: a shell killed by a restart or the session end stays quiet.</summary>
        /// <remarks>
        /// Output ends when every process holding the pipes is gone: a background child (start /b) keeps the shell
        /// "running" until it ends or the job is closed (restart, session end).
        /// </remarks>
        private async Task ReportExitAsync(Shell sh, Task pumps, CancellationToken ct)
        {
            var p = sh.Process;
            try
            {
                await pumps.ConfigureAwait(false);
                p.WaitForExit();
                if (Interlocked.CompareExchange(ref _shell, null, sh) != sh) return;
                CloseJob(sh);
                Log.Info("terminal: shell exited with " + p.ExitCode);
                await _conn.SendAsync(MsgType.TerminalExit, new TerminalExit { ExitCode = p.ExitCode }, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested) Log.Warn("terminal: output relay stopped", ex); // session ending = expected
            }
            finally
            {
                p.Dispose();
            }
        }

        private async Task InputAsync(string text, CancellationToken ct)
        {
            var sh = Volatile.Read(ref _shell);
            if (sh != null)
            {
                // Bytes, not StandardInput's writer: on .NET Framework its encoding follows the (absent) service console.
                var bytes = _encoding.GetBytes(text + "\r\n");
                try
                {
                    var stdin = sh.Process.StandardInput.BaseStream;
                    await stdin.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
                    // Not FlushAsync: that also waits until the shell has read the line, and a command that reads no input would
                    // block this loop, restart and session end included.
                    // ponytail: still blocks once about 4 KB of unread input fill the pipe; write from a separate queue if that happens.
                    stdin.Flush();
                    return;
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidOperationException) { } // exited meanwhile (ObjectDisposed included)
            }
            await _conn.SendAsync(MsgType.TerminalOutput, new TerminalOutput { Text = "[셸이 실행 중이 아닙니다. 다시 시작하세요.]\r\n" }, ct).ConfigureAwait(false);
        }

        /// <summary>Kills the shell and everything it started (a hung ping -t, an installer, a start /b child...).</summary>
        private static void Kill(Shell sh)
        {
            if (sh == null) return;
            if (CloseJob(sh)) return;
            var p = sh.Process;
            try
            {
                if (p.HasExited) return;
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"), "/T /F /PID " + p.Id)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                };
                using (var tk = Process.Start(psi)) tk.WaitForExit((int)KillTimeout.TotalMilliseconds);
                if (!p.WaitForExit((int)KillTimeout.TotalMilliseconds)) p.Kill();
                Log.Info("terminal: shell " + p.Id + " stopped");
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException)
            {
                Log.Warn("terminal: stopping the shell failed", ex);
            }
        }

        /// <summary>Closing a kill-on-close job ends every process in it. False when there was no job.</summary>
        private static bool CloseJob(Shell sh)
        {
            var job = Interlocked.Exchange(ref sh.Job, IntPtr.Zero);
            if (job == IntPtr.Zero) return false;
            NativeMethods.CloseHandle(job);
            return true;
        }

        /// <summary>
        /// Children inherit the job, so the shell's whole tree dies with it, even one whose parent already exited.
        /// Zero when unavailable (Win7 does not nest jobs: the service may already run in one).
        /// </summary>
        private static IntPtr CreateKillJob(Process p)
        {
            var job = NativeMethods.CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;
            var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION { LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE };
            if (NativeMethods.SetInformationJobObject(job, NativeMethods.JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf(info))
                && NativeMethods.AssignProcessToJobObject(job, p.Handle))
                return job;
            Log.Warn("terminal: job object unavailable (" + Marshal.GetLastWin32Error() + "), using taskkill");
            NativeMethods.CloseHandle(job);
            return IntPtr.Zero;
        }
    }
}
