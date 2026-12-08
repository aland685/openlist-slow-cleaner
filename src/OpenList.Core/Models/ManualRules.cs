namespace OpenList.Core.Models;

/// <summary>
/// 用户手动判定的名单，持久化在 data/manual.json。
/// 保护优先：同一路径同时出现在两个名单时按保护处理。
/// </summary>
public sealed class ManualRules
{
    public List<string> AdFolders { get; set; } = new();
    public List<string> ProtectedFolders { get; set; } = new();
    public List<string> RenameIgnoredPaths { get; set; } = new();

    public void Normalize()
    {
        AdFolders = Clean(AdFolders);
        ProtectedFolders = Clean(ProtectedFolders);
        RenameIgnoredPaths = Clean(RenameIgnoredPaths);
        AdFolders = AdFolders
            .Where(p => !ProtectedFolders.Contains(p, StringComparer.Ordinal))
            .ToList();
    }

    private static List<string> Clean(List<string>? list) => (list ?? new List<string>())
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(AppConfig.NormalizePath)
        .Distinct(StringComparer.Ordinal)
        .ToList();

    /// <summary>path 本身或位于某个保护目录之内。</summary>
    public bool IsProtected(string path) =>
        ProtectedFolders.Any(p => IsSameOrUnder(path, p));

    /// <summary>dirPath 是某个保护目录的父级，整夹删除会连带删掉保护内容。</summary>
    public bool ContainsProtected(string dirPath) =>
        ProtectedFolders.Any(p =>
            !string.Equals(p, dirPath, StringComparison.Ordinal) && IsSameOrUnder(p, dirPath));

    public bool IsManualAd(string path) =>
        AdFolders.Any(p => string.Equals(p, path, StringComparison.Ordinal));

    public bool IsRenameIgnored(string path)
    {
        var list = RenameIgnoredPaths;
        return list.Any(p => string.Equals(p, path, StringComparison.Ordinal));
    }

    public bool IsUnderAnyRoot(string path, IEnumerable<string> roots) =>
        roots.Any(r => IsSameOrUnder(path, r));

    public static bool IsSameOrUnder(string path, string ancestor)
    {
        if (string.Equals(path, ancestor, StringComparison.Ordinal)) return true;
        var prefix = ancestor == "/" ? "/" : ancestor.TrimEnd('/') + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal);
    }
}
