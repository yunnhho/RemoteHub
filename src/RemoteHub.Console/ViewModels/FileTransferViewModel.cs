using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Services;
using RemoteHub.Protocol;

namespace RemoteHub.Console.ViewModels;

public sealed class FileItem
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

public sealed partial class TransferItem : ObservableObject
{
    private readonly System.Diagnostics.Stopwatch _elapsed = new();
    private long _firstDone;
    private bool _finished;

    public string Direction { get; init; } = "";
    /// <summary>"업로드 (2/5)": place in the batch, for the progress window.</summary>
    public string Heading { get; init; } = "";
    /// <summary>Stops the whole batch this item belongs to.</summary>
    public IRelayCommand? CancelCommand { get; init; }
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _status = "대기 중";
    /// <summary>Speed and time left.</summary>
    [ObservableProperty] private string _detail = "";
    /// <summary>A check without a percentage is running before or after the copy itself.</summary>
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private bool _isFailed;

    public void Apply(TransferProgress p)
    {
        if (_finished) return; // a late update must not replace the result
        Name = p.Name;
        if (p.Stage != TransferStage.Transferring)
        {
            Status = p.Stage switch
            {
                TransferStage.CheckingLocal => "내 PC에서 파일 검사 중…",
                TransferStage.CheckingRemote => "원격 PC에서 파일 검사 중…",
                _ => "폴더 목록을 가져오는 중…",
            };
            Detail = "파일이 크거나 많으면 몇 분 걸릴 수 있습니다.";
            IsIndeterminate = true;
            return;
        }
        if (!_elapsed.IsRunning) { _elapsed.Start(); _firstDone = p.Done; } // a resumed part does not count as speed
        IsIndeterminate = false;
        Percent = p.Total == 0 ? 100 : Math.Round(p.Done * 100.0 / p.Total, 1);
        Status = FileItem.FormatSize(p.Done) + " / " + FileItem.FormatSize(p.Total);
        Detail = RateText(p.Done - _firstDone, p.Total - p.Done, _elapsed.Elapsed);
    }

    /// <param name="percent">null = leave the bar where it is</param>
    public void Finish(string status, bool failed, double? percent = null)
    {
        _finished = true;
        if (percent is { } v) Percent = v;
        IsIndeterminate = false;
        IsFailed = failed;
        Detail = "";
        Status = status;
    }

    /// <summary>"12.5 MB/s · 약 3분 남음" from the average so far; empty in the first second.</summary>
    public static string RateText(long moved, long left, TimeSpan elapsed)
    {
        if (moved <= 0 || elapsed < TimeSpan.FromSeconds(1)) return "";
        var perSecond = moved / elapsed.TotalSeconds;
        var seconds = left / perSecond;
        var time = seconds < 60 ? "1분 미만" : seconds < 3600 ? "약 " + Math.Ceiling(seconds / 60) + "분"
            : "약 " + Math.Floor(seconds / 3600) + "시간 " + Math.Floor(seconds % 3600 / 60) + "분";
        return FileItem.FormatSize((long)perSecond) + "/s · " + time + " 남음";
    }
}

public sealed partial class FileTransferViewModel : ObservableObject, IDisposable
{
    private readonly AppSession _session;
    private readonly DeviceRow _device;
    private readonly IDialogService _dialogs;
    private readonly FileTransferService _service;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _queue = new(1, 1);

    public ObservableCollection<FileItem> LocalItems { get; } = new();
    public ObservableCollection<FileItem> RemoteItems { get; } = new();
    public ObservableCollection<TransferItem> Transfers { get; } = new();

