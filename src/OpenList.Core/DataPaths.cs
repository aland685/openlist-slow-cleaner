using OpenList.Core.Models;

namespace OpenList.Core;

public sealed class DataPaths
{
    public string DataDir { get; }
    public string ConfigFile { get; }
    public string IndexFile { get; }
    public string QueueFile { get; }
    public string StateFile { get; }
    public string JournalFile { get; }
    public string ManualFile { get; }
    public string AuthFile { get; }
    public string KeysDir { get; }

    public DataPaths(string? dataDir = null, string? configFile = null)
    {
        DataDir = string.IsNullOrWhiteSpace(dataDir)
            ? (Environment.GetEnvironmentVariable("OPENLIST_DATA") ?? "/data")
            : dataDir;
        DataDir = Path.GetFullPath(DataDir);
        Directory.CreateDirectory(DataDir);

        ConfigFile = string.IsNullOrWhiteSpace(configFile)
            ? (Environment.GetEnvironmentVariable("OPENLIST_CONFIG") ?? Path.Combine(DataDir, "config.json"))
            : configFile;

        IndexFile = Path.Combine(DataDir, "index.json");
        QueueFile = Path.Combine(DataDir, "queue.json");
        StateFile = Path.Combine(DataDir, "state.json");
        JournalFile = Path.Combine(DataDir, "journal.jsonl");
        ManualFile = Path.Combine(DataDir, "manual.json");
        AuthFile = Path.Combine(DataDir, "auth.json");
        KeysDir = Path.Combine(DataDir, "keys");
        Directory.CreateDirectory(KeysDir);
    }
}

public static class ConfigStore
{
    public static AppConfig Load(DataPaths paths, AppLogger log)
    {
        AppConfig config;
        if (File.Exists(paths.ConfigFile))
        {
            try
            {
                config = JsonFile.Load<AppConfig>(paths.ConfigFile) ?? AppConfig.CreateDefault();
                log.Info($"已加载配置: {paths.ConfigFile}");
            }
            catch (Exception ex)
            {
                log.Error($"读取配置失败，使用默认配置: {paths.ConfigFile}", ex);
                config = AppConfig.CreateDefault();
            }
        }
        else
        {
            config = AppConfig.CreateDefault();
            JsonFile.Save(paths.ConfigFile, config);
            log.Warn($"未找到配置文件，已生成默认配置: {paths.ConfigFile}（请填写 OpenList 地址/账号/密码）");
        }

        ApplyEnvironmentOverrides(config, log);
        config.Normalize();
        return config;
    }

    public static void Save(DataPaths paths, AppConfig config)
    {
        JsonFile.Save(paths.ConfigFile, config);
    }

    private static void ApplyEnvironmentOverrides(AppConfig config, AppLogger log)
    {
        var url = Environment.GetEnvironmentVariable("OPENLIST_URL");
        if (!string.IsNullOrWhiteSpace(url)) config.OpenList.Url = url.Trim();

        var user = Environment.GetEnvironmentVariable("OPENLIST_USERNAME");
        if (!string.IsNullOrWhiteSpace(user)) config.OpenList.Username = user;

        var pass = Environment.GetEnvironmentVariable("OPENLIST_PASSWORD");
        if (pass != null) config.OpenList.Password = pass;

        var roots = Environment.GetEnvironmentVariable("OPENLIST_ROOT_PATHS");
        if (!string.IsNullOrWhiteSpace(roots))
        {
            config.OpenList.RootPaths = roots
                .Split(new[] { ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
        }

        var enabled = Environment.GetEnvironmentVariable("OPENLIST_DELETE_ENABLED");
        if (bool.TryParse(enabled, out var deleteEnabled)) config.Delete.Enabled = deleteEnabled;

        var interval = Environment.GetEnvironmentVariable("OPENLIST_SCAN_INTERVAL_HOURS");
        if (double.TryParse(interval, out var hours)) config.Scan.ScanIntervalHours = hours;

        var dayCap = Environment.GetEnvironmentVariable("OPENLIST_MAX_ITEMS_PER_DAY");
        if (int.TryParse(dayCap, out var day)) config.Delete.MaxItemsPerDay = day;

        var batch = Environment.GetEnvironmentVariable("OPENLIST_BATCH_SIZE");
        if (int.TryParse(batch, out var b)) config.Delete.BatchSize = b;

        var active = Environment.GetEnvironmentVariable("OPENLIST_ACTIVE_HOURS");
        if (!string.IsNullOrWhiteSpace(active))
        {
            config.Delete.ActiveHours = active
                .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(url) || !string.IsNullOrWhiteSpace(roots))
            log.Info("已应用环境变量配置覆盖 (OPENLIST_URL / OPENLIST_ROOT_PATHS 等)");
    }
}
