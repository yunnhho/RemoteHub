using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.ViewModels;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Tests;

public class TerminalTests
{
    private static DeviceRow Device() => new(new DeviceDto { Id = "d1", Name = "PC-A", Permission = "control", Online = true });

    [Fact]
    public async Task Terminal_OpensShell_SendsLines_ShowsOutputAndExit()
    {
        using var h = new Harness();
        await h.StartAsync();
        using var vm = new TerminalViewModel(h.Session, Device());
        await vm.InitAsync();

        var req = h.Server.Snapshot().Single(e => e.Type == MsgType.SessionRequest).Unpack(SessionRequest.Parser);
        req.Kind.Should().Be(SessionKind.Terminal);
        req.Mode.Should().Be(SessionMode.Control);
        var agent = h.Agents.Single();
        var open = (await agent.ReceiveAsync(h.Cts.Token))!;
        open.Channel.Should().Be(Channel.Terminal);
        open.Unpack(TerminalOpen.Parser).Shell.Should().Be(TerminalShell.Cmd);

        vm.Input = "hostname";
        await vm.SendCommand.ExecuteAsync(null);
        (await agent.ReceiveAsync(h.Cts.Token))!.Unpack(TerminalInput.Parser).Text.Should().Be("hostname");
        vm.Input.Should().BeEmpty();

        int exited = 0;
        vm.ShellExited += () => exited++;
        await agent.SendAsync(MsgType.TerminalExit, new TerminalExit { ExitCode = -1, Error = new Error { Code = "shell_failed", Message = "no shell" } }, h.Cts.Token);
        await Harness.WaitUntil(() => vm.Output.Contains("no shell"));
        exited.Should().Be(0, "the window stays open to show why");
        await agent.SendAsync(MsgType.TerminalOutput, new TerminalOutput { Text = "PC-A\r\n" }, h.Cts.Token);
        await agent.SendAsync(MsgType.TerminalExit, new TerminalExit { ExitCode = 3 }, h.Cts.Token);
        await Harness.WaitUntil(() => vm.Output.Contains("코드 3") && exited == 1);
        vm.Output.Should().Contain("PC-A\r\n");

        vm.History(-1);
        vm.Input.Should().Be("hostname");
        vm.History(1);
        vm.Input.Should().BeEmpty();
    }

    [Fact]
    public async Task Terminal_RefusedSession_ShowsReason_AndDisablesInput()
    {
        using var h = new Harness();
        h.Server.OnSession = r => new SessionResponse { RequestId = r.RequestId, Ok = false, Error = new Error { Code = "forbidden" } };
        await h.StartAsync();
        using var vm = new TerminalViewModel(h.Session, Device());
        await vm.InitAsync();
        vm.IsConnected.Should().BeFalse();
        vm.StatusText.Should().Contain("권한");
        vm.SendCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task OverlongLine_IsNotSent()
    {
        using var h = new Harness();
        await h.StartAsync();
        using var vm = new TerminalViewModel(h.Session, Device());
        await vm.InitAsync();
        var agent = h.Agents.Single();
        (await agent.ReceiveAsync(h.Cts.Token))!.Type.Should().Be(MsgType.TerminalOpen);

        vm.Input = new string('x', ProtocolInfo.MaxTerminalInputChars + 1);
        await vm.SendCommand.ExecuteAsync(null);
        vm.StatusText.Should().Contain("8192");
        vm.Input.Should().NotBeEmpty("the line stays for editing");
        vm.Input = "ver";
        await vm.SendCommand.ExecuteAsync(null);
        (await agent.ReceiveAsync(h.Cts.Token))!.Unpack(TerminalInput.Parser).Text.Should().Be("ver");
    }

    [Fact]
    public void Output_IsCapped()
    {
        using var h = new Harness();
        using var vm = new TerminalViewModel(h.Session, Device());
        vm.Append(new string('a', TerminalViewModel.MaxOutputChars));
        vm.Append("tail");
        vm.Output.Length.Should().Be(TerminalViewModel.MaxOutputChars);
        vm.Output.Should().EndWith("tail");
    }
}
