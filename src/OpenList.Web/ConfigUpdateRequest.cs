namespace OpenList.Web;

/// <summary>
/// 面板「设置」提交的配置。字段全部可空：null 表示不修改，
/// 密码为空或 "******" 表示沿用当前密码。
/// </summary>
public sealed class ConfigUpdateRequest
{
    public string? Url { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public List<string>? RootPaths { get; set; }

    public int? RequestTimeoutSeconds { get; set; }
    public int? MinRequestIntervalMs { get; set; }

    public int? ScanDepth { get; set; }
    public int? ScanDelayMs { get; set; }
    public double? ScanIntervalHours { get; set; }

    public bool? DeleteEnabled { get; set; }
    public int? BatchSize { get; set; }
    public int? PauseSeconds { get; set; }
    public int? JitterSeconds { get; set; }
    public int? MaxItemsPerRun { get; set; }
    public int? MaxItemsPerHour { get; set; }
    public int? MaxItemsPerDay { get; set; }
    public int? MaxRequestsPerHour { get; set; }
    public List<string>? ActiveHours { get; set; }

    // 识别阈值（SafetyConfig）
    public long? MainVideoMinMb { get; set; }
    public long? MaxPromoVideoSizeMb { get; set; }
    public long? SingleImageProtectMb { get; set; }
    public int? PhotoSetMinCount { get; set; }
    public long? PhotoSetMinTotalMb { get; set; }
    public int? FakeShellMaxSmallVideos { get; set; }
    public int? ScatterMinFileCount { get; set; }
    public long? ScatterMaxFileSizeMb { get; set; }
    public bool? ScatterAggressive { get; set; }
    public bool? CleanScatterFolders { get; set; }
    public bool? ProtectPhotoSets { get; set; }
    public int? SnapshotMinAgeMinutes { get; set; }
    public bool? DeleteAllSmallFolders { get; set; }
    public long? AllSmallFolderMaxMb { get; set; }
    public int? AllSmallFolderMinFiles { get; set; }
    public bool? RenameLargeFiles { get; set; }
    public long? RenameMinSizeMb { get; set; }
    public bool? RenameRemoveBracketCodes { get; set; }
    public bool? RenameUseBuiltinRules { get; set; }
    public List<string>? RenameCustomRules { get; set; }
}
