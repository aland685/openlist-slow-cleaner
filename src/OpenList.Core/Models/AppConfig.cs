using System.Text.Json.Serialization;

namespace OpenList.Core.Models;

public sealed class AppConfig
{
    [JsonPropertyName("openlist")]
    public OpenListConfig OpenList { get; set; } = new();
    public ScanConfig Scan { get; set; } = new();
    public DeleteConfig Delete { get; set; } = new();
    public SafetyConfig Safety { get; set; } = new();

    public static AppConfig CreateDefault() => new()
    {
        OpenList = new OpenListConfig
        {
            Url = "http://127.0.0.1:5244",
            Username = "admin",
            Password = "",
            RootPaths = new List<string> { "/115网盘/国产" }
        },
        Scan = new ScanConfig
        {
            Depth = 3,
            DelayMs = 1000,
            Incremental = true,
            ScanIntervalHours = 24
        },
        Delete = new DeleteConfig
        {
            Enabled = false,
            BatchSize = 5,
            PauseSeconds = 15,
            JitterSeconds = 5,
            MaxItemsPerRun = 30,
            MaxItemsPerHour = 60,
            MaxItemsPerDay = 200,
            ActiveHours = new List<string> { "02:00-06:00" },
            MaxRequestsPerHour = 80
        },
        Safety = new SafetyConfig()
    };

    /// <summary>深拷贝。用于保存前校验或试连接，避免污染正在运行的配置。</summary>
    public AppConfig Clone() => new()
    {
        OpenList = new OpenListConfig
        {
            Url = OpenList.Url,
            Username = OpenList.Username,
            Password = OpenList.Password,
            RootPaths = OpenList.RootPaths?.ToList() ?? new List<string>(),
            RequestTimeoutSeconds = OpenList.RequestTimeoutSeconds,
            MinRequestIntervalMs = OpenList.MinRequestIntervalMs
        },
        Scan = new ScanConfig
        {
            Depth = Scan.Depth,
            DelayMs = Scan.DelayMs,
            Incremental = Scan.Incremental,
            ScanIntervalHours = Scan.ScanIntervalHours
        },
        Delete = new DeleteConfig
        {
            Enabled = Delete.Enabled,
            BatchSize = Delete.BatchSize,
            PauseSeconds = Delete.PauseSeconds,
            JitterSeconds = Delete.JitterSeconds,
            MaxItemsPerRun = Delete.MaxItemsPerRun,
            MaxItemsPerHour = Delete.MaxItemsPerHour,
            MaxItemsPerDay = Delete.MaxItemsPerDay,
            ActiveHours = Delete.ActiveHours?.ToList() ?? new List<string>(),
            MaxRequestsPerHour = Delete.MaxRequestsPerHour,
            MaxAttempts = Delete.MaxAttempts
        },
        Safety = new SafetyConfig
        {
            RequireSnapshotBeforeDelete = Safety.RequireSnapshotBeforeDelete,
            ProtectPhotoSets = Safety.ProtectPhotoSets,
            FakeShellMaxSmallVideos = Safety.FakeShellMaxSmallVideos,
            ProtectDirNames = Safety.ProtectDirNames?.ToList() ?? new List<string>(),
            MainVideoMinMb = Safety.MainVideoMinMb,
            MaxPromoVideoSizeMb = Safety.MaxPromoVideoSizeMb,
            PhotoSetMinCount = Safety.PhotoSetMinCount,
            PhotoSetMinTotalMb = Safety.PhotoSetMinTotalMb,
            SingleImageProtectMb = Safety.SingleImageProtectMb,
            CleanScatterFolders = Safety.CleanScatterFolders,
            ScatterMinFileCount = Safety.ScatterMinFileCount,
            ScatterMaxFileSizeMb = Safety.ScatterMaxFileSizeMb,
            ScatterAggressive = Safety.ScatterAggressive,
            ScatterProtectSequentialImages = Safety.ScatterProtectSequentialImages,
            DeleteAllSmallFolders = Safety.DeleteAllSmallFolders,
            AllSmallFolderMaxMb = Safety.AllSmallFolderMaxMb,
            AllSmallFolderMinFiles = Safety.AllSmallFolderMinFiles,
            ArchiveMaxFileSizeMb = Safety.ArchiveMaxFileSizeMb,
            RenameLargeFiles = Safety.RenameLargeFiles,
            RenameMinSizeMb = Safety.RenameMinSizeMb,
            RenameRemoveBracketCodes = Safety.RenameRemoveBracketCodes,
            RenameUseBuiltinRules = Safety.RenameUseBuiltinRules,
            RenameCustomRules = Safety.RenameCustomRules?.ToList() ?? new List<string>(),
            KeywordsFile = Safety.KeywordsFile,
            ExtensionsFile = Safety.ExtensionsFile,
            SnapshotMinAgeMinutes = Safety.SnapshotMinAgeMinutes
        }
    };

