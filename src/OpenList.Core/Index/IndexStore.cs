using OpenList.Core.Api;
using OpenList.Core.Models;

namespace OpenList.Core.Index;

public sealed class IndexStore
{
    private readonly object _sync = new();
    private readonly string _path;
    private readonly AppLogger _log;
    private SnapshotFile? _snapshot;

    public IndexStore(string path, AppLogger log)
    {
        _path = path;
        _log = log;
        _snapshot = JsonFile.Load<SnapshotFile>(path);
        if (_snapshot != null && _snapshot.Items == null) _snapshot.Items = new List<FsItem>();
    }

    public bool HasSnapshot => Current != null;

    public SnapshotFile? Current
    {
        get { lock (_sync) return _snapshot; }
    }

    public IReadOnlyList<FsItem> Items
    {
        get { lock (_sync) return (_snapshot?.Items ?? new List<FsItem>()).ToArray(); }
    }

    public DateTimeOffset? CreatedAt
    {
        get { lock (_sync) return _snapshot?.CreatedAt; }
    }

    public int Count
    {
        get { lock (_sync) return _snapshot?.Items.Count ?? 0; }
    }

    public void Replace(SnapshotFile snapshot)
    {
        lock (_sync)
        {
            _snapshot = snapshot;
            JsonFile.Save(_path, snapshot);
        }
        _log.Info($"索引已保存: {snapshot.Items.Count} 项 -> {_path}");
    }

    public void EvictSubtree(string path)
    {
        lock (_sync)
        {
            if (_snapshot == null) return;
            var prefix = path == "/" ? "/" : path.TrimEnd('/') + "/";
            var removed = _snapshot.Items.RemoveAll(i =>
                string.Equals(i.Path, path, StringComparison.Ordinal) ||
                i.Path.StartsWith(prefix, StringComparison.Ordinal));
            if (removed > 0)
            {
                JsonFile.Save(_path, _snapshot);
                _log.Info($"索引驱逐 {removed} 项: {path}");
            }
        }
    }

    /// <summary>批量驱逐文件/目录（目录会连带整个子树），只落盘一次。</summary>
    public void EvictMany(IEnumerable<string> paths)
    {
        lock (_sync)
        {
            if (_snapshot == null) return;
            var exact = new HashSet<string>(
                paths.Where(p => !string.IsNullOrWhiteSpace(p)),
                StringComparer.Ordinal);
            if (exact.Count == 0) return;

            var prefixes = exact
                .Select(p => p == "/" ? "/" : p.TrimEnd('/') + "/")
                .ToList();

            var removed = _snapshot.Items.RemoveAll(i =>
                exact.Contains(i.Path) ||
                prefixes.Any(p => i.Path.StartsWith(p, StringComparison.Ordinal)));

            if (removed > 0)
            {
                JsonFile.Save(_path, _snapshot);
                _log.Info($"索引驱逐 {removed} 项: {exact.Count} 个路径");
            }
        }
    }

    /// <summary>批量更新改名后的索引路径，只落盘一次。</summary>
    public int ApplyRenames(IReadOnlyDictionary<string, string> renames)
    {
        lock (_sync)
        {
            if (_snapshot == null || renames.Count == 0) return 0;
            var changed = 0;
            foreach (var item in _snapshot.Items)
            {
                if (!renames.TryGetValue(item.Path, out var newName)) continue;
                item.Name = newName;
                item.Path = OpenListClient.Combine(item.Parent, newName);
                changed++;
            }
            if (changed > 0)
            {
                JsonFile.Save(_path, _snapshot);
                _log.Info($"索引已更新改名 {changed} 项");
            }
            return changed;
        }
    }

    public List<FsItem> ChildrenOf(string dir)    {
        lock (_sync)
        {
            if (_snapshot == null) return new List<FsItem>();
            return _snapshot.Items
                .Where(i => string.Equals(i.Parent, dir, StringComparison.Ordinal))
                .ToList();
        }
    }

    public FsItem? Find(string path)
    {
        lock (_sync)
        {
            return _snapshot?.Items.FirstOrDefault(i =>
                string.Equals(i.Path, path, StringComparison.Ordinal));
        }
    }
}
