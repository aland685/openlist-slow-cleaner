using OpenList.Core.Api;
using OpenList.Core.Auth;
using OpenList.Core.Delete;
using OpenList.Core.Index;
using OpenList.Core.Models;
using OpenList.Core.Rules;
using OpenList.Core.Safety;
using OpenList.Core.Services;
using System.Text.Json;

namespace OpenList.Core;

public sealed class AppRuntime : IDisposable
{
    public DataPaths Paths { get; }
    public AppLogger Logger { get; }
    public AppConfig Config { get; }
    public RuleEngine Rules { get; }
    public OpenListClient Client { get; }
    public IndexStore Index { get; }
    public DeleteQueue Queue { get; }
    public Governor Governor { get; }
    public Journal Journal { get; }
    public StatusService Status { get; }
    public ManualRules Manual { get; }
    public AuthService Auth { get; }
    public Scanner Scanner { get; }
    public Reviewer Reviewer { get; }
    public BatchDeleter Deleter { get; }
    public Renamer Renamer { get; }
    public CleanerEngine Engine { get; }

    private readonly object _configSync = new();

    private AppRuntime(DataPaths paths, AppLogger logger, AppConfig config)
    {
        Paths = paths;
        Logger = logger;
        Config = config;
        Auth = new AuthService(paths, logger);

        Rules = new RuleEngine(config, paths.DataDir, logger);
        Client = new OpenListClient(config, logger);
        Index = new IndexStore(paths.IndexFile, logger);
        Queue = new DeleteQueue(paths.QueueFile, logger);
        Governor = new Governor(paths.StateFile, config, logger);
        Journal = new Journal(paths.JournalFile);
        Status = new StatusService();
        Manual = JsonFile.Load<ManualRules>(paths.ManualFile) ?? new ManualRules();
        Manual.Normalize();

        Scanner = new Scanner(config, Client, Rules, Index, logger, Status);
        Reviewer = new Reviewer(config, Rules, Index, Queue, Manual, Client, logger, Status);
        Deleter = new BatchDeleter(config, Client, Queue, Index, Governor, Journal, logger, Status);
        Renamer = new Renamer(config, Client, Index, Queue, Manual, Journal, logger);
        Engine = new CleanerEngine(config, Scanner, Reviewer, Deleter, Renamer, Queue, Governor, Index, Status, logger);
    }

    public static AppRuntime Create(string? dataDir = null)
    {
        var paths = new DataPaths(dataDir);
        var logger = new AppLogger(paths.DataDir);
        var config = ConfigStore.Load(paths, logger);
        var runtime = new AppRuntime(paths, logger, config);

        logger.Info($"OpenList Docker Cleaner 启动 | 数据目录={paths.DataDir} | 配置={paths.ConfigFile}");
        logger.Info($"目标 OpenList={config.OpenList.Url} | 根路径={string.Join(", ", config.OpenList.RootPaths)}");
        logger.Info($"删除开关={(config.Delete.Enabled ? "开启" : "关闭（只扫描/建队列）")} | " +
                    $"时段={string.Join(",", config.Delete.ActiveHours)} | " +
                    $"每日上限={config.Delete.MaxItemsPerDay} | 批大小={config.Delete.BatchSize}");
        if (!config.Delete.Enabled)
            logger.Warn("当前 delete.enabled=false，不会删除任何文件。确认队列无误后再开启。");

        return runtime;
    }