    [ObservableProperty] private string _localPath = "";
    [ObservableProperty] private string _remoteDir = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(UploadCommand))] private FileItem? _selectedLocal;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(DownloadCommand))] private FileItem? _selectedRemote;
    /// <summary>The transfer running now, null when nothing runs: drives the progress window.</summary>
    [ObservableProperty] private TransferItem? _activeTransfer;
    private int _batches;

    public string Title => _device.Name + " - 파일 전송";

    public FileTransferViewModel(AppSession session, DeviceRow device, IDialogService dialogs, FileTransferService? service = null)
    {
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
        LocalItems.Clear();
        try
        {
            if (string.IsNullOrEmpty(LocalPath))
            {
                foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady))
                    LocalItems.Add(new FileItem { Name = d.Name, FullPath = d.Name, IsDirectory = true });
                return;
            }
            var di = new DirectoryInfo(LocalPath);
            foreach (var d in di.EnumerateDirectories().OrderBy(x => x.Name))
                LocalItems.Add(new FileItem { Name = d.Name, FullPath = d.FullName, IsDirectory = true, Modified = d.LastWriteTime });
            foreach (var f in di.EnumerateFiles().OrderBy(x => x.Name))
                LocalItems.Add(new FileItem { Name = f.Name, FullPath = f.FullName, Size = f.Length, Modified = f.LastWriteTime });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = "로컬 폴더를 열 수 없습니다: " + ex.Message;
        }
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
    [RelayCommand]
    public async Task RefreshRemoteAsync()
    {
        try
        {
            StatusText = "원격 목록을 가져오는 중…";
            var entries = await _service.ListAsync(RemoteDir, false, _cts.Token);
            RemoteItems.Clear();
            foreach (var e in entries.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                RemoteItems.Add(new FileItem
                {
                    Name = e.Name, FullPath = e.FullPath, IsDirectory = e.IsDirectory, Size = (long)e.Size,
                    Modified = e.ModifiedUnixMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(e.ModifiedUnixMs).LocalDateTime : null,
                });
            StatusText = "";
        }
        catch (Exception ex) when (IsReportable(ex)) { StatusText = ex.Message; }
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
    private async Task RemoteDeleteAsync()
    {
        var item = SelectedRemote;
        if (item == null) return;
        if (!_dialogs.Confirm("'" + item.Name + "'" + (item.IsDirectory ? " 폴더와 모든 내용을" : " 파일을") + " 원격 장비에서 삭제하시겠습니까?", "삭제")) return;
        await RunOpAsync(FileOpKind.Delete, item.FullPath, "", item.IsDirectory);
    }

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

    [RelayCommand(CanExecute = nameof(CanUpload))]
    private async Task UploadAsync(System.Collections.IList? selected)
    {
        var items = SelectedItems(selected, SelectedLocal);
        if (RemoteDir.Length == 0) { _dialogs.Error("업로드할 원격 폴더를 먼저 선택하세요."); return; }
        var remote = RemoteDir;
        await RunBatchAsync("업로드", items, (item, onExists, p, ct) => item.IsDirectory
            ? _service.UploadFolderAsync(item.FullPath, remote, onExists, p, ct)
            : _service.UploadAsync(item.FullPath, RemotePath.Combine(remote, item.Name), onExists, p, ct));
        if (!_cts.IsCancellationRequested) await RefreshRemoteAsync();
    }

    [RelayCommand(CanExecute = nameof(CanDownload))]
    private async Task DownloadAsync(System.Collections.IList? selected)
    {
        var items = SelectedItems(selected, SelectedRemote);
        if (string.IsNullOrEmpty(LocalPath)) { _dialogs.Error("다운로드할 로컬 폴더를 먼저 선택하세요."); return; }
        var local = LocalPath;
        await RunBatchAsync("다운로드", items, (item, onExists, p, ct) => item.IsDirectory
            ? _service.DownloadFolderAsync(item.FullPath, local, onExists, p, ct)
            : _service.DownloadAsync(item.FullPath, FileTransferService.SafeLocal(local, item.Name), onExists, p, ct));
        RefreshLocal();
    }

    /// <summary>Runs one transfer and returns the number of skipped files.</summary>
    private delegate Task<int> TransferWork(FileItem item, Func<string, bool> onExists, IProgress<TransferProgress> progress, CancellationToken ct);

    /// <summary>One click on 업로드/다운로드: the items one after another; 취소 stops the rest too.</summary>
    private async Task RunBatchAsync(string direction, List<FileItem> items, TransferWork work)
    {
        // Not disposed: the progress window may still offer this batch's 취소 while the next one waits.
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var cancel = new RelayCommand(cts.Cancel);
        var onExists = ConflictPrompt(several: items.Count > 1 || items.Any(i => i.IsDirectory));
        _batches++;
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var t = new TransferItem
                {
                    Direction = direction, Name = item.Name, CancelCommand = cancel,
                    Heading = direction + (items.Count > 1 ? " (" + (i + 1) + "/" + items.Count + ")" : ""),
                };
                Transfers.Add(t);
                if (!await RunTransferAsync(t, p => work(item, onExists, p, cts.Token), cts.Token)) return;
            }
        }
        finally
        {
            if (--_batches == 0) ActiveTransfer = null;
        }
    }

    /// <summary>Asks about each existing file until "모두 적용" is chosen; 취소 ends the batch.</summary>
    private Func<string, bool> ConflictPrompt(bool several)
    {
        ConflictChoice? forAll = null;
        return path =>
        {
            if (forAll is not { } choice)
            {
                (choice, var remember) = _dialogs.AskConflict(path, several);
                if (remember) forAll = choice;
            }
            return choice == ConflictChoice.Cancel ? throw new OperationCanceledException() : choice == ConflictChoice.Overwrite;
        };
    }

    private static List<FileItem> SelectedItems(System.Collections.IList? list, FileItem? single)
    {
        var items = list?.OfType<FileItem>().ToList() ?? new();
        if (items.Count == 0 && single != null) items.Add(single);
        return items;
    }

    public const string WaitingText = "장비 복구 대기 중… (연결되면 이어서 전송)";

    /// <summary>False when it was cancelled.</summary>
    private async Task<bool> RunTransferAsync(TransferItem t, Func<IProgress<TransferProgress>, Task<int>> work, CancellationToken ct)
    {
        void OnWaiting()
        {
            t.Status = WaitingText;
            t.Detail = "";
        }
        var running = false;
        try
        {
            await _queue.WaitAsync(ct);
            running = true;
            _service.WaitingForDevice += OnWaiting; // one transfer at a time (_queue), so the event is about this one
            t.Status = "진행 중";
            ActiveTransfer = t;
            var skipped = await work(new Progress<TransferProgress>(t.Apply));
            t.Finish(skipped == 0 ? "완료" : "완료 (이미 있는 파일 " + skipped + "개 건너뜀)", failed: false, percent: 100);
            return true;
        }
        catch (OperationCanceledException)
        {
            t.Finish("취소됨", failed: true);
            return false;
        }
        catch (Exception ex) when (IsReportable(ex))
        {
            t.Finish("실패: " + ex.Message, failed: true);
            return true;
        }
        finally
        {
            if (running)
            {
                _service.WaitingForDevice -= OnWaiting;
                _queue.Release();
            }
        }
    }

    [RelayCommand]
    private void ClearFinished()
    {
        foreach (var t in Transfers.Where(x => x.Percent >= 100 || x.IsFailed).ToList()) Transfers.Remove(t);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _service.Dispose();
    }
}
