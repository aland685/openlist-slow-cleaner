using OpenList.Core.Api;
using OpenList.Core.Index;
using OpenList.Core.Models;
using OpenList.Core.Rules;

namespace OpenList.Core.Services;

public sealed class Scanner
{
    private readonly AppConfig _config;
    private readonly OpenListClient _client;
    private readonly RuleEngine _rules;
    private readonly IndexStore _index;
    private readonly AppLogger _log;
    private readonly StatusService _status;

    public Scanner(AppConfig config, OpenListClient client, RuleEngine rules,
        IndexStore index, AppLogger log, StatusService status)
    {
        _config = config;
        _client = client;
        _rules = rules;
        _index = index;
        _log = log;
        _status = status;
    }

    public async Task<SnapshotFile> ScanAsync(CancellationToken ct)
    {
        var previous = _index.Current;
        var prevByPath = previous?.Items
            .GroupBy(i => i.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal)
            ?? new Dictionary<string, FsItem>(StringComparer.Ordinal);

        var incompletePrefixes = BuildIncompletePrefixes(previous);
        var canReuse = _config.Scan.Incremental &&
                       previous != null &&
                       previous.Depth == _config.Scan.Depth;

        var snapshot = new SnapshotFile
        {
            CreatedAt = DateTimeOffset.Now,
            Depth = _config.Scan.Depth,
            Roots = _config.OpenList.Roots().ToList()
        };

        var items = new List<FsItem>();
        var byPath = new Dictionary<string, FsItem>(StringComparer.Ordinal);
        var queue = new Queue<(string Root, string Path, int Depth)>();

        foreach (var root in snapshot.Roots)
        {
            if (byPath.ContainsKey(root)) continue;
            var rootItem = new FsItem
            {
                Path = root,
                Parent = ParentOf(root),
                Name = NameOf(root),
                RootPath = root,
                IsDir = true,
                Scanned = false
            };
            items.Add(rootItem);
            byPath[root] = rootItem;
            queue.Enqueue((root, root, 0));
        }

        var dirCount = 0;
        var errors = 0;
        var rootFailed = false;

        try
        {
            while (queue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (root, path, depth) = queue.Dequeue();
                var dirItem = byPath[path];

                _status.SetScanProgress(path, dirCount);

                // 增量复用：只有服务端提供目录 mtime 且整棵旧子树都扫描完整时才复用。
                if (canReuse &&
                    prevByPath.TryGetValue(path, out var oldDir) &&
                    oldDir.Scanned &&
                    oldDir.Modified.HasValue &&
                    dirItem.Modified.HasValue &&
                    oldDir.Modified.Value == dirItem.Modified.Value &&
                    !incompletePrefixes.Contains(path))
                {
                    var copied = ReuseSubtree(previous!, path, root, byPath, items);
                    dirItem.Scanned = true;
                    dirCount++;
                    _log.Info($"增量复用 {copied} 项: {path}");
                    continue;
                }

                List<FsItem> children;
                try
                {
                    children = await _client.ListDirectoryAsync(path, ct).ConfigureAwait(false);
                    errors = 0;
                }
                catch (RiskControlException)
                {
                    SavePartial(snapshot, items);
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors++;
                    dirItem.Scanned = false;
                    if (path == root) rootFailed = true;
                    _log.Warn($"列目录失败({errors}): {path} | {ex.Message}");
                    if (errors >= 10)
                        throw new InvalidOperationException($"连续 {errors} 个目录读取失败，停止本次扫描", ex);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, errors * 3)), ct).ConfigureAwait(false);
                    continue;
                }

                dirItem.Scanned = true;
                dirCount++;

                var hasMainVideo = _rules.HasMainVideo(children);
                var parentName = dirItem.Name;

                foreach (var child in children)
                {
                    child.Path = OpenListClient.Combine(path, child.Name);
                    child.Parent = path;
                    child.RootPath = root;
                    child.Scanned = false;

                    if (byPath.ContainsKey(child.Path)) continue;

                    if (!child.IsDir)
                    {
                        var verdict = _rules.EvaluateFile(child, children, hasMainVideo, parentName);
                        child.IsAd = verdict.IsAd;
                    }

                    items.Add(child);
                    byPath[child.Path] = child;

                    if (child.IsDir && depth + 1 <= _config.Scan.Depth)
                        queue.Enqueue((root, child.Path, depth + 1));
                    else if (child.IsDir)
                        child.Truncated = true;
                }