    /// <summary>
    /// 把另一份配置逐字段复制进当前实例。必须是原地更新：
    /// RuleEngine 等组件持有的是子对象引用，整体替换会让热更新失效。
    /// </summary>
    public void CopyFrom(AppConfig other)
    {
        OpenList.Url = other.OpenList.Url;
        OpenList.Username = other.OpenList.Username;
        OpenList.Password = other.OpenList.Password;
        OpenList.RootPaths = other.OpenList.RootPaths?.ToList() ?? new List<string>();
        OpenList.RequestTimeoutSeconds = other.OpenList.RequestTimeoutSeconds;
        OpenList.MinRequestIntervalMs = other.OpenList.MinRequestIntervalMs;

        Scan.Depth = other.Scan.Depth;
        Scan.DelayMs = other.Scan.DelayMs;
        Scan.Incremental = other.Scan.Incremental;
        Scan.ScanIntervalHours = other.Scan.ScanIntervalHours;

        Delete.Enabled = other.Delete.Enabled;
        Delete.BatchSize = other.Delete.BatchSize;
        Delete.PauseSeconds = other.Delete.PauseSeconds;
        Delete.JitterSeconds = other.Delete.JitterSeconds;
        Delete.MaxItemsPerRun = other.Delete.MaxItemsPerRun;
        Delete.MaxItemsPerHour = other.Delete.MaxItemsPerHour;
        Delete.MaxItemsPerDay = other.Delete.MaxItemsPerDay;
        Delete.ActiveHours = other.Delete.ActiveHours?.ToList() ?? new List<string>();
        Delete.MaxRequestsPerHour = other.Delete.MaxRequestsPerHour;
        Delete.MaxAttempts = other.Delete.MaxAttempts;

        Safety.RequireSnapshotBeforeDelete = other.Safety.RequireSnapshotBeforeDelete;
        Safety.ProtectPhotoSets = other.Safety.ProtectPhotoSets;
        Safety.FakeShellMaxSmallVideos = other.Safety.FakeShellMaxSmallVideos;
        Safety.ProtectDirNames = other.Safety.ProtectDirNames?.ToList() ?? new List<string>();
        Safety.MainVideoMinMb = other.Safety.MainVideoMinMb;
        Safety.MaxPromoVideoSizeMb = other.Safety.MaxPromoVideoSizeMb;
        Safety.PhotoSetMinCount = other.Safety.PhotoSetMinCount;
        Safety.PhotoSetMinTotalMb = other.Safety.PhotoSetMinTotalMb;
        Safety.SingleImageProtectMb = other.Safety.SingleImageProtectMb;
        Safety.CleanScatterFolders = other.Safety.CleanScatterFolders;
        Safety.ScatterMinFileCount = other.Safety.ScatterMinFileCount;
        Safety.ScatterMaxFileSizeMb = other.Safety.ScatterMaxFileSizeMb;
        Safety.ScatterAggressive = other.Safety.ScatterAggressive;
        Safety.ScatterProtectSequentialImages = other.Safety.ScatterProtectSequentialImages;
        Safety.DeleteAllSmallFolders = other.Safety.DeleteAllSmallFolders;
        Safety.AllSmallFolderMaxMb = other.Safety.AllSmallFolderMaxMb;
        Safety.AllSmallFolderMinFiles = other.Safety.AllSmallFolderMinFiles;
        Safety.ArchiveMaxFileSizeMb = other.Safety.ArchiveMaxFileSizeMb;
        Safety.RenameLargeFiles = other.Safety.RenameLargeFiles;
        Safety.RenameMinSizeMb = other.Safety.RenameMinSizeMb;
        Safety.RenameRemoveBracketCodes = other.Safety.RenameRemoveBracketCodes;
        Safety.RenameUseBuiltinRules = other.Safety.RenameUseBuiltinRules;
        Safety.RenameCustomRules = other.Safety.RenameCustomRules?.ToList() ?? new List<string>();
        Safety.KeywordsFile = other.Safety.KeywordsFile;
        Safety.ExtensionsFile = other.Safety.ExtensionsFile;
        Safety.SnapshotMinAgeMinutes = other.Safety.SnapshotMinAgeMinutes;
    }

