using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    /// <summary>Runs a real cmd.exe: output, exit code, restart and cleanup.</summary>
    public class TerminalSessionHandlerTests : IDisposable
    {
        private readonly FakeTransport _transport = new FakeTransport();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Task _run;
        private readonly TerminalSessionHandler _handler;

        public TerminalSessionHandlerTests()
        {
            _handler = new TerminalSessionHandler(new EnvelopeConnection(_transport, Channel.Terminal, "t1"));
            _run = _handler.RunAsync(_cts.Token);
        }

        public void Dispose()
        {
            _cts.Cancel();
            _transport.Dispose();
            _run.Wait(10000);
        }

        /// <summary>Collects output until <paramref name="marker"/> shows up; returns the exit message if one came first.</summary>
        private string OutputUntil(string marker)
        {
            var sb = new StringBuilder();
            while (sb.ToString().IndexOf(marker, StringComparison.OrdinalIgnoreCase) < 0)
            {
                var env = _transport.Next(10000);
                Assert.Equal(Channel.Terminal, env.Channel);
                if (env.Type == MsgType.TerminalOutput) sb.Append(TerminalOutput.Parser.ParseFrom(env.Payload).Text);
                else throw new Xunit.Sdk.XunitException("unexpected " + env.Type + " after: " + sb);
            }
            return sb.ToString();
        }

        private TerminalExit NextExit()
        {
            while (true)
            {
                var env = _transport.Next(10000);
                if (env.Type == MsgType.TerminalExit) return TerminalExit.Parser.ParseFrom(env.Payload);
            }
        }

        [Fact]
        public void Cmd_RunsInput_AndReportsExitCode()
        {
            _transport.Push(MsgType.TerminalOpen, new TerminalOpen { Shell = TerminalShell.Cmd }, Channel.Terminal);
            _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "echo rh-%COMPUTERNAME%-ok" }, Channel.Terminal);
            OutputUntil("rh-" + Environment.MachineName + "-ok"); // cmd echoes the unexpanded line first

            _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "exit 7" }, Channel.Terminal);
            var exit = NextExit();
            Assert.Equal(7, exit.ExitCode);
            Assert.Null(exit.Error);
        }

        [Fact]
        public void PowerShell_RunsEachLine()
        {
            _transport.Push(MsgType.TerminalOpen, new TerminalOpen { Shell = TerminalShell.Powershell }, Channel.Terminal);
            _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "'ps-' + (40 + 2)" }, Channel.Terminal);
            OutputUntil("ps-42");
            _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "'ps-' + (50 + 1)" }, Channel.Terminal);
            OutputUntil("ps-51");
        }

        [Fact]
        public void PowerShell_PromptShowsTheCurrentPath()
        {
            _transport.Push(MsgType.TerminalOpen, new TerminalOpen { Shell = TerminalShell.Powershell }, Channel.Terminal);
            _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "cd $env:windir" }, Channel.Terminal);
            OutputUntil("PS " + Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "> ");
        }

        [Fact]
        public void Input_WithoutShell_IsAnsweredWithAHint()
        {
            _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "dir" }, Channel.Terminal);
            OutputUntil("셸이 실행 중이 아닙니다");
        }

        [Fact]
        public async Task Reopen_KillsTheRunningShellTree_AndEndingKillsTheNewOne()
        {
            _transport.Push(MsgType.TerminalOpen, new TerminalOpen { Shell = TerminalShell.Cmd }, Channel.Terminal);
            _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "echo first-up" }, Channel.Terminal);
            OutputUntil("first-up\r\n");
            var first = _handler.ShellProcessId;

            _transport.Push(MsgType.TerminalOpen, new TerminalOpen { Shell = TerminalShell.Cmd }, Channel.Terminal);
            _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "echo second-up" }, Channel.Terminal);
            OutputUntil("second-up\r\n");
            Assert.True(Exited(first), "the first shell must be gone");

            var second = _handler.ShellProcessId;
            _cts.Cancel();
            Assert.Same(_run, await Task.WhenAny(_run, Task.Delay(10000)));
            Assert.True(Exited(second), "ending the session must kill the shell");
        }

        [Theory]
        [InlineData(TerminalShell.Cmd, true)]
        [InlineData(TerminalShell.Cmd, false)]
        [InlineData(TerminalShell.Powershell, true)]
        [InlineData(TerminalShell.Powershell, false)]
        public async Task CommandThatReadsNoInput_IsKilled_AlsoAfterALineWasTyped(TerminalShell shell, bool restart)
        {
            _transport.Push(MsgType.TerminalOpen, new TerminalOpen { Shell = shell }, Channel.Terminal);
            _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "ping -n 60 127.0.0.1" }, Channel.Terminal);
            OutputUntil("TTL="); // the first reply (in any language): it runs
            var stuck = _handler.ShellProcessId;
            _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "" }, Channel.Terminal);

            if (restart)
            {
                _transport.Push(MsgType.TerminalOpen, new TerminalOpen { Shell = TerminalShell.Cmd }, Channel.Terminal);
                Assert.True(Exited(stuck), "the old shell must be gone at once, not when its command ends");
                _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "echo again-%COMPUTERNAME%" }, Channel.Terminal);
                OutputUntil("again-" + Environment.MachineName);
            }
            else
            {
                _transport.Incoming.CompleteAdding(); // the Console closed the window
                Assert.Same(_run, await Task.WhenAny(_run, Task.Delay(10000)));
            }
            Assert.True(Exited(stuck), "the shell must be gone");
        }

        [Fact]
        public async Task EndingTheSession_KillsABackgroundChild_EvenAfterTheShellExited()
        {
            var pidFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rh-term-" + Guid.NewGuid().ToString("N") + ".txt");
            _transport.Push(MsgType.TerminalOpen, new TerminalOpen { Shell = TerminalShell.Cmd }, Channel.Terminal);
            _transport.Push(MsgType.TerminalInput, new TerminalInput
            {
                Text = "start /b powershell -NoProfile -Command \"$PID | Out-File -Encoding ascii '" + pidFile + "'; Start-Sleep 60\"",
            }, Channel.Terminal);
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!System.IO.File.Exists(pidFile) || new System.IO.FileInfo(pidFile).Length == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "child did not start");
                await Task.Delay(100);
            }
            await Task.Delay(200);
            var child = int.Parse(System.IO.File.ReadAllText(pidFile).Trim());
            _transport.Push(MsgType.TerminalInput, new TerminalInput { Text = "exit" }, Channel.Terminal);
            await Task.Delay(500); // the shell is gone, its child still holds the pipes

            _cts.Cancel();
            Assert.Same(_run, await Task.WhenAny(_run, Task.Delay(10000)));
            Assert.True(Exited(child), "the shell's background child must die with the session");
            System.IO.File.Delete(pidFile);
        }

        private static bool Exited(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid)) return p.WaitForExit(5000);
            }
            catch (ArgumentException) { return true; } // already gone
        }
    }
}
