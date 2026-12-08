using OpenList.Core.Models;

namespace OpenList.Core.Delete;

public sealed class DeleteQueue
{
    private readonly object _sync = new();
    private readonly string _path;
    private readonly AppLogger _log;
    private QueueFile _file;

    public DeleteQueue(string path, AppLogger log)
    {
        _path = path;
        _log = log;
        _file = JsonFile.Load<QueueFile>(path) ?? new QueueFile();
        _file.Items ??= new List<QueueItem>();
    }

    public QueueCounts Counts
    {
        get
        {
            lock (_sync)
            {
                return new QueueCounts
                {
                    Pending = _file.Items.Count(i => i.Status == QueueStatus.Pending),
                    PendingReview = _file.Items.Count(i => i.Status == QueueStatus.PendingReview),
                    Done = _file.Items.Count(i => i.Status == QueueStatus.Done),
                    Failed = _file.Items.Count(i => i.Status == QueueStatus.Failed),
                    Skipped = _file.Items.Count(i => i.Status == QueueStatus.Skipped)
                };
            }
        }
    }

    public int PendingCount
    {
        get { lock (_sync) return _file.Items.Count(i => i.Status == QueueStatus.Pending); }
    }

    public bool IsPending(string path)
    {
        lock (_sync)
        {
            return _file.Items.Any(i =>
                string.Equals(i.Path, path, StringComparison.Ordinal) &&
                (i.Status == QueueStatus.Pending || i.Status == QueueStatus.PendingReview));
        }
    }

    public DateTimeOffset? NextPendingAt
    {
        get
        {
            lock (_sync)
            {
                return _file.Items
                    .Where(i => i.Status == QueueStatus.Pending)
                    .Select(i => i.NextAt)
                    .Where(t => t.HasValue)
                    .Min();
            }
        }
    }

    public List<QueueItem> Query(string? status = null, int limit = 200, int offset = 0)
    {
        lock (_sync)
        {
            IEnumerable<QueueItem> query = _file.Items;
            if (!string.IsNullOrWhiteSpace(status))
                query = query.Where(i => string.Equals(i.Status, status, StringComparison.OrdinalIgnoreCase));
            return query
                .OrderByDescending(i => i.CreatedAt)
                .ThenBy(i => i.Path, StringComparer.Ordinal)
                .Skip(Math.Max(0, offset))
                .Take(Math.Clamp(limit, 1, 5000))
                .Select(i => i.Clone())
                .ToList();
        }
    }

