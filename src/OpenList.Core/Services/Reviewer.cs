using OpenList.Core.Api;
using OpenList.Core.Delete;
using OpenList.Core.Index;
using OpenList.Core.Models;
using OpenList.Core.Rules;

namespace OpenList.Core.Services;

public sealed class Reviewer
{
    private readonly AppConfig _config;
    private readonly RuleEngine _rules;
    private readonly IndexStore _index;
    private readonly DeleteQueue _queue;
    private readonly ManualRules _manual;
    private readonly OpenListClient _client;
    private readonly AppLogger _log;
    private readonly StatusService _status;

    private sealed class DirStat
    {
        public bool HasMainVideo;
        public bool HasPhotoSet;
        public bool HasProtectedContent;
        public bool HasAdEvidence;
        public bool AllJunk;
        public bool AllSmall;
        public bool Known;
        public int FileCount;
        public long TotalSize;
    }

    public Reviewer(AppConfig config, RuleEngine rules, IndexStore index, DeleteQueue queue,
        ManualRules manual, OpenListClient client, AppLogger log, StatusService status)
    {
        _config = config;
        _rules = rules;
        _index = index;
        _queue = queue;
        _manual = manual;
        _client = client;
        _log = log;
        _status = status;
    }

    public async Task<int> ReviewAsync(CancellationToken ct)
    {
        var snapshot = _index.Current;
        if (snapshot == null)
        {
            _log.Warn("没有快照，跳过 REVIEW");
            return 0;
        }

        var items = snapshot.Items;
        var byPath = items
            .GroupBy(i => i.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var children = items
            .GroupBy(i => i.Parent, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var rootSet = new HashSet<string>(snapshot.Roots, StringComparer.Ordinal);

        var directMainVideo = new Dictionary<string, bool>(StringComparer.Ordinal);
        var fileVerdicts = new Dictionary<string, FileVerdict>(StringComparer.Ordinal);

        foreach (var dir in items.Where(i => i.IsDir))
        {
            var direct = children.TryGetValue(dir.Path, out var list) ? list : new List<FsItem>();
            var hasMain = _rules.HasMainVideo(direct);
            directMainVideo[dir.Path] = hasMain;

            foreach (var file in direct.Where(f => !f.IsDir))
            {
                fileVerdicts[file.Path] = _rules.EvaluateFile(file, direct, hasMain, dir.Name);
            }
        }

        var stats = new Dictionary<string, DirStat>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);

        DirStat GetStat(string dirPath)
        {
            if (stats.TryGetValue(dirPath, out var cached)) return cached;
            if (!visiting.Add(dirPath))
                return new DirStat { Known = false, AllJunk = false };

            var dir = byPath.TryGetValue(dirPath, out var d) ? d : null;
            var stat = new DirStat { Known = dir?.Scanned == true };
            var direct = children.TryGetValue(dirPath, out var list) ? list : new List<FsItem>();

            foreach (var item in direct)
            {
                if (!item.IsDir)
                {
                    stat.FileCount++;
                    stat.TotalSize += Math.Max(0, item.Size);
                    if (RuleEngine.IsVideo(item.Name) && item.Size >= _rules.MainVideoBytes)
                        stat.HasMainVideo = true;
                    if (RuleEngine.IsScraperFile(item.Name) || RuleEngine.IsAudio(item.Name))
                        stat.HasProtectedContent = true;
                    if (fileVerdicts.TryGetValue(item.Path, out var verdict) && verdict.IsAd)
                        stat.HasAdEvidence = true;
                }
                else
                {
                    var child = GetStat(item.Path);
                    stat.HasMainVideo |= child.HasMainVideo;
                    stat.HasPhotoSet |= child.HasPhotoSet;
                    stat.HasProtectedContent |= child.HasProtectedContent;
                    stat.HasAdEvidence |= child.HasAdEvidence;
                    stat.FileCount += child.FileCount;
                    stat.TotalSize += child.TotalSize;
                    if (!child.Known) stat.Known = false;
                }
            }

            if (_rules.IsPhotoSet(direct)) stat.HasPhotoSet = true;
            if (!stat.Known) stat.AllJunk = false;
            else
            {
                stat.AllJunk = ComputeAllJunk(dir, direct, stat, GetStat, fileVerdicts);
            }

            if (!stat.Known) stat.AllSmall = false;
            else
            {
                stat.AllSmall = ComputeAllSmall(dir, direct, stat, GetStat);
            }

            visiting.Remove(dirPath);
            stats[dirPath] = stat;
            return stat;
        }

        foreach (var dir in items.Where(i => i.IsDir))
            GetStat(dir.Path);

        var candidates = new Dictionary<string, QueueItem>(StringComparer.Ordinal);
        var directPromoDirs = new List<string>();

        foreach (var item in items)
        {
            if (rootSet.Contains(item.Path)) continue;
            if (_manual.IsProtected(item.Path)) continue;
            if (item.IsDir && _manual.ContainsProtected(item.Path)) continue;

            var underRoot = _manual.IsUnderAnyRoot(item.Path, _config.OpenList.RootPaths);

            // 手动标记为广告：目录优先，仍然做一次保护内容检查。
            if (item.IsDir && _manual.IsManualAd(item.Path))
            {
                if (!underRoot)
                {
                    _log.Warn($"手动标记的目录不在根路径内，已忽略: {item.Path}");
                    continue;
                }

                var manualStat = stats[item.Path];
                var manualItem = NewQueueItem(item, "手动标记", "手动标记为广告", manualStat.TotalSize);
                if (manualStat.HasMainVideo || manualStat.HasPhotoSet || manualStat.HasProtectedContent)
                {
                    manualItem.Status = QueueStatus.Skipped;
                    manualItem.Reason = "手动标记为广告，但检测到正片/图集/保护内容，已跳过";
                    _log.Warn($"手动广告目录含保护内容，已跳过: {item.Path}");
                }
                candidates[item.Path] = manualItem;
                continue;
            }

            if (!item.IsDir)
            {
                if (_manual.IsManualAd(item.Path) && underRoot)
                {
                    candidates[item.Path] = NewQueueItem(item, "手动标记", "手动标记为广告文件", item.Size);
                    continue;
                }
                if (fileVerdicts.TryGetValue(item.Path, out var verdict) && verdict.IsAd)
                    candidates[item.Path] = NewQueueItem(item, verdict.FileType, verdict.Reason, item.Size);
                continue;
            }

            var stat = stats[item.Path];
            var direct = children.TryGetValue(item.Path, out var list) ? list : new List<FsItem>();

            // 小文件目录：整棵子树所有文件都小于阈值，直接整夹删除（不看广告特征）。
            if (_config.Safety.DeleteAllSmallFolders &&
                stat.AllSmall &&
                stat.FileCount >= _config.Safety.AllSmallFolderMinFiles)
            {
                candidates[item.Path] = NewQueueItem(item, "小文件目录",
                    $"整棵子树 {stat.FileCount} 个文件，全部小于 {_config.Safety.AllSmallFolderMaxMb}MB",
                    stat.TotalSize);
                continue;
            }

            if (_rules.IsProtectedDirName(item.Name)) continue;

            if (stat.HasMainVideo || stat.HasPhotoSet || stat.HasProtectedContent) continue;

            if (_rules.IsPromoFolder(item.Name, stat.HasMainVideo))
            {
                var q = NewQueueItem(item, "推广子目录", "目录名命中推广/广告特征", stat.TotalSize);
                if (!item.Scanned || direct.Count == 0)
                    q.Status = QueueStatus.PendingReview;
                candidates[item.Path] = q;
                if (q.Status == QueueStatus.PendingReview) directPromoDirs.Add(item.Path);
                continue;
            }

            if (_config.Safety.CleanScatterFolders &&
                stat.AllJunk &&
                stat.FileCount >= _config.Safety.ScatterMinFileCount)
            {
                candidates[item.Path] = NewQueueItem(item, "碎文件目录",
                    $"整棵子树 {stat.FileCount} 个广告碎文件，无正片/图集", stat.TotalSize);
                continue;
            }

            if (_rules.IsFakeShellFolder(item.Name, direct, stat.HasMainVideo))
            {
                candidates[item.Path] = NewQueueItem(item, "假套壳目录",
                    $"小视频 {direct.Count(f => RuleEngine.IsVideo(f.Name))} 个且含广告特征", stat.TotalSize);
                continue;
            }

            if (item.Scanned && direct.Count == 0 && !item.Truncated)
            {
                candidates[item.Path] = NewQueueItem(item, "空目录", "快照确认目录为空", 0);
            }
        }

        // 父目录整夹删除优先；子项在父目录被选中时自动跳过。
        var selectedDirs = new HashSet<string>(StringComparer.Ordinal);
        var finalItems = new List<QueueItem>();

        foreach (var pair in candidates.OrderBy(p => DepthOf(p.Key)).ThenBy(p => p.Key, StringComparer.Ordinal))
        {
            var path = pair.Key;
            if (HasSelectedAncestor(path, selectedDirs)) continue;

            var item = pair.Value;
            if (path != "/" && !_config.OpenList.RootPaths.Contains(path, StringComparer.Ordinal))
                finalItems.Add(item);

            if (item.IsDir && item.Status == QueueStatus.Pending) selectedDirs.Add(path);
        }

        // 快照里没有内容记录的推广目录：在线确认一次，避免整夹误删。
        foreach (var path in directPromoDirs)
        {
            var item = finalItems.FirstOrDefault(i => i.Path == path);
            if (item == null) continue;

            try
            {
                var confirmed = await ConfirmPromoDirectoryAsync(path, ct).ConfigureAwait(false);
                if (confirmed)
                {
                    item.Status = QueueStatus.Pending;
                    item.Reason += "；已在线确认目录内无正片";
                    _log.Info($"推广目录在线确认通过: {path}");
                }
                else
                {
                    item.Status = QueueStatus.Skipped;
                    item.Reason += "；在线确认发现内容，已跳过";
                    _log.Warn($"推广目录在线确认失败，跳过: {path}");
                }
            }
            catch (RiskControlException)
            {
                throw;
            }
            catch (Exception ex)
            {
                item.Status = QueueStatus.Skipped;
                item.Reason += "；在线确认失败: " + ex.Message;
                _log.Warn($"推广目录在线确认异常，跳过: {path} | {ex.Message}");
            }
        }

        _queue.ReplacePending(finalItems);
        var counts = finalItems
            .Where(i => i.Status == QueueStatus.Pending)
            .GroupBy(i => i.FileType)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key} {g.Count()}");
        var summary = string.Join(" / ", counts);
        if (finalItems.Any(i => i.Status == QueueStatus.Skipped)) summary += " / 待复核跳过 " +
            finalItems.Count(i => i.Status == QueueStatus.Skipped);
        _status.SetReviewSummary(summary);
        _log.Info($"REVIEW 完成: 待删除 {finalItems.Count(i => i.Status == QueueStatus.Pending)} 项" +
                  (string.IsNullOrEmpty(summary) ? "" : $"（{summary}）"));

        return finalItems.Count(i => i.Status == QueueStatus.Pending);
    }

