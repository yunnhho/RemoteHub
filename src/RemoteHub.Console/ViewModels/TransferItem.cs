using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Services;

namespace RemoteHub.Console.ViewModels;

public enum TransferPhase { Waiting, Running, Done, Cancelled, Failed }

/// <summary>Copies one item; returns the number of skipped files.</summary>
public delegate Task<int> TransferWork(IProgress<TransferProgress> progress, TransferState state, CancellationToken ct);

/// <summary>One selected file or folder in the transfer list. Cancelled and failed ones can be started again and resume.</summary>
public sealed partial class TransferItem : ObservableObject
{
    public const string WaitingText = "대기 중";
    public const string DeviceWaitText = "장비 복구 대기 중… (연결되면 이어서 전송)";
    private readonly object _gate = new(); // progress may arrive on another thread than the result
    private readonly System.Diagnostics.Stopwatch _elapsed = new();
    private readonly TransferState _state = new();
    private long _firstDone;
    private int _run;
    private CancellationTokenSource? _cts;

    public string Direction { get; init; } = "";
    /// <summary>The selected file or folder; stays the same while a folder's files go by (<see cref="CurrentName"/>).</summary>
    public string Name { get; init; } = "";
    /// <summary>Direction and target path: two unfinished transfers must not write the same target.</summary>
    public string Key { get; init; } = "";
    /// <summary>The file or folder on the remote PC; empty when nothing is transferred (zip).</summary>
    public string RemotePath { get; init; } = "";
    public TransferWork Work { get; init; } = (_, _, _) => Task.FromResult(0);

    /// <summary>Folders of a folder download whose files are missing from it.</summary>
    public int MissingFolders => _state.MissingFolders;

    /// <summary>Items started by the same click.</summary>
    public IReadOnlyList<TransferItem> Group { get; set; } = [];

    /// <summary>File being copied right now, for the progress window.</summary>
    [ObservableProperty] private string _currentName = "";
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _status = WaitingText;
    /// <summary>Speed and time left.</summary>
    [ObservableProperty] private string _detail = "";
    /// <summary>A check without a percentage is running before or after the copy itself.</summary>
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFinished), nameof(IsFailed))]
    private TransferPhase _phase;

    public bool IsFinished => Phase == TransferPhase.Done || IsFailed;
    /// <summary>Cancelled or failed: can be resumed.</summary>
    public bool IsFailed => Phase is TransferPhase.Cancelled or TransferPhase.Failed;

    [RelayCommand]
    public void Cancel() => _cts?.Cancel();

    /// <summary>Why it was cancelled when it was not the user; null again after a resume.</summary>
    public string? StopReason { get; private set; }

    public void Stop(string reason)
    {
        StopReason = reason;
        Cancel();
    }

    /// <summary>Back to waiting, for the first start and for a resume. The returned run number goes to <see cref="Apply"/>.</summary>
    public (int Run, CancellationToken Token) Start(CancellationToken life)
    {
        lock (_gate)
        {
            _cts?.Dispose(); // of the finished run
            _cts = CancellationTokenSource.CreateLinkedTokenSource(life);
            StopReason = null;
            _elapsed.Reset();
            CurrentName = Name;
            Status = WaitingText;
            Detail = "";
            Phase = TransferPhase.Waiting;
            return (++_run, _cts.Token);
        }
    }

    public Task<int> RunAsync(int run, CancellationToken ct)
    {
        lock (_gate)
        {
            Phase = TransferPhase.Running;
            Status = "진행 중";
        }
        return Work(new Progress<TransferProgress>(p => Apply(p, run)), _state, ct);
    }

    public void Apply(TransferProgress p, int run)
    {
        lock (_gate)
        {
            if (run != _run || IsFinished) return; // a late update must not replace the result
            if (p.Name.Length > 0) CurrentName = p.Name;
            if (p.Stage != TransferStage.Transferring)
            {
                ApplyStage(p.Stage);
                return;
            }
            if (!_elapsed.IsRunning) // a resumed part does not count as speed
            {
                _elapsed.Start();
                _firstDone = p.Done;
            }
            IsIndeterminate = false;
            Percent = p.Total == 0 ? 100 : Math.Round(p.Done * 100.0 / p.Total, 1);
            Status = FormatMb(p.Done) + " / " + FormatMb(p.Total);
            Detail = RateText(p.Done - _firstDone, p.Total - p.Done, _elapsed.Elapsed);
        }
    }

    private void ApplyStage(TransferStage stage)
    {
        Status = stage switch
        {
            TransferStage.CheckingLocal => "내 PC에서 파일 검사 중…",
            TransferStage.CheckingRemote => "원격 PC에서 파일 검사 중…",
            TransferStage.WaitingForDevice => DeviceWaitText,
            TransferStage.Compressing => "압축하는 중…",
            _ => "폴더 목록을 가져오는 중…",
        };
        Detail = stage == TransferStage.WaitingForDevice ? "" : "몇 분 걸릴 수 있습니다.";
        IsIndeterminate = true;
    }

    public void Finish(TransferPhase phase, string status)
    {
        lock (_gate)
        {
            if (phase == TransferPhase.Done) Percent = 100;
            IsIndeterminate = false;
            Detail = "";
            Status = status;
            Phase = phase;
        }
    }

    /// <summary>Like <see cref="FileItem.FormatSize"/> but never below MB: "0.3 MB" for 300 KB. Anything above zero is at least 0.1 MB.</summary>
    public static string FormatMb(long bytes)
    {
        const double Mb = 1024 * 1024;
        if (bytes >= Mb) return FileItem.FormatSize(bytes);
        return (bytes <= 0 ? 0 : Math.Max(0.1, bytes / Mb)).ToString("0.#") + " MB";
    }

    /// <summary>"12.5 MB/s · 약 3분 남음" from the average so far; empty in the first second.</summary>
    public static string RateText(long moved, long left, TimeSpan elapsed)
    {
        if (moved <= 0 || elapsed < TimeSpan.FromSeconds(1)) return "";
        var perSecond = moved / elapsed.TotalSeconds;
        var seconds = left / perSecond;
        var time = seconds < 60 ? "1분 미만" : seconds < 3600 ? "약 " + Math.Ceiling(seconds / 60) + "분"
            : "약 " + Math.Floor(seconds / 3600) + "시간 " + Math.Floor(seconds % 3600 / 60) + "분";
        return FormatMb((long)perSecond) + "/s · " + time + " 남음";
    }
}
