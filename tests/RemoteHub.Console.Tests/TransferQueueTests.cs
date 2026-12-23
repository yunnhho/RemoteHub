using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;
using RemoteHub.Console.Views;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Tests;

/// <summary>Parallel transfers, cancel/resume, notices. Runs on a dispatcher thread like the real window.</summary>
public sealed class TransferQueueTests : IDisposable
{
    private readonly string _local = Path.Combine(Path.GetTempPath(), "rh-queue-" + Guid.NewGuid().ToString("N"));
    private readonly List<FakeFileAgent> _agents = new();
    private readonly List<TransferNotice> _notices = new();
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));
    private TaskCompletionSource _hold = new(); // agents answer uploads/downloads once this completes

    public TransferQueueTests() => Directory.CreateDirectory(_local);

    public void Dispose()
    {
        _cts.Cancel();
        try { Directory.Delete(_local, true); } catch (IOException) { }
    }

    internal static void RunUi(Func<Task> body)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var ui = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
            ui.BeginInvoke(async () =>
            {
                try { await body(); }
                catch (Exception ex) { error = ex; }
                ui.BeginInvokeShutdown(DispatcherPriority.Normal);
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(40)).Should().BeTrue("the test must finish");
        if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    private FileTransferViewModel Make(Harness h)
    {
        var svc = new FileTransferService(_ =>
        {
            var (c, a) = MemoryTransport.CreatePair();
            var session = new FileSession(new EnvelopeConnection(c, Channel.File, "F"));
            session.Start(_cts.Token);
            var agent = new FakeFileAgent(a, _agents.FirstOrDefault()) { Hold = () => _hold.Task };
            agent.Start(_cts.Token);
            _agents.Add(agent);
            return Task.FromResult(session);
        }, 2, _ => TimeSpan.Zero);
        var vm = new FileTransferViewModel(h.Session, new DeviceRow(new DeviceDto { Id = "d1", Name = "PC-A" }), h.Dialogs, svc)
        {
            LocalPath = _local, RemoteDir = @"C:\d",
        };
        vm.Finished += _notices.Add;
        return vm;
    }

    private FileItem Local(string name)
    {
        var path = Path.Combine(_local, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, name);
        return new FileItem { Name = name, FullPath = path };
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; !condition(); i++)
        {
            i.Should().BeLessThan(1000, "the condition must become true");
            await Task.Delay(10);
        }
    }

    /// <summary>Opens its sessions like the real window: every session request goes to <see cref="Harness.Server"/>.</summary>
    private async Task<(FileTransferViewModel Vm, List<MemoryTransport> Relays)> MakeRealAsync(Harness h)
    {
        await h.StartAsync();
        var ui = Dispatcher.CurrentDispatcher;
        h.Session.Post = a => ui.BeginInvoke(a);
        var relays = new List<MemoryTransport>();
        h.Session.RelayOpener = (id, channel, _) =>
        {
            var (c, a) = MemoryTransport.CreatePair();
            var agent = new FakeFileAgent(a, _agents.FirstOrDefault()) { Hold = () => _hold.Task };
            agent.Start(_cts.Token);
            _agents.Add(agent);
            relays.Add(c);
            return Task.FromResult(new EnvelopeConnection(c, channel, id));
        };
        var vm = new FileTransferViewModel(h.Session, new DeviceRow(new DeviceDto { Id = "d1", Name = "PC-A" }), h.Dialogs) { LocalPath = _local, RemoteDir = @"C:\d" };
        vm.Finished += _notices.Add;
        return (vm, relays);
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _ids = new();

    /// <summary>Session ids by the order they were opened in.</summary>
    private void NumberSessions(Harness h) => h.Server.OnSession = r =>
    {
        var id = "S" + (_ids.Count + 1);
        _ids.Enqueue(id);
        return new SessionResponse { RequestId = r.RequestId, Ok = true, SessionId = id };
    };

    private static Task PushTakenOverAsync(Harness h, string id) =>
        h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = id, Reason = "taken_over" });

    /// <summary>The server ends every session of the user on this PC.</summary>
    private async Task CloseSessionsAsync(List<MemoryTransport> relays, string? reason)
    {
        foreach (var r in relays) r.CloseReason = reason;
        foreach (var a in _agents.ToList()) await a.Conn.CloseAsync(default);
    }

    [Fact]
    public void Takeover_CancelsEverything_OpensNoSession_AndSaysWhy() => RunUi(async () =>
    {
        using var h = new Harness();
        var (vm, relays) = await MakeRealAsync(h);
        var all = vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("1"), Local("2"), Local("3"), Local("4"), Local("5") });
        await Until(() => _agents.Count == 3 && _agents.All(a => a.UploadBegins == 1));

        await CloseSessionsAsync(relays, "taken_over");
        await all;
        await Task.Delay(1500); // a dropped transfer would be back after 1 s

        h.Server.Count(MsgType.SessionRequest).Should().Be(3, "neither a retry, nor a waiting file, nor the list opens a session");
        vm.Transfers.Should().OnlyContain(t => t.Phase == TransferPhase.Cancelled && t.Status.Contains("다른 관리자"));
        vm.IsTransferring.Should().BeFalse();
        vm.StatusText.Should().Contain("다른 관리자");
        _notices.Should().ContainSingle();
        (_notices[0].Title, _notices[0].Failed).Should().Be(("업로드 중단", true));
        _notices[0].Message.Should().Contain("다른 관리자").And.Contain("취소 5개").And.Contain("재개");

        _hold.SetResult();
        await vm.ResumeTransfersCommand.ExecuteAsync(vm.Transfers.ToList());
        vm.Transfers.Should().OnlyContain(t => t.Phase == TransferPhase.Done, "the user can go on on purpose");
        vm.StatusText.Should().BeEmpty();
    });

    /// <summary>The relay to a busy socket breaks before its close reason is out; the control connection says it a little later.</summary>
    [Theory]
    [InlineData(false, 0)]     // the control message alone
    [InlineData(false, 1500)]  // after the 1 s retry: a replacement session is already copying
    [InlineData(true, 0)]      // both
    public void Takeover_ToldOnTheControlConnection_StopsEverythingOnce(bool closeReason, int delayMs) => RunUi(async () =>
    {
        using var h = new Harness();
        NumberSessions(h);
        var (vm, relays) = await MakeRealAsync(h);
        var texts = new List<string>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.StatusText) && vm.StatusText.Contains("다른 관리자")) texts.Add(vm.StatusText); };
        var all = vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("1"), Local("2"), Local("3"), Local("4") });
        await Until(() => _agents.Count == 3 && _agents.All(a => a.UploadBegins == 1));

        await CloseSessionsAsync(relays, closeReason ? "taken_over" : null);
        await Task.Delay(delayMs);
        var opened = _ids.Count;
        opened.Should().Be(delayMs == 0 ? 3 : 6);
        foreach (var id in new[] { "S1", "S2", "S3" }) await PushTakenOverAsync(h, id);
        await all;
        await Task.Delay(1500);

        _ids.Should().HaveCount(opened, "nothing opens a session any more");
        vm.Transfers.Should().OnlyContain(t => t.Phase == TransferPhase.Cancelled && t.Status.Contains("다른 관리자"));
        _notices.Should().ContainSingle().Which.Title.Should().Be("업로드 중단");
        texts.Should().ContainSingle();

        _hold.SetResult();
        var resumed = vm.ResumeTransfersCommand.ExecuteAsync(vm.Transfers.ToList());
        await PushTakenOverAsync(h, "S1"); // the last word about the old sessions
        await resumed;
        await Until(() => _agents.Take(opened).All(a => a.Loop.IsCompleted)); // the replacement sessions were closed too
        vm.Transfers.Should().OnlyContain(t => t.Phase == TransferPhase.Done, "the user can go on on purpose");
    });

    /// <summary>Stopping an item can end its group at once, before the takeover has stopped the rest: the list is not reloaded then either.</summary>
    [Fact]
    public async Task Takeover_AGroupThatEndsWhileBeingStopped_DoesNotReloadTheList()
    {
        using var h = new Harness();
        NumberSessions(h);
        var (vm, _) = await MakeRealAsync(h);
        h.Session.Post = a => a(); // no UI thread: whatever waited for the cancellation goes on inside it
        await vm.RefreshRemoteAsync();
        var server = new TaskCompletionSource();
        h.Http.Hold = server.Task; // the upload waits for the server to note it down
        var all = vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("1") });
        await Task.Delay(100);
        await PushTakenOverAsync(h, "S1");
        await all;
        server.SetResult();
        _agents[0].Listed.Should().ContainSingle();
        _ids.Should().HaveCount(1);
    }

    [Fact]
    public void TakeoverOfAnotherWindowsSession_OrAnotherReason_StopsNothing() => RunUi(async () =>
    {
        using var h = new Harness();
        NumberSessions(h);
        var (vm, relays) = await MakeRealAsync(h);
        var all = vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("1"), Local("2") });
        await Until(() => _agents.Count == 2 && _agents.All(a => a.UploadBegins == 1));
        await PushTakenOverAsync(h, "OTHER");
        await CloseSessionsAsync(relays, null);
        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = "S1", Reason = "agent_disconnected" });
        await Task.Delay(200);
        _hold.SetResult();
        await all;
        vm.Transfers.Should().OnlyContain(t => t.Phase == TransferPhase.Done);
        vm.StatusText.Should().BeEmpty();
    });

    /// <summary>A delete going on after the takeover would be worse than a copy.</summary>
    [Theory]
    [InlineData(true)]   // the relay broke while deleting: it would be tried again
    [InlineData(false)]  // between two items
    public void Takeover_ToldOnTheControlConnection_StopsDeletingTheRest(bool breaks) => RunUi(async () =>
    {
        using var h = new Harness();
        NumberSessions(h);
        var (vm, _) = await MakeRealAsync(h);
        _hold.SetResult();
        await vm.RefreshRemoteAsync();
        _agents[0].CloseOnDelete = breaks;
        if (!breaks) _agents[0].OnDelete = async () => { await PushTakenOverAsync(h, "S1"); await Task.Delay(300); };
        var delete = vm.RemoteDeleteCommand.ExecuteAsync(new List<FileItem> { new() { Name = "a", FullPath = @"C:\d\a" }, new() { Name = "b", FullPath = @"C:\d\b" } });
        if (breaks)
        {
            await Until(() => _agents[0].Loop.IsCompleted);
            await PushTakenOverAsync(h, "S1");
        }
        await delete;
        await Task.Delay(1200);
        _ids.Should().HaveCount(1);
        _agents[0].Deleted.Should().NotContain(@"C:\d\b");
        h.Dialogs.Errors.Should().ContainSingle().Which.Should().Contain("다른 관리자");
        vm.StatusText.Should().Contain("다른 관리자");
    });

    /// <summary>A connection that breaks while sending is a dropped session as well, not a local disk error.</summary>
    [Fact]
    public void DropWhileSending_IsRetried() => RunUi(async () =>
    {
        using var h = new Harness();
        _hold.SetResult();
        var (vm, relays) = await MakeRealAsync(h);
        await vm.RefreshRemoteAsync();
        await relays[0].CloseAsync(default); // the next send throws an IOException
        await vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("1") });
        vm.Transfers.Single().Phase.Should().Be(TransferPhase.Done);
    });

    [Fact]
    public void SessionsClosedWithoutAReason_AreReplaced() => RunUi(async () =>
    {
        using var h = new Harness();
        var (vm, relays) = await MakeRealAsync(h);
        var all = vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("1"), Local("2") });
        await Until(() => _agents.Count == 2 && _agents.All(a => a.UploadBegins == 1));
        await CloseSessionsAsync(relays, "");
        _hold.SetResult();
        await all;
        h.Server.Count(MsgType.SessionRequest).Should().BeGreaterThan(2);
        vm.Transfers.Should().OnlyContain(t => t.Phase == TransferPhase.Done);
    });

    [Fact]
    public void Takeover_StopsDeletingTheRest() => RunUi(async () =>
    {
        using var h = new Harness();
        var (vm, relays) = await MakeRealAsync(h);
        _hold.SetResult();
        await vm.RefreshRemoteAsync();
        relays[0].CloseReason = "taken_over";
        _agents[0].CloseOnDelete = true;
        await vm.RemoteDeleteCommand.ExecuteAsync(new List<FileItem> { new() { Name = "a", FullPath = @"C:\d\a" }, new() { Name = "b", FullPath = @"C:\d\b" } });
        h.Server.Count(MsgType.SessionRequest).Should().Be(1);
        h.Dialogs.Errors.Should().ContainSingle().Which.Should().Contain("다른 관리자");
    });

    [Fact]
    public void ThreeRun_TheRestWait_AWaitingOneCanBeCancelledAndResumed() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        var selected = new List<FileItem> { Local("1"), Local("2"), Local("3"), Local("4"), Local("5") };

        var all = vm.UploadCommand.ExecuteAsync(selected);
        await Until(() => vm.ActiveTransfers.Count == FileTransferViewModel.MaxParallel);
        vm.IsTransferring.Should().BeTrue();
        vm.WaitingText.Should().Be("대기 중 2개");
        vm.SelectedLocal = Local("6");
        vm.UploadCommand.CanExecute(null).Should().BeTrue("more can be queued while transfers run");

        var fifth = new List<TransferItem> { vm.Transfers[4] };
        vm.CancelTransfersCommand.CanExecute(fifth).Should().BeTrue();
        vm.CancelTransfersCommand.Execute(fifth);
        await Until(() => vm.Transfers[4].Phase == TransferPhase.Cancelled);
        vm.ResumeTransfersCommand.CanExecute(fifth).Should().BeTrue();

        _hold.SetResult();
        await all;
        vm.Transfers.Take(4).Should().OnlyContain(t => t.Phase == TransferPhase.Done);
        _agents[0].Files.Should().HaveCount(4);
        _notices.Should().ContainSingle();
        _notices[0].Should().Be(new TransferNotice("업로드 완료", "성공 4개, 실패 0개, 취소 1개", false));
        selected.Should().BeEmpty("finished transfers are deselected");

        await vm.ResumeTransfersCommand.ExecuteAsync(fifth);
        _agents[0].Files.Keys.Should().Contain(@"C:\d\5");
        _notices.Last().Message.Should().Be("5\n완료");
        vm.IsTransferring.Should().BeFalse();
        vm.WaitingText.Should().BeEmpty();
    });

    [Fact]
    public void CancelledFolder_Resumes_WithoutRedoingOrAskingAgain_AndKeepsItsName() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        foreach (var n in new[] { "a", "b", "c" }) Local(@"proj\" + n);
        var proj = new FileItem { Name = "proj", FullPath = Path.Combine(_local, "proj"), IsDirectory = true };
        await vm.RefreshRemoteAsync(); // creates the first agent
        // The first file goes through, the second one hangs in the agent
        _hold.SetResult();
        _agents[0].OnUploaded = n => { if (n == 1) _hold = new TaskCompletionSource(); };
        var run = vm.UploadCommand.ExecuteAsync(new List<FileItem> { proj });
        await Until(() => _agents[0].Files.Count == 1 && vm.Transfers[0].CurrentName == "a");
        vm.Transfers[0].Name.Should().Be("proj");
        vm.Transfers[0].Cancel();
        await run;
        _notices.Should().BeEmpty("the user cancelled everything");

        _agents.ForEach(a => a.OnUploaded = null);
        _hold.TrySetResult();
        await vm.ResumeTransfersCommand.ExecuteAsync(vm.Transfers.ToList());

        vm.Transfers.Single().Status.Should().Be("완료");
        _agents[0].Files.Should().HaveCount(3);
        h.Dialogs.Conflicts.Should().BeEmpty("the first file is this transfer's own");
        _agents.Sum(a => a.BeginsOf(@"C:\d\proj\a")).Should().Be(1);
    });

    [Fact]
    public void DownloadedFolder_TellsHowManyFoldersAreMissing() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        await vm.RefreshRemoteAsync(); // creates the agent
        _hold.SetResult();
        _agents[0].Files[@"C:\d\proj\a"] = [1];
        _agents[0].ListEntries.Add(new FileEntry { Name = "a", FullPath = @"C:\d\proj\a", Size = 1 });
        var proj = new List<FileItem> { new() { Name = "proj", FullPath = @"C:\d\proj", IsDirectory = true } };

        await vm.DownloadCommand.ExecuteAsync(proj.ToList()); // an older agent sends no skipped folders
        vm.Transfers.Last().Status.Should().Be("완료");

        _agents[0].ListSkipped.AddRange([@"C:\d\proj\locked", @"C:\d\proj\link"]);
        Directory.Delete(Path.Combine(_local, "proj"), true);
        await vm.DownloadCommand.ExecuteAsync(proj.ToList());
        vm.Transfers.Last().Status.Should().Be("완료 (읽지 못한 폴더 2개 제외)");
        _notices.Last().Message.Should().Be("proj\n완료 (읽지 못한 폴더 2개 제외)");

        h.Dialogs.ConflictAnswers.Enqueue((ConflictChoice.Skip, true));
        await vm.DownloadCommand.ExecuteAsync(proj.ToList());
        vm.Transfers.Last().Status.Should().Be("완료 (이미 있는 파일 1개 건너뜀, 읽지 못한 폴더 2개 제외)");
    });

    [Fact]
    public void UploadedFolder_IsListedOffTheUiThread() => RunUi(async () =>
    {
        using var svc = new FileTransferService(_ => throw new InvalidOperationException("nothing to send"));
        var upload = svc.UploadFolderAsync(Path.Combine(_local, "gone"), @"C:\d", null, null, _cts.Token);
        // Listed on this thread, the missing folder would have failed the call already; otherwise the result needs this thread again.
        upload.IsCompleted.Should().BeFalse();
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => upload);
    });

    private static List<(string Path, string Body)> Jobs(Harness h) =>
        h.Http.Requests.Select((r, i) => (r.RequestUri!.AbsolutePath, h.Http.Bodies[i])).ToList();

    [Fact]
    public void OneClick_IsOneJob_WithAStartAndAnEnd() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        var missing = new FileItem { Name = "gone", FullPath = Path.Combine(_local, "gone") };

        var run = vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("1"), Local("2") });
        await Until(() => vm.ActiveTransfers.Count == 2);
        Jobs(h).Should().ContainSingle();
        Jobs(h)[0].Path.Should().Be("/api/devices/d1/file-jobs");
        Jobs(h)[0].Body.Should().Contain("\"direction\":\"upload\"").And.Contain("\"count\":2").And.Contain(@"C:\\d\\1").And.Contain(@"C:\\d\\2");
        _hold.SetResult();
        await run;
        await Until(() => Jobs(h).Count == 2);
        Jobs(h)[1].Path.Should().StartWith("/api/devices/d1/file-jobs/").And.EndWith("/end");
        Jobs(h)[1].Body.Should().Contain("\"result\":\"completed\"").And.Contain("\"done\":2");

        await vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("3"), missing });
        await Until(() => Jobs(h).Count == 4);
        Jobs(h)[3].Body.Should().Contain("\"result\":\"failed\"").And.Contain("\"done\":1").And.Contain("\"failed\":1");

        await vm.DownloadCommand.ExecuteAsync(new List<FileItem> { new() { Name = "1", FullPath = @"C:\d\1" } });
        await Until(() => Jobs(h).Count == 6);
        Jobs(h)[4].Body.Should().Contain("\"direction\":\"download\"").And.Contain(@"C:\\d\\1");

        h.Dialogs.Prompts.Enqueue("z.zip");
        await vm.RemoteZipCommand.ExecuteAsync(new List<FileItem> { new() { Name = "1", FullPath = @"C:\d\1" } });
        Jobs(h).Should().HaveCount(6, "a zip is not a transfer");
    });

    [Fact]
    public void ClosingTheWindow_EndsTheJobAsCancelled_AndAServerErrorDoesNotStopATransfer() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        h.Http.Respond = r => new HttpResponseMessage(r.RequestUri!.AbsolutePath.EndsWith("/end") ? System.Net.HttpStatusCode.NoContent : System.Net.HttpStatusCode.ServiceUnavailable);
        var run = vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("1") });
        await Until(() => vm.ActiveTransfers.Count == 1);
        vm.Dispose();
        await run;
        await Until(() => Jobs(h).Count == 2);
        Jobs(h)[1].Body.Should().Contain("\"result\":\"cancelled\"");
    });

    [Fact]
    public void SameTargetTwice_IsNotQueued() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        var one = Local("1");
        var first = vm.UploadCommand.ExecuteAsync(new List<FileItem> { one });
        await vm.UploadCommand.ExecuteAsync(new List<FileItem> { one });
        vm.Transfers.Should().ContainSingle();
        vm.StatusText.Should().Contain("이미 전송 중");
        _hold.SetResult();
        await first;
    });

    [Fact]
    public void Notice_ListsFailuresFirst() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        _hold.SetResult();
        var missing = new FileItem { Name = "gone", FullPath = Path.Combine(_local, "gone") };

        await vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("1"), missing });

        _notices.Single().Title.Should().Be("업로드 일부 실패");
        _notices.Single().Failed.Should().BeTrue();
        _notices.Single().Message.Should().StartWith("성공 1개, 실패 1개\n\ngone - 실패: ");
    });

    /// <summary>Windows standing in for the file window and the main one, watched like App does.</summary>
    [Fact]
    public void ClosingAWindow_WhileTransferring_AsksFirst() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        var guard = new TransferCloseGuard(h.Dialogs);
        static T Hidden<T>(T w) where T : Window
        {
            (w.ShowInTaskbar, w.ShowActivated, w.WindowStartupLocation, w.Left, w.Top) = (false, false, WindowStartupLocation.Manual, -5000, -5000);
            return w;
        }
        var files = Hidden(new Window { Width = 1, Height = 1 });
        files.Closed += (_, _) => vm.Dispose();
        var main = Hidden(new Window { Width = 1, Height = 1 });
        var open = new List<Window> { files, main };
        foreach (var w in open.ToList()) w.Closed += (_, _) => open.Remove(w);
        guard.Watch(files, () => vm.IsTransferring, "파일 전송 창을 닫으시겠습니까?");
        guard.Watch(main, () => vm.IsTransferring, "프로그램을 닫으시겠습니까?");
        files.Show();
        main.Show();
        async Task Close(Window w)
        {
            w.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }

        var upload = vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("1") });
        await Harness.WaitUntil(() => vm.ActiveTransfers.Count == 1);
        h.Dialogs.ConfirmResult = false;
        await Close(files);
        await Close(main);
        open.Should().HaveCount(2);
        h.Dialogs.Confirms.Should().HaveCount(2).And.OnlyContain(m => m.Contains("중단"));
        h.Dialogs.DefaultNo.Should().HaveCount(2);
        upload.IsCompleted.Should().BeFalse("the transfer goes on");

        h.Dialogs.ConfirmResult = true;
        await Close(files);
        open.Should().Equal(main);
        await upload.WaitAsync(TimeSpan.FromSeconds(5));
        vm.Transfers.Single().Status.Should().Be("취소됨");

        h.Dialogs.Confirms.Clear();
        await Close(main);
        open.Should().BeEmpty();
        h.Dialogs.Confirms.Should().BeEmpty("nothing is being transferred");
    });

    [Fact]
    public void ClosingAWindow_ByLogoutOrExpiry_IsNotHeldUp() => RunUi(async () =>
    {
        using var h = new Harness();
        var guard = new TransferCloseGuard(h.Dialogs);
        var window = new Window { Width = 1, Height = 1, ShowInTaskbar = false, ShowActivated = false };
        var closed = 0;
        window.Closed += (_, _) => closed++;
        guard.Watch(window, () => true, "?");
        window.Show();
        guard.Off = true;
        window.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        (closed, h.Dialogs.Confirms.Count).Should().Be((1, 0));
    });

    [Fact]
    public void Delete_SeveralItems_AsksOnce_ReportsWhatFailed() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        var items = new List<FileItem>
        {
            new() { Name = "x", FullPath = @"C:\d\x" }, new() { Name = "bad", FullPath = @"C:\bad", IsDirectory = true },
            new() { Name = "y", FullPath = @"C:\d\y" },
        };

        h.Dialogs.ConfirmResult = false;
        await vm.RemoteDeleteCommand.ExecuteAsync(items);
        _agents.Should().BeEmpty();

        h.Dialogs.ConfirmResult = true;
        await vm.RemoteDeleteCommand.ExecuteAsync(items);
        h.Dialogs.Confirms.Last().Should().Contain("3개").And.Contain("폴더 1개").And.Contain("bad");
        _agents.SelectMany(a => a.Deleted).Should().Equal(@"C:\d\x", @"C:\d\y");
        h.Dialogs.Errors.Should().ContainSingle().Which.Should().StartWith("bad - ");
    });

    [Fact]
    public void RemoteZip_GoesThroughTheTransferList_AndCanBeCancelled() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        var items = new List<FileItem>
        {
            new() { Name = "x", FullPath = @"C:\d\x", IsDirectory = true }, new() { Name = "y", FullPath = @"C:\d\y" },
        };
        h.Dialogs.Prompts.Enqueue("backup");

        var run = vm.RemoteZipCommand.ExecuteAsync(items);
        await Until(() => _agents.Any(a => a.Zips.Count == 1) && vm.Transfers[0].Status == "압축하는 중…");
        vm.HasSeveral.Should().BeFalse("모두 취소 would do the same as 취소");
        var op = _agents[0].Zips[0];
        op.Path.Should().Be(@"C:\d\backup.zip");
        op.Paths.Should().Equal(@"C:\d\x", @"C:\d\y");
        vm.Transfers[0].Cancel();
        await run;
        vm.Transfers[0].Phase.Should().Be(TransferPhase.Cancelled);

        _hold.SetResult();
        await vm.ResumeTransfersCommand.ExecuteAsync(vm.Transfers.ToList());
        _notices.Single().Should().Be(new TransferNotice("원격 압축 완료", "backup.zip\n완료", false));
        _agents[0].Zips.Should().ContainSingle("the cancelled session was not used again");
    });

    [Fact]
    public void LocalZip_IsMadeNextToTheItems_NeverReplacesAFile() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        Local(@"proj\a");
        var proj = new FileItem { Name = "proj", FullPath = Path.Combine(_local, "proj"), IsDirectory = true };
        foreach (var _ in new[] { 1, 2 }) h.Dialogs.Prompts.Enqueue("proj.zip");

        await vm.LocalZipCommand.ExecuteAsync(new List<FileItem> { proj });
        using (var zip = System.IO.Compression.ZipFile.OpenRead(Path.Combine(_local, "proj.zip")))
            zip.Entries.Select(e => e.FullName).Should().Equal("proj/", "proj/a");
        vm.LocalItems.Select(i => i.Name).Should().Contain("proj.zip");

        await vm.LocalZipCommand.ExecuteAsync(new List<FileItem> { proj });
        _notices.Last().Message.Should().Contain("이미 같은 이름");
        Directory.GetFiles(_local).Should().ContainSingle();
    });

    [Fact]
    public void LocalFolder_Rename_AndDelete() => RunUi(() =>
    {
        using var h = new Harness();
        var vm = Make(h);
        var recycled = new List<string>();
        vm.Recycle = recycled.AddRange;
        string At(string name) => Path.Combine(_local, name);

        h.Dialogs.Prompts.Enqueue("new");
        vm.LocalMkdirCommand.Execute(null);
        Directory.Exists(At("new")).Should().BeTrue();

        vm.SelectedLocal = Local("a");
        h.Dialogs.Prompts.Enqueue("new"); // taken
        vm.LocalRenameCommand.Execute(null);
        h.Dialogs.Errors.Last().Should().Contain("이미 같은 이름");
        h.Dialogs.Prompts.Enqueue(@"..\out");
        vm.LocalRenameCommand.Execute(null);
        h.Dialogs.Errors.Last().Should().Contain("사용할 수 없는 이름");
        h.Dialogs.Prompts.Enqueue("A"); // only the case
        vm.LocalRenameCommand.Execute(null);
        Directory.GetFiles(_local).Select(Path.GetFileName).Should().Equal("A");

        h.Dialogs.ConfirmResult = false;
        var both = vm.LocalItems.ToList();
        vm.LocalDeleteCommand.Execute(both);
        recycled.Should().BeEmpty();
        h.Dialogs.ConfirmResult = true;
        vm.LocalDeleteCommand.Execute(both);
        recycled.Should().Equal(At("new"), At("A"));
        h.Dialogs.Confirms.Last().Should().Contain("2개").And.Contain("휴지통");
        return Task.CompletedTask;
    });

    [Fact]
    public void WholeDrives_AreRefused_OnBothSides() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        var recycled = new List<string>();
        vm.Recycle = recycled.AddRange;
        var drive = new List<FileItem> { new() { Name = @"C:\", FullPath = @"C:\", IsDirectory = true } };

        vm.LocalDeleteCommand.Execute(drive);
        await vm.RemoteDeleteCommand.ExecuteAsync(drive);
        await vm.LocalZipCommand.ExecuteAsync(drive);
        await vm.RemoteZipCommand.ExecuteAsync(drive);

        h.Dialogs.Errors.Should().HaveCount(4);
        h.Dialogs.Confirms.Should().BeEmpty();
        recycled.Should().BeEmpty();
        _agents.Should().BeEmpty();
    });

    [Fact]
    public void Replace_KeepsUnchangedRows()
    {
        FileItem Item(string name, long size = 1) => new() { Name = name, Size = size };
        var a = Item("a");
        var list = new ObservableCollection<FileItem> { a, Item("b"), Item("c") };
        FileTransferViewModel.Replace(list, new List<FileItem> { Item("a"), Item("aa"), Item("b", 2), Item("d") });
        list.Select(i => i.Name + i.Size).Should().Equal("a1", "aa1", "b2", "d1");
        list[0].Should().BeSameAs(a);
        FileTransferViewModel.Replace(list, new List<FileItem> { Item("z") });
        list.Select(i => i.Name).Should().Equal("z");
        FileTransferViewModel.Replace(list, new List<FileItem>());
        list.Should().BeEmpty();
    }

    [Fact]
    public void ResumedTogether_CancelInTheQuestion_StopsAllOfThem() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        await vm.RefreshRemoteAsync(); // creates the first agent
        foreach (var n in new[] { "1", "2" }) _agents[0].Files[@"C:\d\" + n] = new byte[] { 9 };
        foreach (var n in new[] { "1", "2" }) // two separate clicks, each cancelled before the agent answers
        {
            var run = vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local(n) });
            await Until(() => vm.ActiveTransfers.Count == 1);
            vm.CancelAllCommand.Execute(null);
            await run;
        }
        _hold.SetResult();
        h.Dialogs.ConflictAnswers.Enqueue((ConflictChoice.Cancel, false));

        await vm.ResumeTransfersCommand.ExecuteAsync(vm.Transfers.ToList());

        h.Dialogs.Conflicts.Should().ContainSingle();
        vm.Transfers.Should().HaveCount(2).And.OnlyContain(t => t.Phase == TransferPhase.Cancelled);
    });

    [Fact]
    public void RemoteList_LatestRequestWins_WhenAnswersComeOutOfOrder() => RunUi(async () =>
    {
        using var h = new Harness();
        var slow = new TaskCompletionSource();
        int opened = 0;
        var svc = new FileTransferService(async _ =>
        {
            var name = ++opened == 1 ? "old" : "new";
            var (c, a) = MemoryTransport.CreatePair();
            var session = new FileSession(new EnvelopeConnection(c, Channel.File, "F"));
            session.Start(_cts.Token);
            var agent = new FakeFileAgent(a);
            agent.ListEntries.Add(new FileEntry { Name = name, FullPath = @"C:\" + name });
            agent.Start(_cts.Token);
            if (name == "old") await slow.Task;
            return session;
        });
        var vm = new FileTransferViewModel(h.Session, new DeviceRow(new DeviceDto { Id = "d1", Name = "PC-A" }), h.Dialogs, svc);

        var first = vm.RefreshRemoteAsync();
        await vm.RefreshRemoteAsync();
        slow.SetResult();
        await first;

        vm.RemoteItems.Select(i => i.Name).Should().Equal("new");
    });

    [Fact]
    public void BrokenOffCopy_DoesNotLeaveItsSessionForOthers() => RunUi(async () =>
    {
        using var h = new Harness();
        var vm = Make(h);
        _hold.SetResult();
        await vm.RefreshRemoteAsync();
        _agents[0].BadAckOffset = true;

        await vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("1") }); // refreshes the remote list afterwards

        vm.Transfers.Single().Phase.Should().Be(TransferPhase.Failed);
        _agents.Should().HaveCount(2, "the refresh opened a new session");
    });

    /// <summary>The drag itself needs a real mouse; this covers which rows a band selects.</summary>
    [Fact]
    public void RubberBand_SelectsTheRowsPassedOver_FromARowOrTheEmptyArea() => RunUi(async () =>
    {
        var list = new ListView
        {
            SelectionMode = SelectionMode.Extended, ItemsSource = Enumerable.Range(0, 200).Select(i => "row " + i).ToList(),
            View = new GridView { Columns = { new GridViewColumn { Header = "h", Width = 200 } } },
        };
        var window = new Window { Content = list, Width = 300, Height = 300, Left = -5000, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Point Row(int i)
        {
            var row = (ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(i);
            return row.TranslatePoint(new Point(5, row.ActualHeight / 2), list);
        }
        string Selected() => string.Join(",", list.SelectedItems.Cast<string>().Select(s => s[4..]).OrderBy(int.Parse));

        list.SelectedIndex = 7;
        var band = new RubberBand(list, Row(3));
        band.MoveTo(Row(5));
        Selected().Should().Be("3,4,5");
        band.MoveTo(Row(1));
        Selected().Should().Be("1,2,3");

        list.ItemsSource = new List<string> { "row 0", "row 1", "row 2" };
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var fromBelow = new RubberBand(list, new Point(20, list.ActualHeight - 10));
        fromBelow.MoveTo(new Point(40, list.ActualHeight - 20));
        Selected().Should().BeEmpty();
        fromBelow.MoveTo(Row(1));
        Selected().Should().Be("1,2");
        window.Close();
    });
}
