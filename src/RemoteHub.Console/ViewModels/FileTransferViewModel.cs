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
    public string Direction { get; init; } = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _status = "대기 중";
    [ObservableProperty] private bool _isFailed;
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
    [ObservableProperty] private string _remotePath = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private FileItem? _selectedLocal;
    [ObservableProperty] private FileItem? _selectedRemote;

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
        if (!resp.Ok) throw new FileTransferException(ErrorText.ToKorean(resp.Error));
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
            var entries = await _service.ListAsync(RemotePath, false, _cts.Token);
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

    private static bool IsReportable(Exception ex) =>
        ex is FileTransferException or IOException or ControlException or Services.ApiException
           or System.Net.Sockets.SocketException or RemoteHub.Protocol.Transport.WsHandshakeException;

    [RelayCommand]
    private async Task RemoteUpAsync()
    {
        RemotePath = RemotePath.Length == 0 ? "" : RemotePath_Parent();
        await RefreshRemoteAsync();
    }

    private string RemotePath_Parent() => Logic.RemotePath.Parent(RemotePath);

    public async Task OpenRemoteAsync(FileItem? item)
    {
        if (item is not { IsDirectory: true }) return;
        RemotePath = item.FullPath;
        await RefreshRemoteAsync();
    }

    [RelayCommand]
    private async Task RemoteMkdirAsync()
    {
        if (RemotePath.Length == 0) { _dialogs.Error("드라이브 목록에서는 폴더를 만들 수 없습니다."); return; }
        var name = _dialogs.Prompt("새 폴더", "폴더 이름");
        if (string.IsNullOrWhiteSpace(name)) return;
        await RunOpAsync(FileOpKind.Mkdir, Logic.RemotePath.Combine(RemotePath, name.Trim()), "");
    }

    [RelayCommand]
    private async Task RemoteRenameAsync()
    {
        if (SelectedRemote == null) return;
        var name = _dialogs.Prompt("이름 바꾸기", "새 이름", SelectedRemote.Name);
        if (string.IsNullOrWhiteSpace(name) || name == SelectedRemote.Name) return;
        await RunOpAsync(FileOpKind.Rename, SelectedRemote.FullPath, Logic.RemotePath.Combine(Logic.RemotePath.Parent(SelectedRemote.FullPath), name.Trim()));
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
    [RelayCommand]
    private async Task UploadAsync(System.Collections.IList? selected)
    {
        var items = SelectedItems(selected, SelectedLocal);
        if (RemotePath.Length == 0) { _dialogs.Error("업로드할 원격 폴더를 먼저 선택하세요."); return; }
        foreach (var item in items)
        {
            var t = NewTransfer("업로드", item.Name);
            var remote = RemotePath;
            await RunTransferAsync(t, p => item.IsDirectory
                ? _service.UploadFolderAsync(item.FullPath, remote, true, p, _cts.Token)
                : _service.UploadAsync(item.FullPath, Logic.RemotePath.Combine(remote, item.Name), true, p, _cts.Token));
        }
        await RefreshRemoteAsync();
    }

    [RelayCommand]
    private async Task DownloadAsync(System.Collections.IList? selected)
    {
        var items = SelectedItems(selected, SelectedRemote);
        if (string.IsNullOrEmpty(LocalPath)) { _dialogs.Error("다운로드할 로컬 폴더를 먼저 선택하세요."); return; }
        foreach (var item in items)
        {
            var t = NewTransfer("다운로드", item.Name);
            var local = LocalPath;
            await RunTransferAsync(t, p => item.IsDirectory
                ? _service.DownloadFolderAsync(item.FullPath, local, p, _cts.Token)
                : _service.DownloadAsync(item.FullPath, FileTransferService.SafeLocal(local, item.Name), p, _cts.Token));
        }
        RefreshLocal();
    }

    private static List<FileItem> SelectedItems(System.Collections.IList? list, FileItem? single)
    {
        var items = list?.OfType<FileItem>().ToList() ?? new();
        if (items.Count == 0 && single != null) items.Add(single);
        return items;
    }

    private TransferItem NewTransfer(string direction, string name)
    {
        var t = new TransferItem { Direction = direction, Name = name };
        Transfers.Add(t);
        return t;
    }

    private async Task RunTransferAsync(TransferItem t, Func<IProgress<TransferProgress>, Task> work)
    {
        await _queue.WaitAsync(_cts.Token);
        try
        {
            t.Status = "진행 중";
            var progress = new Progress<TransferProgress>(p =>
            {
                t.Name = p.Name;
                t.Percent = p.Total == 0 ? 100 : Math.Round(p.Done * 100.0 / p.Total, 1);
                t.Status = FileItem.FormatSize(p.Done) + " / " + FileItem.FormatSize(p.Total);
            });
            await work(progress);
            t.Percent = 100;
            t.Status = "완료 (SHA-256 검증됨)";
        }
        catch (OperationCanceledException) { t.Status = "취소됨"; t.IsFailed = true; }
        catch (Exception ex) when (IsReportable(ex))
        {
            t.IsFailed = true;
            t.Status = "실패: " + ex.Message;
        }
        finally { _queue.Release(); }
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
