using System.Collections;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Services;
using RemoteHub.Protocol;

namespace RemoteHub.Console.ViewModels;

/// <summary>A record: a refreshed list keeps the rows that did not change, and with them the selection.</summary>
public sealed record FileItem
{
    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    public bool IsDirectory { get; init; }
    public long Size { get; init; }
    public DateTime? Modified { get; init; }
    public string Kind => IsDirectory ? "폴더" : "파일";
    public string SizeText => IsDirectory ? "" : FormatSize(Size);

    public static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes; int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? bytes + " B" : v.ToString("0.#") + " " + units[u];
    }
}

/// <summary>Outcome of one click on 업로드/다운로드/재개.</summary>
public sealed record TransferNotice(string Title, string Message, bool Failed);

public sealed partial class FileTransferViewModel : ObservableObject, IDisposable
{
    private readonly AppSession _session;
    private readonly DeviceRow _device;
    private readonly IDialogService _dialogs;
    private readonly FileTransferService _service;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _slots;
    private readonly SemaphoreSlim _askGate = new(1, 1); // one 덮어쓰기 question at a time

    /// <summary>Transfers running at the same time; the rest wait. Each uses its own FILE session.</summary>
    public const int MaxParallel = 3;

    public ObservableCollection<FileItem> LocalItems { get; } = new();
    public ObservableCollection<FileItem> RemoteItems { get; } = new();
    public ObservableCollection<TransferItem> Transfers { get; } = new();

