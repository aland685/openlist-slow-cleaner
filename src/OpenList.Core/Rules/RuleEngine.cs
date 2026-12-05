using System.Text.RegularExpressions;
using OpenList.Core.Models;

namespace OpenList.Core.Rules;

public sealed record FileVerdict(bool IsAd, string FileType, string Reason);

public sealed class RuleEngine
{
    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".ts", ".flv", ".rmvb", ".wmv", ".mov", ".m2ts", ".iso", ".m4v", ".mpg", ".mpeg"
    };

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tbn", ".avif"
    };

    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".ape", ".wma", ".opus", ".dts", ".ac3"
    };

    private static readonly HashSet<string> SubtitleExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup"
    };

    private static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz"
    };

    private static readonly HashSet<string> ScraperImageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "poster", "fanart", "banner", "logo", "clearlogo", "clearart", "thumb", "disc",
        "discart", "cdart", "folder", "backdrop", "keyart", "landscape", "character",
        "cover", "art", "poster1", "poster2", "fanart1", "fanart2", "backdrop1"
    };

    private static readonly string[] DefaultKeywords =
    {
        "直播", "菠菜", "棋牌", "最新地址", "收藏不迷路", "广告位", "官方推薦代理", "官方推荐代理",
        "DDHDTV", "BTHDTV", "BPHDTV", "PTHDTV", "489155.com", "98T.la", "WoXav", "BBQDDQ", "dygang",
        "新葡京", "澳门", "首存", "反水", "防封", "永久域名", "成人游戏", "在线影城", "高清剧集网",
        "下载请访问", "官网", "发布页", "dy2018", "电影天堂", "约妹", "约炮", "白虎", "平台推荐",
        "精彩推荐", "精品推荐", "st站", "SEX169", "169bbs", "4096bbs", "XP1024", "SIS001",
        "草榴", "色花堂", "98堂", "桃花族", "成人动漫", "电影18+", "3D成人", "综合交流", "福利群",
        "吃瓜群", "电报群", "TG群", "telegram", "黄色", "同城约", "备用地址", "回家地址", "邀请码",
        "送邀请码", "投稿", "求码", "代购", "猛药", "悍马糖", "果冻", "客服微信", "延时", "助勃",
        "T66Y.COM@", "91制片厂", "海角", "母狗园", "男娘日记", "禁片天堂", "萝幼社", "暗黑抖阴",
        "禁果", "黄果", "重口社", "福利导航", "宣傳文檔", "宣传文档"
    };

    private static readonly string[] DefaultAdExtensions =
    {
        ".apk", ".exe", ".msi", ".chm", ".zip", ".rar", ".7z", ".url", ".html", ".htm", ".mhtml",
        ".lnk", ".torrent", ".txt", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".mp4", ".mkv"
    };

    private static readonly Regex AdDomainRegex = new(
        @"(?i)(www\.[a-z0-9\-]+\.(com|net|org|cc|me|tv|la|cn|xyz|top|pw)|t66y\.com|169bbs|4096bbs|sex169|xp1024|sis001|dygang|98t\.la|489155\.com|woxav|bbqddq)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 裸域名广告识别（不带 www 也匹配）。只用于非视频文件，避免误伤正常影片名。
    /// </summary>
    private static readonly Regex BareAdDomainRegex = new(
        @"(?i)(?<![a-z0-9\-])(?:[a-z0-9][a-z0-9\-]{1,62}\.)+(?:com|net|org|cc|vip|la|xyz|top|pw|icu|shop|site|club|online|live|fun|space|website|store|app|link|ink|wang)(?![a-z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PromoBrandRegex = new(
        @"(｜.+｜|^__|宣傳文檔|宣传文档|91制片|海角|母狗园|男娘日记|禁片天堂|萝幼社|暗黑抖阴|禁果|黄果|重口社|福利导航|福利站|吃瓜|电报群|TG群)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SeriesFolderRegex = new(
        @"^(Season\s*\d+|S\d+|Specials|Featurettes|Behind The Scenes|Trailers|Shorts|CD\d+|Disc\d+|BDMV|CERTIFICATE|Subs|Subtitles|Extras?)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TrailerRegex = new(
        @"(^|[\.\-_ \[])(trailer|teaser|featurette|behind[\s\.\-_]*the[\s\.\-_]*scenes|sample|samples|extras?|deleted[\s\.\-_]*scenes|bonus|花絮|预告|片花|特辑)([\.\-_ \]]|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly AppConfig _config;
    private readonly string _dataDir;
    private HashSet<string> _keywords;
    private HashSet<string> _adExtensions;
    private HashSet<string> _protectedExtensions;
    private readonly AppLogger _log;

    private SafetyConfig Safety => _config.Safety;

    public long MainVideoBytes => Safety.MainVideoMinMb * 1024L * 1024L;
    public long MaxPromoBytes => Safety.MaxPromoVideoSizeMb * 1024L * 1024L;
    public long SingleImageProtectBytes => Safety.SingleImageProtectMb * 1024L * 1024L;
    public long PhotoSetTotalBytes => Safety.PhotoSetMinTotalMb * 1024L * 1024L;
    public long ArchiveMaxBytes => Safety.ArchiveMaxFileSizeMb * 1024L * 1024L;

    public RuleEngine(AppConfig config, string dataDir, AppLogger log)
    {
        _config = config;
        _dataDir = dataDir;
        _log = log;
        _keywords = LoadKeywords(dataDir, config.Safety.KeywordsFile, log);
        (_adExtensions, _protectedExtensions) = LoadExtensions(dataDir, config.Safety.ExtensionsFile, log);
    }

    /// <summary>重新读取关键词/扩展名文件。配置或词库变更后调用，不需要重启。</summary>
    public void Reload()
    {
        _keywords = LoadKeywords(_dataDir, _config.Safety.KeywordsFile, _log);
        (_adExtensions, _protectedExtensions) = LoadExtensions(_dataDir, _config.Safety.ExtensionsFile, _log);
        _log.Info($"规则已重载: 关键词 {_keywords.Count} 条, 待清理扩展名 {_adExtensions.Count} 个, 保护扩展名 {_protectedExtensions.Count} 个");
    }

    public IReadOnlyCollection<string> Keywords => _keywords;
    public IReadOnlyCollection<string> AdExtensions => _adExtensions;
    public IReadOnlyCollection<string> ProtectedExtensions => _protectedExtensions;

    public static bool IsVideo(string name) => VideoExts.Contains(Path.GetExtension(name));
    public static bool IsImage(string name) => ImageExts.Contains(Path.GetExtension(name));
    public static bool IsAudio(string name) => AudioExts.Contains(Path.GetExtension(name));

    public bool IsProtectedDirName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        var trimmed = name.Trim();
        if (Safety.ProtectDirNames.Any(p => string.Equals(p, trimmed, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (SeriesFolderRegex.IsMatch(trimmed)) return true;
        return false;
    }

    public static bool IsScraperFile(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var ext = Path.GetExtension(name).ToLowerInvariant();
        var baseName = Path.GetFileNameWithoutExtension(name).ToLowerInvariant();

        if (ext == ".nfo" || SubtitleExts.Contains(ext)) return true;

        if (ImageExts.Contains(ext))
        {
            if (ScraperImageNames.Contains(baseName)) return true;
            if (Regex.IsMatch(baseName,
                    @"^season\s*(\d+|specials)([\-_](poster|fanart|banner|thumb|landscape|backdrop))?$",
                    RegexOptions.IgnoreCase)) return true;
            if (Regex.IsMatch(baseName,
                    @"([\-_](thumb|poster|fanart|backdrop|banner|clearart|clearlogo|logo|landscape|keyart))$",
                    RegexOptions.IgnoreCase)) return true;
            if (Regex.IsMatch(baseName, @"(^|[\.\-_ \[])(s\d{1,2}e\d{1,4})([\.\-_ \]]|$)",
                    RegexOptions.IgnoreCase)) return true;
        }

        return false;
    }

    public static bool IsTrailerOrExtraFile(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return TrailerRegex.IsMatch(Path.GetFileNameWithoutExtension(name));
    }

    public bool IsAdName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (AdDomainRegex.IsMatch(name)) return true;

        foreach (var keyword in _keywords)
        {
            if (KeywordMatches(name, keyword)) return true;
        }
        return false;
    }

    /// <summary>裸域名识别，仅用于非视频文件和目录名。</summary>
    public bool IsBareAdDomain(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return BareAdDomainRegex.IsMatch(name);
    }

    private static bool KeywordMatches(string text, string keyword)
    {
        if (string.IsNullOrEmpty(keyword)) return false;
        if (keyword == "1024")
        {
            // 避免把 1024P / 1024x768 之类的画质标记误判成广告站点。
            return Regex.IsMatch(text, @"(?<![0-9A-Za-z])1024(?![0-9A-Za-zPpIi])");
        }

        // 纯英文短词做边界匹配，中文短词仍按子串匹配。
        if (keyword.Length <= 3 && keyword.All(c => c < 128))
        {
            return Regex.IsMatch(text, $@"(?<![0-9A-Za-z]){Regex.Escape(keyword)}(?![0-9A-Za-z])",
                RegexOptions.IgnoreCase);
        }
        return text.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsPhotoSet(IReadOnlyList<FsItem> files)
    {
        if (!Safety.ProtectPhotoSets || files == null) return false;
        var count = 0;
        long total = 0;
        foreach (var f in files)
        {
            if (f == null || f.IsDir || !IsImage(f.Name) || IsScraperFile(f.Name)) continue;
            count++;
            total += Math.Max(0, f.Size);
        }
        return count >= Safety.PhotoSetMinCount && total >= PhotoSetTotalBytes;
    }

    public bool IsContentImage(FsItem file, IReadOnlyList<FsItem> siblings, string? contextName)
    {
        if (file.IsDir || !IsImage(file.Name)) return false;
        if (IsScraperFile(file.Name)) return true;
        if (file.Size >= SingleImageProtectBytes) return true;
        if (IsPhotoSet(siblings)) return true;

        if (!string.IsNullOrWhiteSpace(contextName))
        {
            var stem = Path.GetFileNameWithoutExtension(file.Name);
            stem = Regex.Replace(stem, @"[\s\.\-_]*\(\d+\)\s*$", "");
            stem = stem.Trim(' ', '.', '-', '_');
            if (stem.Length >= 2 && contextName.Contains(stem, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public bool HasMainVideo(IEnumerable<FsItem> items)
    {
        return items.Any(i => !i.IsDir && IsVideo(i.Name) && i.Size >= MainVideoBytes);
    }

    public bool HasAnyVideo(IEnumerable<FsItem> items)
    {
        return items.Any(i => !i.IsDir && IsVideo(i.Name) && i.Size > 0);
    }

    public bool HasProtectedContent(IEnumerable<FsItem> items)
    {
        foreach (var item in items)
        {
            if (item.IsDir) continue;
            if (IsScraperFile(item.Name) || IsAudio(item.Name)) return true;
        }
        return false;
    }

    public FileVerdict EvaluateFile(FsItem file, IReadOnlyList<FsItem> siblings,
        bool parentHasMainVideo, string parentName)
    {
        if (file.IsDir) return new FileVerdict(false, "", "");

        var name = file.Name;
        var ext = Path.GetExtension(name).ToLowerInvariant();
        var adNamed = IsAdName(name);

        if (_protectedExtensions.Contains(ext))
            return new FileVerdict(false, "", "");

        if (IsScraperFile(name) || IsAudio(name))
            return new FileVerdict(false, "", "");

        if (IsVideo(name))
        {
            if (file.Size >= MainVideoBytes)
                return new FileVerdict(false, "", "");
            if (file.Size > MaxPromoBytes)
                return new FileVerdict(false, "", "");
            if (adNamed)
                return new FileVerdict(true, "宣传视频", $"视频文件名命中广告词: {name}");
            if (parentHasMainVideo && _adExtensions.Contains(ext))
                return new FileVerdict(true, "宣传视频", "主视频旁的宣传短视频");
            return new FileVerdict(false, "", "");
        }

        if (IsImage(name))
        {
            if (IsContentImage(file, siblings, parentName))
                return new FileVerdict(false, "", "");
            if (adNamed || IsBareAdDomain(name))
                return new FileVerdict(true, "广告图片", $"图片文件名命中广告词/域名: {name}");
            if (parentHasMainVideo && file.Size <= SingleImageProtectBytes)
                return new FileVerdict(true, "广告图片", "主视频旁的小体积推广图");
            return new FileVerdict(false, "", "");
        }

        if (!_adExtensions.Contains(ext))
            return new FileVerdict(false, "", "");

        if (adNamed || IsBareAdDomain(name))
            return new FileVerdict(true, "广告文件", $"文件名命中广告规则: {name}");

        if (ArchiveExts.Contains(ext) && ArchiveMaxBytes > 0 && file.Size > ArchiveMaxBytes)
            return new FileVerdict(false, "", "");

        // 扩展名本身就属于广告/推广载体（apk/exe/压缩包/网页快捷方式等）。
        return new FileVerdict(true, "广告文件", $"命中待清理扩展名: {ext}");
    }

    public bool IsPromoFolder(string folderName, bool subtreeHasMainVideo)
    {
        if (IsProtectedDirName(folderName)) return false;
        if (subtreeHasMainVideo) return false;
        if (PromoBrandRegex.IsMatch(folderName)) return true;
        if (folderName.StartsWith("｜", StringComparison.Ordinal) &&
            folderName.EndsWith("｜", StringComparison.Ordinal)) return true;
        if (Regex.IsMatch(folderName, @"^\d+\s*[、\[\(].*(3D|成人|电影|综合|平台|女神|体验|动漫|交友|论坛|推荐|福利).*?[\]\)]",
                RegexOptions.IgnoreCase)) return true;
        return IsAdName(folderName) || IsBareAdDomain(folderName);
    }

    public bool IsFakeShellFolder(string folderName, IReadOnlyList<FsItem> directItems,
        bool subtreeHasMainVideo)
    {
        if (IsProtectedDirName(folderName)) return false;
        if (subtreeHasMainVideo) return false;
        if (HasProtectedContent(directItems)) return false;

        var files = directItems.Where(i => !i.IsDir).ToList();
        if (files.Count == 0) return false;

        var smallVideos = files.Count(f => IsVideo(f.Name) && f.Size <= MaxPromoBytes);
        if (smallVideos > Safety.FakeShellMaxSmallVideos) return false;

        var imageCount = files.Count(f => IsImage(f.Name) && !IsScraperFile(f.Name));
        if (imageCount > 3) return false;

        var adEvidence = IsAdName(folderName) || IsBareAdDomain(folderName) ||
                         files.Any(f => IsAdName(f.Name) || IsBareAdDomain(f.Name) ||
                                        _adExtensions.Contains(Path.GetExtension(f.Name)));
        return adEvidence;
    }

    private static HashSet<string> LoadKeywords(string dataDir, string? configuredFile, AppLogger log)
    {
        var result = new HashSet<string>(DefaultKeywords, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(configuredFile))
        {
            var path = Path.IsPathRooted(configuredFile) ? configuredFile : Path.Combine(dataDir, configuredFile);
            if (File.Exists(path))
            {
                var count = 0;
                foreach (var raw in File.ReadAllLines(path))
                {
                    var line = raw.Trim().TrimStart('\uFEFF');
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    result.Add(line);
                    count++;
                }
                log.Info($"已加载广告关键词 {count} 条: {path}");
            }
            else
            {
                log.Warn($"关键词文件不存在，使用内置词库: {path}");
            }
        }
        return result;
    }

    private static (HashSet<string> Delete, HashSet<string> Protect) LoadExtensions(
        string dataDir, string? configuredFile, AppLogger log)
    {
        var delete = new HashSet<string>(DefaultAdExtensions, StringComparer.OrdinalIgnoreCase);
        var protect = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(configuredFile))
            return (delete, protect);

        var path = Path.IsPathRooted(configuredFile) ? configuredFile : Path.Combine(dataDir, configuredFile);
        if (!File.Exists(path))
        {
            log.Warn($"扩展名文件不存在，使用内置规则: {path}");
            return (delete, protect);
        }

        var loadedDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loadedProtect = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var parts = line.Split('|');
            var ext = parts[0].Trim().ToLowerInvariant();
            if (!ext.StartsWith('.')) ext = "." + ext;

            var flag = 1;
            if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), out var parsed))
                flag = parsed;

            if (flag == 1) loadedDelete.Add(ext);
            else if (flag == 2) loadedProtect.Add(ext);
        }

        if (loadedDelete.Count > 0 || loadedProtect.Count > 0)
        {
            delete = loadedDelete;
            protect = loadedProtect;
            protect.ExceptWith(delete); // 同一扩展名以“删除”优先
            log.Info($"已加载扩展名规则: 删除 {delete.Count} 个, 保护 {protect.Count} 个: {path}");
        }

        return (delete, protect);
    }
}