    public void Normalize()
    {
        OpenList ??= new OpenListConfig();
        Scan ??= new ScanConfig();
        Delete ??= new DeleteConfig();
        Safety ??= new SafetyConfig();

        OpenList.RootPaths ??= new List<string>();
        OpenList.RootPaths = OpenList.RootPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(NormalizePath)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        OpenList.Url = (OpenList.Url ?? "").Trim().TrimEnd('/');
        OpenList.MinRequestIntervalMs = Math.Clamp(OpenList.MinRequestIntervalMs, 300, 60_000);
        OpenList.RequestTimeoutSeconds = Math.Clamp(OpenList.RequestTimeoutSeconds, 5, 180);

        Scan.Depth = Math.Clamp(Scan.Depth, 0, 20);
        Scan.DelayMs = Math.Clamp(Scan.DelayMs, 200, 60_000);
        Scan.ScanIntervalHours = Math.Clamp(Scan.ScanIntervalHours, 0.1, 24 * 30);

        Delete.BatchSize = Math.Clamp(Delete.BatchSize, 1, 20);
        Delete.PauseSeconds = Math.Clamp(Delete.PauseSeconds, 1, 3600);
        Delete.JitterSeconds = Math.Clamp(Delete.JitterSeconds, 0, 600);
        Delete.MaxItemsPerRun = Math.Clamp(Delete.MaxItemsPerRun, 1, 100_000);
        Delete.MaxItemsPerHour = Math.Clamp(Delete.MaxItemsPerHour, 1, 100_000);
        Delete.MaxItemsPerDay = Math.Clamp(Delete.MaxItemsPerDay, 1, 1_000_000);
        Delete.MaxRequestsPerHour = Math.Clamp(Delete.MaxRequestsPerHour, 1, 100_000);
        Delete.MaxAttempts = Math.Clamp(Delete.MaxAttempts, 1, 20);
        Delete.ActiveHours ??= new List<string>();
        Delete.ActiveHours = Delete.ActiveHours
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .ToList();

        Safety.ProtectDirNames ??= new List<string>();
        if (Safety.ProtectDirNames.Count == 0)
            Safety.ProtectDirNames = SafetyConfig.DefaultProtectDirNames();
        Safety.MainVideoMinMb = Math.Clamp(Safety.MainVideoMinMb, 1, 100_000);
        Safety.MaxPromoVideoSizeMb = Math.Clamp(Safety.MaxPromoVideoSizeMb, 1, 100_000);
        Safety.PhotoSetMinCount = Math.Clamp(Safety.PhotoSetMinCount, 1, 1000);
        Safety.PhotoSetMinTotalMb = Math.Clamp(Safety.PhotoSetMinTotalMb, 1, 100_000);
        Safety.SingleImageProtectMb = Math.Clamp(Safety.SingleImageProtectMb, 0, 100_000);
        Safety.FakeShellMaxSmallVideos = Math.Clamp(Safety.FakeShellMaxSmallVideos, 0, 50);
        Safety.ScatterMinFileCount = Math.Clamp(Safety.ScatterMinFileCount, 1, 1000);
        Safety.ScatterMaxFileSizeMb = Math.Clamp(Safety.ScatterMaxFileSizeMb, 1, 100_000);
        Safety.SnapshotMinAgeMinutes = Math.Clamp(Safety.SnapshotMinAgeMinutes, 0, 24 * 60);
        Safety.AllSmallFolderMaxMb = Math.Clamp(Safety.AllSmallFolderMaxMb, 1, 100_000);
        Safety.AllSmallFolderMinFiles = Math.Clamp(Safety.AllSmallFolderMinFiles, 1, 100_000);
        Safety.ArchiveMaxFileSizeMb = Math.Clamp(Safety.ArchiveMaxFileSizeMb, 0, 1_000_000);
        Safety.RenameMinSizeMb = Math.Clamp(Safety.RenameMinSizeMb, 0, 1_000_000);
        Safety.RenameCustomRules ??= new List<string>();
        Safety.RenameCustomRules = Safety.RenameCustomRules
            .Select(r => (r ?? "").Trim())
            .Where(r => r.Length > 0 && !r.StartsWith('#'))
            .Distinct(StringComparer.Ordinal)
            .Take(500)
            .ToList();
    }