                if (_config.Scan.DelayMs > 0)
                    await Task.Delay(_config.Scan.DelayMs, ct).ConfigureAwait(false);

                if (dirCount % 25 == 0)
                {
                    _log.Info($"扫描进度: {dirCount} 个目录, {items.Count} 项, 当前 {path}");
                    SavePartial(snapshot, items);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (RiskControlException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SavePartial(snapshot, items);
            _status.SetError(ex.Message);
            _log.Error("扫描中止", ex);
            throw;
        }

        if (rootFailed)
        {
            SavePartial(snapshot, items);
            throw new InvalidOperationException("至少一个根路径读取失败，本次快照不完整，稍后重试");
        }

        snapshot.Items = items;
        snapshot.CreatedAt = DateTimeOffset.Now;
        _index.Replace(snapshot);
        _status.SetScanFinished();

        var adCount = items.Count(i => !i.IsDir && i.IsAd);
        _log.Info($"快照完成: {items.Count} 项 / {dirCount} 个目录 / 广告文件 {adCount} / 深度 {_config.Scan.Depth}");
        return snapshot;
    }

    private int ReuseSubtree(SnapshotFile previous, string path, string root,
        Dictionary<string, FsItem> byPath, List<FsItem> target)
    {
        var prefix = path == "/" ? "/" : path.TrimEnd('/') + "/";
        var count = 0;
        foreach (var old in previous.Items)
        {
            if (!string.Equals(old.Path, path, StringComparison.Ordinal) &&
                !old.Path.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            if (byPath.ContainsKey(old.Path)) continue;

            var copy = new FsItem
            {
                Path = old.Path,
                Parent = old.Parent,
                Name = old.Name,
                RootPath = root,
                IsDir = old.IsDir,
                Size = old.Size,
                Modified = old.Modified,
                Scanned = old.Scanned,
                IsAd = old.IsAd,
                Truncated = old.Truncated
            };
            target.Add(copy);
            byPath[copy.Path] = copy;
            count++;
        }
        return count;
    }

    private static HashSet<string> BuildIncompletePrefixes(SnapshotFile? snapshot)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (snapshot == null) return result;

        foreach (var item in snapshot.Items.Where(i => i.IsDir && !i.Scanned && !i.Truncated))
        {
            var path = item.Path;
            while (!string.IsNullOrEmpty(path))
            {
                if (!result.Add(path)) break;
                path = ParentOf(path);
                if (path == "/") { result.Add(path); break; }
            }
        }
        return result;
    }

    private void SavePartial(SnapshotFile snapshot, List<FsItem> items)
    {
        try
        {
            var partial = new SnapshotFile
            {
                CreatedAt = snapshot.CreatedAt,
                Depth = snapshot.Depth,
                Roots = snapshot.Roots,
                Items = items
            };
            _index.Replace(partial);
            _log.Warn($"已保存扫描断点: {items.Count} 项（未完成，重启后会继续增量扫描）");
        }
        catch (Exception ex)
        {
            _log.Warn("保存扫描断点失败: " + ex.Message);
        }
    }

    public static string ParentOf(string path)
    {
        path = AppConfig.NormalizePath(path);
        if (path == "/") return "/";
        var index = path.LastIndexOf('/');
        return index <= 0 ? "/" : path[..index];
    }

    public static string NameOf(string path)
    {
        path = AppConfig.NormalizePath(path);
        if (path == "/") return "/";
        var index = path.LastIndexOf('/');
        return index < 0 ? path : path[(index + 1)..];
    }
}

internal static class ConfigPathExtensions
{
    public static IEnumerable<string> Roots(this OpenListConfig config)
        => (config.RootPaths ?? new List<string>())
            .Select(AppConfig.NormalizePath)
            .Distinct(StringComparer.Ordinal);
}
