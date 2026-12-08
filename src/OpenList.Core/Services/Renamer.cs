using OpenList.Core.Api;
using OpenList.Core.Delete;
using OpenList.Core.Index;
using OpenList.Core.Models;
using OpenList.Core.Rules;
using OpenList.Core.Safety;

namespace OpenList.Core.Services;

public sealed record RenameCandidate(string Path, string OldName, string NewName, long Size);

public sealed record RenameResult(int Renamed, int Skipped, int Failed, IReadOnlyList<string> Messages);

/// <summary>
/// 文件名净化：只重命名大于阈值、且不在待删队列里的文件。
/// </summary>
public sealed class Renamer
{
    private readonly AppConfig _config;
    private readonly OpenListClient _client;
    private readonly IndexStore _index;
    private readonly DeleteQueue _queue;
    private readonly ManualRules _manual;
    private readonly Journal _journal;
    private readonly AppLogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _statsSync = new();

    private bool _isRunning;
    private int _renamedThisRun;
    private int _failedThisRun;
    private string? _currentItem;
    private DateTimeOffset? _lastRunAt;
    private int _cachedPendingCount;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

    public Renamer(AppConfig config, OpenListClient client, IndexStore index, DeleteQueue queue,
        ManualRules manual, Journal journal, AppLogger log)
    {
        _config = config;
        _client = client;
        _index = index;
        _queue = queue;
        _manual = manual;
        _journal = journal;
        _log = log;
    }

    public bool IsRunning { get { lock (_statsSync) return _isRunning; } }
    public int RenamedThisRun { get { lock (_statsSync) return _renamedThisRun; } }
    public int FailedThisRun { get { lock (_statsSync) return _failedThisRun; } }
    public string? CurrentItem { get { lock (_statsSync) return _currentItem; } }
    public DateTimeOffset? LastRunAt { get { lock (_statsSync) return _lastRunAt; } }

    public void InvalidateCache()
    {
        lock (_statsSync) _cachedAt = DateTimeOffset.MinValue;
    }

    public int PendingCount()
    {
        lock (_statsSync)
        {
            if (DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromSeconds(5))
                return _cachedPendingCount;
        }
        var count = BuildCandidates().Count;
        lock (_statsSync)
        {
            _cachedPendingCount = count;
            _cachedAt = DateTimeOffset.UtcNow;
        }
        return count;
    }

    public (List<RenameCandidate> Items, int Total) QueryQueue(int page, int pageSize)
    {
        var all = BuildCandidates();
        lock (_statsSync)
        {
            _cachedPendingCount = all.Count;
            _cachedAt = DateTimeOffset.UtcNow;
        }
        var size = Math.Clamp(pageSize, 1, 500);
        var totalPages = Math.Max(1, (int)Math.Ceiling(all.Count / (double)size));
        var current = Math.Clamp(page, 1, totalPages);
        var slice = all.Skip((current - 1) * size).Take(size).ToList();
        return (slice, all.Count);
    }

    public IReadOnlyList<RenameCandidate> Preview(int limit = 50)
    {
        return BuildCandidates().Take(Math.Clamp(limit, 1, 500)).ToList();
    }

    public async Task<RenameResult> RunAsync(CancellationToken ct, int maxItems = 0)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
            return new RenameResult(0, 0, 0, new[] { "已有净化任务在运行" });

        lock (_statsSync)
        {
            _isRunning = true;
            _currentItem = null;
        }

        try
        {
            var candidates = BuildCandidates();
            if (maxItems > 0 && candidates.Count > maxItems)
                candidates = candidates.Take(maxItems).ToList();
            if (candidates.Count == 0)
            {
                lock (_statsSync) _lastRunAt = DateTimeOffset.Now;
                return new RenameResult(0, 0, 0, Array.Empty<string>());
            }

            var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
            var errors = new List<string>();

            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                lock (_statsSync) _currentItem = candidate.OldName;
                try
                {
                    await _client.RenameAsync(candidate.Path, candidate.NewName, ct).ConfigureAwait(false);
                    renamed[candidate.Path] = candidate.NewName;
                    lock (_statsSync) _renamedThisRun++;
                    _journal.Write("RENAME", candidate.Path, "ok", candidates.Count,
                        $"-> {candidate.NewName}");
                    _log.Info($"改名成功: {candidate.OldName} -> {candidate.NewName}");
                }
                catch (RiskControlException)
                {
                    if (renamed.Count > 0) _index.ApplyRenames(renamed);
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lock (_statsSync) _failedThisRun++;
                    errors.Add($"{candidate.Path}: {ex.Message}");
                    _journal.Write("RENAME", candidate.Path, "error", candidates.Count, ex.Message);
                    _log.Warn($"改名失败: {candidate.Path} | {ex.Message}");
                }
            }

            _index.ApplyRenames(renamed);
            var result = new RenameResult(
                renamed.Count,
                Math.Max(0, candidates.Count - renamed.Count - errors.Count),
                errors.Count,
                errors.Take(20).ToList());
            _log.Info($"文件名净化完成: 成功 {result.Renamed}, 失败 {result.Failed}");
            return result;
        }
        finally
        {
            lock (_statsSync)
            {
                _isRunning = false;
                _currentItem = null;
                _lastRunAt = DateTimeOffset.Now;
                _cachedAt = DateTimeOffset.MinValue;
            }
            _gate.Release();
        }
    }

    private List<RenameCandidate> BuildCandidates()
    {
        var snapshot = _index.Current;
        if (snapshot == null) return new List<RenameCandidate>();

        var minBytes = _config.Safety.RenameMinSizeMb * 1024L * 1024L;
        var removeBrackets = _config.Safety.RenameRemoveBracketCodes;
        var customRules = _config.Safety.RenameCustomRules;
        var useBuiltin = _config.Safety.RenameUseBuiltinRules;

        var siblings = snapshot.Items
            .GroupBy(i => i.Parent, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => new HashSet<string>(g.Select(x => x.Name), StringComparer.OrdinalIgnoreCase),
                StringComparer.Ordinal);

        var result = new List<RenameCandidate>();
        foreach (var item in snapshot.Items)
        {
            if (item.IsDir || item.Size < minBytes) continue;

            var newName = NameCleaner.Clean(item.Name, removeBrackets, customRules, useBuiltin);
            if (string.Equals(newName, item.Name, StringComparison.Ordinal)) continue;
            if (_manual.IsRenameIgnored(item.Path)) continue;
            if (_queue.IsPending(item.Path) || HasPendingAncestor(item.Path)) continue;
            if (siblings.TryGetValue(item.Parent, out var names) && names.Contains(newName)) continue;

            result.Add(new RenameCandidate(item.Path, item.Name, newName, item.Size));
        }

        return result;
    }

    private bool HasPendingAncestor(string path)
    {
        var cur = Scanner.ParentOf(path);
        while (!string.IsNullOrEmpty(cur) && cur != "/")
        {
            if (_queue.IsPending(cur)) return true;
            var parent = Scanner.ParentOf(cur);
            if (parent == cur) break;
            cur = parent;
        }
        return false;
    }
}