    public int Count(string? status = null)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(status)) return _file.Items.Count;
            return _file.Items.Count(i =>
                string.Equals(i.Status, status, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void ReplacePending(IEnumerable<QueueItem> newItems)
    {
        lock (_sync)
        {
            _file.Items.RemoveAll(i =>
                i.Status == QueueStatus.Pending ||
                i.Status == QueueStatus.PendingReview ||
                i.Status == QueueStatus.Skipped);

            var known = new HashSet<string>(
                _file.Items.Select(i => $"{i.Path}|{i.IsDir}"),
                StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var item in newItems)
            {
                var key = $"{item.Path}|{item.IsDir}";
                if (known.Contains(key) || !seen.Add(key)) continue;
                _file.Items.Add(item);
            }

            PruneHistory();
            SaveUnlocked();
        }
        _log.Info($"待删队列已更新: pending={Counts.Pending}, review={Counts.PendingReview}");
    }

    public List<QueueItem> TakeBatch(DateTimeOffset now, int max, out string? parent)
    {
        lock (_sync)
        {
            parent = null;
            var candidates = _file.Items
                .Where(i => i.Status == QueueStatus.Pending && (i.NextAt == null || i.NextAt <= now))
                .ToList();
            if (candidates.Count == 0) return new List<QueueItem>();

            var group = candidates
                .GroupBy(i => i.Parent, StringComparer.Ordinal)
                .OrderBy(g => g.Min(i => i.NextAt ?? DateTimeOffset.MinValue))
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .First();

            parent = group.Key;
            var result = group
                .OrderBy(i => i.CreatedAt)
                .ThenBy(i => i.Path, StringComparer.Ordinal)
                .Take(Math.Max(1, max))
                .ToList();
            return result.Select(i => i.Clone()).ToList();
        }
    }

    public void MarkDone(string path, string note)
    {
        lock (_sync)
        {
            foreach (var item in _file.Items.Where(i =>
                         string.Equals(i.Path, path, StringComparison.Ordinal) &&
                         (i.Status == QueueStatus.Pending || i.Status == QueueStatus.PendingReview)))
            {
                item.Status = QueueStatus.Done;
                item.DeletedAt = DateTimeOffset.Now;
                item.LastError = note;
            }
            SaveUnlocked();
        }
    }

    /// <summary>批量标记完成，只落盘一次。</summary>
    public void MarkDoneBatch(IEnumerable<string> paths, string note)
    {
        lock (_sync)
        {
            var set = new HashSet<string>(paths, StringComparer.Ordinal);
            var changed = false;
            foreach (var item in _file.Items.Where(i => set.Contains(i.Path) &&
                         (i.Status == QueueStatus.Pending || i.Status == QueueStatus.PendingReview)))
            {
                item.Status = QueueStatus.Done;
                item.DeletedAt = DateTimeOffset.Now;
                item.LastError = note;
                changed = true;
            }
            if (changed) SaveUnlocked();
        }
    }

    public void MarkDescendantsDone(string dirPath, string note)
    {
        lock (_sync)
        {
            var prefix = dirPath.TrimEnd('/') + "/";
            foreach (var item in _file.Items.Where(i =>
                         i.Path.StartsWith(prefix, StringComparison.Ordinal) &&
                         (i.Status == QueueStatus.Pending || i.Status == QueueStatus.PendingReview)))
            {
                item.Status = QueueStatus.Done;
                item.DeletedAt = DateTimeOffset.Now;
                item.LastError = note;
            }
            SaveUnlocked();
        }
    }

    /// <summary>批量标记子项完成，只落盘一次。</summary>
    public void MarkDescendantsDoneBatch(IEnumerable<string> dirPaths, string note)
    {
        lock (_sync)
        {
            var prefixes = dirPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.TrimEnd('/') + "/")
                .ToList();
            if (prefixes.Count == 0) return;

            var changed = false;
            foreach (var item in _file.Items.Where(i =>
                         (i.Status == QueueStatus.Pending || i.Status == QueueStatus.PendingReview) &&
                         prefixes.Any(p => i.Path.StartsWith(p, StringComparison.Ordinal))))
            {
                item.Status = QueueStatus.Done;
                item.DeletedAt = DateTimeOffset.Now;
                item.LastError = note;
                changed = true;
            }
            if (changed) SaveUnlocked();
        }
    }

    public void MarkFailed(string path, string error, DateTimeOffset nextAt, bool finalFailure)
    {
        lock (_sync)
        {
            foreach (var item in _file.Items.Where(i =>
                         string.Equals(i.Path, path, StringComparison.Ordinal) &&
                         (i.Status == QueueStatus.Pending || i.Status == QueueStatus.PendingReview)))
            {
                item.Attempts++;
                item.LastError = error;
                if (finalFailure)
                {
                    item.Status = QueueStatus.Failed;
                }
                else
                {
                    item.NextAt = nextAt;
                }
            }
            SaveUnlocked();
        }
    }

    public int MarkSkipped(string path, string note)
    {
        lock (_sync)
        {
            var count = 0;
            foreach (var item in _file.Items.Where(i =>
                         string.Equals(i.Path, path, StringComparison.Ordinal) &&
                         (i.Status == QueueStatus.Pending || i.Status == QueueStatus.PendingReview)))
            {
                item.Status = QueueStatus.Skipped;
                item.LastError = note;
                count++;
            }
            if (count > 0) SaveUnlocked();
            return count;
        }
    }

    public void MarkAllPending(DateTimeOffset nextAt)
    {
        lock (_sync)
        {
            foreach (var item in _file.Items.Where(i => i.Status == QueueStatus.Pending))
                item.NextAt = nextAt;
            SaveUnlocked();
        }
    }

    public int RetryFailed()
    {
        lock (_sync)
        {
            var count = 0;
            foreach (var item in _file.Items.Where(i => i.Status == QueueStatus.Failed))
            {
                item.Status = QueueStatus.Pending;
                item.Attempts = 0;
                item.NextAt = DateTimeOffset.Now;
                item.LastError = "手动重试";
                count++;
            }
            if (count > 0) SaveUnlocked();
            return count;
        }
    }

    public List<string> ClearDone()
    {
        List<string> removedPaths;
        lock (_sync)
        {
            removedPaths = _file.Items
                .Where(i => i.Status == QueueStatus.Done)
                .Select(i => i.Path)
                .ToList();
            if (removedPaths.Count == 0) return removedPaths;
            _file.Items.RemoveAll(i => i.Status == QueueStatus.Done);
            SaveUnlocked();
        }
        _log.Info($"已清空队列中 {removedPaths.Count} 条已删除记录");
        return removedPaths;
    }

    public void Save()
    {
        lock (_sync) SaveUnlocked();
    }

    private void SaveUnlocked()
    {
        JsonFile.Save(_path, _file);
    }

    private void PruneHistory()
    {
        const int keep = 3000;
        var done = _file.Items
            .Select((item, index) => (item, index))
            .Where(x => x.item.Status == QueueStatus.Done)
            .OrderByDescending(x => x.item.DeletedAt ?? x.item.CreatedAt)
            .Skip(keep)
            .Select(x => x.index)
            .OrderByDescending(i => i)
            .ToList();
        foreach (var index in done) _file.Items.RemoveAt(index);
    }
}
