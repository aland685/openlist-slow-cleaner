namespace OpenList.Core.Services;

public sealed class StatusService
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private int _scanRequested;
    private int _reviewRequested;

    private string _phase = "STARTING";
    private string? _lastError;
    private string? _currentPath;
    private int _directoriesScanned;
    private DateTimeOffset? _lastScanStarted;
    private DateTimeOffset? _lastScanFinished;
    private string? _reviewSummary;
    private DateTimeOffset? _nextWakeAt;
    private string? _currentBatch;

    public string Phase { get { lock (_sync) return _phase; } }
    public string? LastError { get { lock (_sync) return _lastError; } }
    public string? CurrentPath { get { lock (_sync) return _currentPath; } }
    public int DirectoriesScanned { get { lock (_sync) return _directoriesScanned; } }
    public DateTimeOffset? LastScanStarted { get { lock (_sync) return _lastScanStarted; } }
    public DateTimeOffset? LastScanFinished { get { lock (_sync) return _lastScanFinished; } }
    public string? ReviewSummary { get { lock (_sync) return _reviewSummary; } }
    public DateTimeOffset? NextWakeAt { get { lock (_sync) return _nextWakeAt; } }
    public string? CurrentBatch { get { lock (_sync) return _currentBatch; } }

    public void SetPhase(string phase)
    {
        lock (_sync) _phase = phase;
    }

    public void SetError(string? error)
    {
        lock (_sync) _lastError = error;
    }

    public void SetScanStarted()
    {
        lock (_sync)
        {
            _lastScanStarted = DateTimeOffset.Now;
            _directoriesScanned = 0;
            _currentPath = null;
            _lastError = null;
        }
    }

    public void SetScanProgress(string path, int directories)
    {
        lock (_sync)
        {
            _currentPath = path;
            _directoriesScanned = directories;
        }
    }

    public void SetScanFinished()
    {
        lock (_sync)
        {
            _lastScanFinished = DateTimeOffset.Now;
            _currentPath = null;
            _phase = "IDLE";
        }
    }

    public void SetReviewSummary(string summary)
    {
        lock (_sync) _reviewSummary = summary;
    }

    public void SetNextWake(DateTimeOffset? at)
    {
        lock (_sync) _nextWakeAt = at;
    }

    public void SetCurrentBatch(string? description)
    {
        lock (_sync) _currentBatch = description;
    }

    public void RequestScan()
    {
        Interlocked.Exchange(ref _scanRequested, 1);
        Wake();
    }

    public bool ConsumeScanRequest() => Interlocked.Exchange(ref _scanRequested, 0) == 1;

    /// <summary>用现有快照重算队列，不重新扫盘。</summary>
    public void RequestReview()
    {
        Interlocked.Exchange(ref _reviewRequested, 1);
        Wake();
    }

    public bool ConsumeReviewRequest() => Interlocked.Exchange(ref _reviewRequested, 0) == 1;

    public void Wake()
    {
        try { _signal.Release(); } catch (SemaphoreFullException) { }
    }

    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return await _signal.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