    [ObservableProperty] private string _localPath = "";
    [ObservableProperty] private string _remoteDir = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(UploadCommand))] private FileItem? _selectedLocal;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(DownloadCommand))] private FileItem? _selectedRemote;
    /// <summary>Anything running or waiting: drives the progress window.</summary>
    [ObservableProperty] private bool _isTransferring;
    [ObservableProperty] private string _waitingText = "";
    private int _groups;
    public ObservableCollection<TransferItem> ActiveTransfers { get; } = new();
    public event Action<TransferNotice>? Finished;

    public string Title => _device.Name + " - 파일 전송";

    public FileTransferViewModel(AppSession session, DeviceRow device, IDialogService dialogs, FileTransferService? service = null,
        int maxParallel = MaxParallel)
    {
        _slots = new SemaphoreSlim(maxParallel, maxParallel);
        _session = session;
        _device = device;
        _dialogs = dialogs;
        _service = service ?? new FileTransferService(OpenSessionAsync);
        _localPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private async Task<FileSession> OpenSessionAsync(CancellationToken ct)
    {
        var resp = await _session.Control.RequestSessionAsync(_device.Id, SessionKind.File, SessionMode.Control, 0, ct);
        if (!resp.Ok)
        {
            var message = ErrorText.ToKorean(resp.Error);
            throw resp.Error?.Code == "offline" ? new DeviceOfflineException(message) : new FileTransferException(message);
        }
        var conn = await _session.OpenRelayAsync(resp.SessionId, Channel.File, ct);
        var fs = new FileSession(conn);
        fs.Start(_cts.Token);
        return fs;
    }

    public async Task InitAsync()
    {
        RefreshLocal();
        await RefreshRemoteAsync();
    }

    // ---- local pane ----
    [RelayCommand]
    private void RefreshLocal()
    {
        var items = new List<FileItem>();
        try
        {
            if (string.IsNullOrEmpty(LocalPath))
                items.AddRange(DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => new FileItem { Name = d.Name, FullPath = d.Name, IsDirectory = true }));
            else
            {
                var di = new DirectoryInfo(LocalPath);
                items.AddRange(di.EnumerateDirectories().OrderBy(x => x.Name)
                    .Select(d => new FileItem { Name = d.Name, FullPath = d.FullName, IsDirectory = true, Modified = d.LastWriteTime }));
                items.AddRange(di.EnumerateFiles().OrderBy(x => x.Name)
                    .Select(f => new FileItem { Name = f.Name, FullPath = f.FullName, Size = f.Length, Modified = f.LastWriteTime }));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = "로컬 폴더를 열 수 없습니다: " + ex.Message;
        }
        Replace(LocalItems, items);
    }

    /// <summary>Changes only the rows that differ: a transfer finishing in the background must not drop the user's selection.</summary>
    internal static void Replace(ObservableCollection<FileItem> list, List<FileItem> fresh)
    {
        var keep = fresh.ToHashSet();
        if (!list.Any(keep.Contains)) list.Clear();
        for (int i = list.Count - 1; i >= 0; i--)
            if (!keep.Contains(list[i])) list.RemoveAt(i);
        for (int i = 0; i < fresh.Count; i++)
            if (i >= list.Count || list[i] != fresh[i]) list.Insert(i, fresh[i]);
        while (list.Count > fresh.Count) list.RemoveAt(list.Count - 1); // rows that changed places
    }

    [RelayCommand]
    private void LocalUp()
    {
        LocalPath = Directory.GetParent(LocalPath.TrimEnd('\\'))?.FullName ?? "";
        RefreshLocal();
    }

    public void OpenLocal(FileItem? item)
    {
        if (item is not { IsDirectory: true }) return;
        LocalPath = item.FullPath;
        RefreshLocal();
    }

    // ---- remote pane ----
    private int _remoteRequests;

    /// <summary>The latest request wins: several can be under way on different sessions, and answers may arrive in any order.</summary>
    [RelayCommand]
    public async Task RefreshRemoteAsync()
    {
        var request = ++_remoteRequests;
        try
        {
            StatusText = "원격 목록을 가져오는 중…";
            var entries = await _service.ListAsync(RemoteDir, false, _cts.Token);
            if (request != _remoteRequests) return;
            Replace(RemoteItems, entries.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .Select(e => new FileItem
                {
                    Name = e.Name, FullPath = e.FullPath, IsDirectory = e.IsDirectory, Size = (long)e.Size,
                    Modified = e.ModifiedUnixMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(e.ModifiedUnixMs).LocalDateTime : null,
                }).ToList());
            StatusText = "";
        }
        catch (Exception ex) when (IsReportable(ex)) { if (request == _remoteRequests) StatusText = ex.Message; }
    }

    /// <summary>Everything but cancellation is shown to the user: an exception escaping an async command crashes the app.</summary>
    private static bool IsReportable(Exception ex) => ex is not OperationCanceledException;

    [RelayCommand]
    private async Task RemoteUpAsync()
    {
        RemoteDir = RemoteDir.Length == 0 ? "" : RemotePath.Parent(RemoteDir);
        await RefreshRemoteAsync();
    }

    public async Task OpenRemoteAsync(FileItem? item)
    {
        if (item is not { IsDirectory: true }) return;
        RemoteDir = item.FullPath;
        await RefreshRemoteAsync();
    }

    [RelayCommand]
    private async Task RemoteMkdirAsync()
    {
        if (RemoteDir.Length == 0) { _dialogs.Error("드라이브 목록에서는 폴더를 만들 수 없습니다."); return; }
        var name = _dialogs.Prompt("새 폴더", "폴더 이름");
        if (string.IsNullOrWhiteSpace(name)) return;
        await RunOpAsync(FileOpKind.Mkdir, RemotePath.Combine(RemoteDir, name.Trim()), "");
    }

    [RelayCommand]
    private async Task RemoteRenameAsync()
    {
        if (SelectedRemote == null) return;
        var name = _dialogs.Prompt("이름 바꾸기", "새 이름", SelectedRemote.Name);
        if (string.IsNullOrWhiteSpace(name) || name == SelectedRemote.Name) return;
        await RunOpAsync(FileOpKind.Rename, SelectedRemote.FullPath, RemotePath.Combine(RemotePath.Parent(SelectedRemote.FullPath), name.Trim()));
    }

    [RelayCommand]
    private async Task RemoteDeleteAsync(IList? selected)
    {
        var items = SelectedItems(selected, SelectedRemote);
        if (items.Count == 0 || !_dialogs.Confirm(DeleteQuestion(items), "삭제")) return;
        var errors = new List<string>();
        foreach (var item in items)
        {
            try
            {
                StatusText = "삭제하는 중: " + item.Name;
                await _service.OpAsync(FileOpKind.Delete, item.FullPath, "", item.IsDirectory, _cts.Token);
            }
            catch (OperationCanceledException) { return; } // window closed
            catch (Exception ex) { errors.Add(items.Count == 1 ? ex.Message : item.Name + " - " + ex.Message); }
        }
        await RefreshRemoteAsync();
        if (errors.Count > 0) _dialogs.Error(Lines(errors), "파일 작업 실패");
    }

    private static string DeleteQuestion(List<FileItem> items)
    {
        if (items.Count == 1)
            return "'" + items[0].Name + "'" + (items[0].IsDirectory ? " 폴더와 모든 내용을" : " 파일을") + " 원격 장비에서 삭제하시겠습니까?";
        var folders = items.Count(i => i.IsDirectory);
        return "선택한 " + items.Count + "개를 원격 장비에서 삭제하시겠습니까?"
            + (folders > 0 ? " 폴더 " + folders + "개는 안의 모든 내용도 삭제됩니다." : "") + "\n\n" + Lines(items.Select(i => i.Name).ToList());
    }

    private const int MaxLines = 8;
    private static string Lines(List<string> all) =>
        string.Join("\n", all.Take(MaxLines)) + (all.Count > MaxLines ? "\n… 외 " + (all.Count - MaxLines) + "개" : "");

    private async Task RunOpAsync(FileOpKind kind, string path, string newPath, bool recursive = false)
    {
        try
        {
            await _service.OpAsync(kind, path, newPath, recursive, _cts.Token);
            await RefreshRemoteAsync();
        }
        catch (Exception ex) when (IsReportable(ex)) { _dialogs.Error(ex.Message, "파일 작업 실패"); }
    }

    // ---- transfers ----
    private bool CanUpload => SelectedLocal != null;
    private bool CanDownload => SelectedRemote != null;

    [RelayCommand(CanExecute = nameof(CanUpload), AllowConcurrentExecutions = true)]
    private async Task UploadAsync(IList? selected)
    {
        var items = SelectedItems(selected, SelectedLocal);
        if (RemoteDir.Length == 0) { _dialogs.Error("업로드할 원격 폴더를 먼저 선택하세요."); return; }
        var remote = RemoteDir;
        var batch = NewBatch("업로드", items, i => RemotePath.Combine(remote, i.Name), (item, onExists) => (p, state, ct) => item.IsDirectory
            ? _service.UploadFolderAsync(item.FullPath, remote, onExists, p, ct, state)
            : _service.UploadAsync(item.FullPath, RemotePath.Combine(remote, item.Name), onExists, p, ct, state));
        await RunGroupAsync("업로드", batch);
        Deselect(selected, items);
    }

    [RelayCommand(CanExecute = nameof(CanDownload), AllowConcurrentExecutions = true)]
    private async Task DownloadAsync(IList? selected)
    {
        var items = SelectedItems(selected, SelectedRemote);
        if (string.IsNullOrEmpty(LocalPath)) { _dialogs.Error("다운로드할 로컬 폴더를 먼저 선택하세요."); return; }
        var local = LocalPath;
        var batch = NewBatch("다운로드", items, i => local.TrimEnd('\\') + "\\" + i.Name, (item, onExists) => (p, state, ct) => item.IsDirectory
            ? _service.DownloadFolderAsync(item.FullPath, local, onExists, p, ct, state)
            : _service.DownloadAsync(item.FullPath, FileTransferService.SafeLocal(local, item.Name), onExists, p, ct, state));
        await RunGroupAsync("다운로드", batch);
        Deselect(selected, items);
    }

    /// <summary>Only the transferred items: the user may have selected others meanwhile.</summary>
    private static void Deselect(IList? selected, List<FileItem> items)
    {
        if (selected is null || selected.IsFixedSize) return;
        foreach (var item in items) selected.Remove(item);
    }

    private static List<FileItem> SelectedItems(IList? list, FileItem? single)
    {
        var items = list?.OfType<FileItem>().ToList() ?? new();
        if (items.Count == 0 && single != null) items.Add(single);
        return items;
    }

    private List<TransferItem> NewBatch(string direction, List<FileItem> items, Func<FileItem, string> target,
        Func<FileItem, ConflictHandler, TransferWork> work)
    {
        var batch = new List<TransferItem>();
        var onExists = ConflictPrompt(batch, several: items.Count > 1 || items.Any(i => i.IsDirectory));
        foreach (var item in items)
        {
            var t = new TransferItem { Direction = direction, Name = item.Name, Key = direction + "|" + target(item), Work = work(item, onExists) };
            if (IsAlreadyQueued(t)) continue;
            batch.Add(t);
            Transfers.Add(t);
        }
        return batch;
    }

    /// <summary>Two transfers writing one target would break each other's partial file.</summary>
    private bool IsAlreadyQueued(TransferItem t)
    {
        if (!Transfers.Any(x => x != t && !x.IsFinished && string.Equals(x.Key, t.Key, StringComparison.OrdinalIgnoreCase))) return false;
        StatusText = "이미 전송 중이거나 대기 중인 항목입니다: " + t.Name;
        return true;
    }

    /// <summary>Asks about each existing file until "모두 적용" is chosen; 취소 ends the whole batch, and whatever was resumed with it.</summary>
    private ConflictHandler ConflictPrompt(List<TransferItem> batch, bool several)
    {
        bool? forAll = null;
        return async (path, ct) =>
        {
            await _askGate.WaitAsync(ct);
            try
            {
                if (forAll is { } known) return known;
                var (choice, remember) = _dialogs.AskConflict(path, several);
                if (choice == ConflictChoice.Cancel)
                {
                    foreach (var t in batch.Where(t => !t.IsFinished).SelectMany(t => t.Group).ToList()) t.Cancel();
                    throw new OperationCanceledException();
                }
                if (remember) forAll = choice == ConflictChoice.Overwrite;
                return choice == ConflictChoice.Overwrite;
            }
            finally { _askGate.Release(); }
        };
    }

    /// <summary>Runs the items (at most <see cref="MaxParallel"/> at once over all groups), then reports them in one notice.</summary>
    private async Task RunGroupAsync(string heading, List<TransferItem> items)
    {
        if (items.Count == 0) return;
        _groups++;
        foreach (var t in items) t.Group = items;
        IsTransferring = true;
        var results = await Task.WhenAll(items.Select(RunTransferAsync).ToList());
        if (--_groups == 0)
        {
            IsTransferring = false;
            _service.TrimIdle();
        }
        if (_cts.IsCancellationRequested) return; // window closed
        if (NoticeFor(heading, results) is { } notice) Finished?.Invoke(notice);
        RefreshLocal();
        await RefreshRemoteAsync();
    }

    private sealed record TransferResult(string Name, TransferPhase Phase, string Status);

    /// <summary>Null when the user cancelled everything.</summary>
    private static TransferNotice? NoticeFor(string heading, TransferResult[] results)
    {
        int done = results.Count(r => r.Phase == TransferPhase.Done), failed = results.Count(r => r.Phase == TransferPhase.Failed);
        int cancelled = results.Length - done - failed;
        if (cancelled == results.Length) return null;
        var title = heading + (failed == 0 ? " 완료" : done == 0 ? " 실패" : " 일부 실패");
        if (results.Length == 1) return new TransferNotice(title, results[0].Name + "\n" + results[0].Status, failed > 0);
        var message = "성공 " + done + "개, 실패 " + failed + "개" + (cancelled > 0 ? ", 취소 " + cancelled + "개" : "");
        var details = results.Where(r => r.Phase != TransferPhase.Cancelled && r.Status != DoneText)
            .OrderByDescending(r => r.Phase).Select(r => r.Name + " - " + r.Status).ToList(); // failures first
        return new TransferNotice(title, details.Count == 0 ? message : message + "\n\n" + Lines(details), failed > 0);
    }

    private const string DoneText = "완료";

    /// <summary>Never throws: the outcome is in the item and in the result (an item resumed later changes, the result does not).</summary>
    private async Task<TransferResult> RunTransferAsync(TransferItem t)
    {
        var (run, ct) = t.Start(_cts.Token);
        UpdateCounts();
        var hasSlot = false;
        var (phase, status) = (TransferPhase.Done, DoneText);
        try
        {
            await Task.Yield(); // every item of the group is started before the first question can cancel them all
            await _slots.WaitAsync(ct);
            hasSlot = true;
            ActiveTransfers.Add(t);
            var work = t.RunAsync(run, ct);
            UpdateCounts();
            var skipped = await work;
            if (skipped > 0) status += " (이미 있는 파일 " + skipped + "개 건너뜀)";
        }
        catch (OperationCanceledException) { (phase, status) = (TransferPhase.Cancelled, "취소됨"); }
        catch (Exception ex) { (phase, status) = (TransferPhase.Failed, "실패: " + ex.Message); }
        t.Finish(phase, status);
        if (hasSlot)
        {
            ActiveTransfers.Remove(t);
            _slots.Release();
        }
        UpdateCounts();
        return new TransferResult(t.Name, phase, status);
    }

    private void UpdateCounts()
    {
        var waiting = Transfers.Count(t => t.Phase == TransferPhase.Waiting);
        WaitingText = waiting > 0 ? "대기 중 " + waiting + "개" : "";
        OnTransferSelectionChanged();
    }

    /// <summary>취소/재개 depend on every selected row and its state, so the window calls this on each selection change.</summary>
    public void OnTransferSelectionChanged()
    {
        CancelTransfersCommand.NotifyCanExecuteChanged();
        ResumeTransfersCommand.NotifyCanExecuteChanged();
    }

    private static List<TransferItem> Pick(IList? selected, Func<TransferItem, bool> which) =>
        selected?.OfType<TransferItem>().Where(which).ToList() ?? new();

    private static bool CanCancelTransfers(IList? selected) => Pick(selected, t => !t.IsFinished).Count > 0;
    private static bool CanResumeTransfers(IList? selected) => Pick(selected, t => t.IsFailed).Count > 0;

    /// <summary>Running or waiting ones; what was copied so far stays for 재개.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelTransfers))]
    private static void CancelTransfers(IList? selected) => Pick(selected, t => !t.IsFinished).ForEach(t => t.Cancel());

    [RelayCommand]
    private void CancelAll() => CancelTransfers(Transfers);

    [RelayCommand(CanExecute = nameof(CanResumeTransfers), AllowConcurrentExecutions = true)]
    private Task ResumeTransfersAsync(IList? selected)
    {
        var items = Pick(selected, t => t.IsFailed).DistinctBy(t => t.Key, StringComparer.OrdinalIgnoreCase).Where(t => !IsAlreadyQueued(t)).ToList();
        var directions = items.Select(t => t.Direction).Distinct().ToList();
        return RunGroupAsync(directions.Count == 1 ? directions[0] : "전송", items);
    }

    [RelayCommand]
    private void ClearFinished()
    {
        foreach (var t in Transfers.Where(x => x.IsFinished).ToList()) Transfers.Remove(t);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _service.Dispose();
    }
}