    /// <summary>
    /// 热更新配置：复制进运行中的配置实例、写回 config.json、重置登录态并请求重新扫描。
    /// 各组件持有同一个 AppConfig 引用，因此无需重启容器。
    /// </summary>
    public bool ApplyConfig(AppConfig incoming)
    {
        lock (_configSync)
        {
            var relogin =
                !string.Equals(Config.OpenList.Url, incoming.OpenList.Url, StringComparison.Ordinal) ||
                !string.Equals(Config.OpenList.Username, incoming.OpenList.Username, StringComparison.Ordinal) ||
                !string.Equals(Config.OpenList.Password, incoming.OpenList.Password, StringComparison.Ordinal);
            var rescan = relogin ||
                !Config.OpenList.RootPaths.SequenceEqual(incoming.OpenList.RootPaths, StringComparer.Ordinal) ||
                Config.Scan.Depth != incoming.Scan.Depth ||
                Config.Scan.DelayMs != incoming.Scan.DelayMs;
            var safetyChanged = SafetySignature(Config.Safety) != SafetySignature(incoming.Safety);

            Config.CopyFrom(incoming);
            Config.Normalize();
            ConfigStore.Save(Paths, Config);
            if (relogin) Client.ResetAuth();
            Rules.Reload();
            Renamer.InvalidateCache();

            Logger.Info($"配置已更新 | OpenList={Config.OpenList.Url} | 根路径={string.Join(", ", Config.OpenList.RootPaths)} | " +
                        $"深度={Config.Scan.Depth} | 延迟={Config.Scan.DelayMs}ms | 间隔={Config.Scan.ScanIntervalHours}h");
            Logger.Info($"删除策略 | 开关={(Config.Delete.Enabled ? "开启" : "关闭（只扫描/建队列）")} | " +
                        $"批大小={Config.Delete.BatchSize} | 批间={Config.Delete.PauseSeconds}s | " +
                        $"日上限={Config.Delete.MaxItemsPerDay} | 时段={string.Join(",", Config.Delete.ActiveHours)}");
            if (!Config.Delete.Enabled)
                Logger.Warn("delete.enabled=false，只扫描并生成队列，不会删除任何文件。");

            if (rescan)
            {
                Logger.Info("连接/路径/扫描参数有变化，已请求重新扫描");
                Status.RequestScan();
            }
            else if (safetyChanged)
            {
                Logger.Info("识别阈值有变化，已请求重算队列（不重新扫盘）");
                Status.RequestReview();
            }

            return rescan;
        }
    }

    /// <summary>
    /// 恢复出厂默认设置（保留 OpenList 连接地址、账号、密码和根路径；删除开关重置为关闭）。
    /// </summary>
    public bool ResetToDefaults()
    {
        lock (_configSync)
        {
            var defaults = AppConfig.CreateDefault();
            defaults.OpenList.Url = Config.OpenList.Url;
            defaults.OpenList.Username = Config.OpenList.Username;
            defaults.OpenList.Password = Config.OpenList.Password;
            defaults.OpenList.RootPaths = Config.OpenList.RootPaths.ToList();
            Logger.Warn("收到恢复默认设置请求，保留 OpenList 连接与根路径，其余参数恢复默认");
            return ApplyConfig(defaults);
        }
    }

    public void SaveManual(ManualRules rules)
    {
        lock (_configSync)
        {
            rules.Normalize();
            Manual.AdFolders = rules.AdFolders.ToList();
            Manual.ProtectedFolders = rules.ProtectedFolders.ToList();
            Manual.Normalize();
            JsonFile.Save(Paths.ManualFile, Manual);
            Renamer.InvalidateCache();
            Logger.Info($"手动名单已保存: 广告 {Manual.AdFolders.Count} 个, 保护 {Manual.ProtectedFolders.Count} 个");
            Status.RequestReview();
        }
    }

    public bool IgnoreRenamePath(string path)
    {
        lock (_configSync)
        {
            var normalized = AppConfig.NormalizePath(path);
            if (string.IsNullOrWhiteSpace(normalized) || normalized == "/") return false;
            var next = Manual.RenameIgnoredPaths.ToList();
            if (next.Contains(normalized, StringComparer.Ordinal)) return false;
            next.Add(normalized);
            Manual.RenameIgnoredPaths = next;
            Manual.Normalize();
            JsonFile.Save(Paths.ManualFile, Manual);
            Renamer.InvalidateCache();
            Logger.Info($"已忽略改名项: {normalized}");
            return true;
        }
    }

    /// <summary>更新压缩包体积上限，重载扩展名规则并重算队列。</summary>
    public void SetArchiveLimit(long maxMb)
    {
        lock (_configSync)
        {
            Config.Safety.ArchiveMaxFileSizeMb = maxMb;
            Config.Normalize();
            ConfigStore.Save(Paths, Config);
            Rules.Reload();
            Logger.Info($"压缩包体积上限已更新: {Config.Safety.ArchiveMaxFileSizeMb}MB");
            Status.RequestReview();
        }
    }

    public string KeywordsPath => ResolveDataFile(Config.Safety.KeywordsFile, "keywords.txt");

    public string ExtensionsPath => ResolveDataFile(Config.Safety.ExtensionsFile, "extensions.txt");

    private string ResolveDataFile(string? configured, string fallback)
    {
        var name = string.IsNullOrWhiteSpace(configured) ? fallback : configured;
        return Path.IsPathRooted(name) ? name : Path.Combine(Paths.DataDir, name);
    }

    private static string SafetySignature(SafetyConfig safety) =>
        JsonSerializer.Serialize(safety, JsonFile.Options);

    public void Dispose()
    {
        Client.Dispose();
    }
}