    private bool ComputeAllJunk(FsItem? dir, List<FsItem> direct, DirStat stat,
        Func<string, DirStat> getStat, IReadOnlyDictionary<string, FileVerdict> fileVerdicts)
    {
        if (dir == null) return false;
        if (!dir.Scanned) return false;
        if (_rules.IsProtectedDirName(dir.Name)) return false;
        if (stat.HasMainVideo || stat.HasPhotoSet || stat.HasProtectedContent) return false;
        if (direct.Count == 0) return false;

        var aggressive = _config.Safety.ScatterAggressive;
        var maxSize = _config.Safety.ScatterMaxFileSizeMb * 1024L * 1024L;
        var allSmall = true;

        foreach (var item in direct)
        {
            if (item.IsDir)
            {
                var childStat = getStat(item.Path);
                if (!childStat.AllJunk) return false;
                continue;
            }

            if (!fileVerdicts.TryGetValue(item.Path, out var verdict) || !verdict.IsAd)
            {
                if (!aggressive) return false;
                if (item.Size > maxSize) return false;
            }
            if (item.Size > maxSize) allSmall = false;
        }

        if (aggressive)
        {
            if (!allSmall) return false;
            if (!stat.HasAdEvidence) return false;
        }

        return true;
    }

    /// <summary>
    /// 整棵子树里每个文件都小于阈值时返回 true。
    /// 只按体积判断，不看广告特征；内容未知（未扫描/超深度）的目录一律不通过。
    /// </summary>
    private bool ComputeAllSmall(FsItem? dir, List<FsItem> direct, DirStat stat,
        Func<string, DirStat> getStat)
    {
        if (dir == null) return false;
        if (!dir.Scanned || dir.Truncated) return false;
        if (stat.FileCount < _config.Safety.AllSmallFolderMinFiles) return false;

        var maxBytes = _config.Safety.AllSmallFolderMaxMb * 1024L * 1024L;
        foreach (var item in direct)
        {
            if (item.IsDir)
            {
                var child = getStat(item.Path);
                if (!child.Known || !child.AllSmall) return false;
            }
            else if (item.Size >= maxBytes)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<bool> ConfirmPromoDirectoryAsync(string path, CancellationToken ct)
    {
        var children = await _client.ListDirectoryAsync(path, ct).ConfigureAwait(false);
        if (_rules.HasMainVideo(children)) return false;
        if (_rules.HasProtectedContent(children)) return false;
        if (_rules.IsPhotoSet(children)) return false;
        if (children.Any(c => c.IsDir)) return false;

        var videos = children.Count(c => !c.IsDir && RuleEngine.IsVideo(c.Name));
        if (videos > _config.Safety.FakeShellMaxSmallVideos) return false;
        return true;
    }

    private QueueItem NewQueueItem(FsItem item, string fileType, string reason, long size)
    {
        return new QueueItem
        {
            Path = item.Path,
            Parent = item.Parent,
            Name = item.Name,
            IsDir = item.IsDir,
            Size = size,
            FileType = fileType,
            Reason = reason,
            Status = QueueStatus.Pending,
            NextAt = DateTimeOffset.Now
        };
    }

    private static bool HasSelectedAncestor(string path, HashSet<string> selectedDirs)
    {
        var current = path;
        while (true)
        {
            var parent = Scanner.ParentOf(current);
            if (parent == current) return false;
            if (selectedDirs.Contains(parent)) return true;
            current = parent;
        }
    }

    private static int DepthOf(string path) => path.Count(c => c == '/');
}
