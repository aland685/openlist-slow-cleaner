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

    public List<FsItem> ChildrenOf(string dir)
    {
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