    public static string NormalizePath(string path)
    {
        path = (path ?? "").Trim();
        if (path.Length == 0) return "/";
        if (!path.StartsWith('/')) path = "/" + path;
        if (path.Length > 1) path = path.TrimEnd('/');
        return path;
    }
}

public sealed class OpenListConfig
{
    public string Url { get; set; } = "http://127.0.0.1:5244";
    public string Username { get; set; } = "admin";
    public string Password { get; set; } = "";
    public List<string> RootPaths { get; set; } = new();
    public int RequestTimeoutSeconds { get; set; } = 35;
    public int MinRequestIntervalMs { get; set; } = 1000;
}

public sealed class ScanConfig
{
    public int Depth { get; set; } = 3;
    public int DelayMs { get; set; } = 1000;
    public bool Incremental { get; set; } = true;
    public double ScanIntervalHours { get; set; } = 24;
}

public sealed class DeleteConfig
{
    public bool Enabled { get; set; }
    public int BatchSize { get; set; } = 5;
    public int PauseSeconds { get; set; } = 15;
    public int JitterSeconds { get; set; } = 5;
    public int MaxItemsPerRun { get; set; } = 30;
    public int MaxItemsPerHour { get; set; } = 60;
    public int MaxItemsPerDay { get; set; } = 200;
    public List<string> ActiveHours { get; set; } = new() { "02:00-06:00" };
    public int MaxRequestsPerHour { get; set; } = 80;
    public int MaxAttempts { get; set; } = 5;
}

public sealed class SafetyConfig
{
    public bool RequireSnapshotBeforeDelete { get; set; } = true;
    public bool ProtectPhotoSets { get; set; } = true;
    public int FakeShellMaxSmallVideos { get; set; } = 1;
    public List<string> ProtectDirNames { get; set; } = DefaultProtectDirNames();

    public long MainVideoMinMb { get; set; } = 100;
    public long MaxPromoVideoSizeMb { get; set; } = 55;
    public int PhotoSetMinCount { get; set; } = 5;
    public long PhotoSetMinTotalMb { get; set; } = 20;
    public long SingleImageProtectMb { get; set; } = 2;

    public bool CleanScatterFolders { get; set; } = true;
    public int ScatterMinFileCount { get; set; } = 5;
    public long ScatterMaxFileSizeMb { get; set; } = 55;
    public bool ScatterAggressive { get; set; }
    public bool ScatterProtectSequentialImages { get; set; } = true;

    /// <summary>整棵子树所有文件都小于阈值时，直接整夹删除（不看广告特征）。</summary>
    public bool DeleteAllSmallFolders { get; set; } = true;

    /// <summary>小文件目录的单文件大小上限（MB）。</summary>
    public long AllSmallFolderMaxMb { get; set; } = 50;

    /// <summary>小文件目录至少包含多少个文件。</summary>
    public int AllSmallFolderMinFiles { get; set; } = 1;

    /// <summary>压缩包（zip/rar/7z 等）允许删除的最大体积，0 表示不限制。</summary>
    public long ArchiveMaxFileSizeMb { get; set; } = 100;

    /// <summary>删除队列清空后，自动净化大文件名（移除广告域名、@、前缀符号）。</summary>
    public bool RenameLargeFiles { get; set; }

    /// <summary>只净化大于等于该体积的文件（MB）。</summary>
    public long RenameMinSizeMb { get; set; } = 100;

    /// <summary>同时移除【ev168888】这类纯英文推广码。</summary>
    public bool RenameRemoveBracketCodes { get; set; }

    /// <summary>是否启用内置文件名净化规则（去广告域名、@、前导符号）。</summary>
    public bool RenameUseBuiltinRules { get; set; } = true;

    /// <summary>自定义文件名净化规则（一行一条：纯文本删除 / 旧=>新 替换 / regex:正则 或 regex:正则=>替换）。</summary>
    public List<string> RenameCustomRules { get; set; } = new();

    /// <summary>关键词文件。相对路径以数据目录为基准。留空使用内置词库。</summary>
    public string? KeywordsFile { get; set; } = "keywords.txt";

    /// <summary>扩展名规则文件。相对路径以数据目录为基准。留空使用内置扩展名。</summary>
    public string? ExtensionsFile { get; set; } = "extensions.txt";

    /// <summary>快照至少冷却多久才允许删除，避免首次扫描立刻动手。</summary>
    public int SnapshotMinAgeMinutes { get; set; } = 10;

    public static List<string> DefaultProtectDirNames() => new()
    {
        "V", "P", "T", "照片", "图片", "视频", "相册", "图集"
    };
}
