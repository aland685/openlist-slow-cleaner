using OpenList.Core;
using OpenList.Core.Api;
using OpenList.Core.Models;
using OpenList.Core.Services;
using OpenList.Web;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

var runtime = AppRuntime.Create();
builder.Services.AddSingleton(runtime);
builder.Services.AddHostedService<OpenList.Web.CleanerHostedService>();

builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "http://0.0.0.0:8080");

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Json(new
{
    status = "ok",
    phase = runtime.Status.Phase,
    time = DateTimeOffset.Now
}, JsonFile.Options));

app.MapGet("/api/status", () =>
{
    var now = DateTimeOffset.Now;
    var cooldown = runtime.Governor.CooldownRemaining(now);
    var lastScan = runtime.Governor.LastScanAt;
    var interval = TimeSpan.FromHours(runtime.Config.Scan.ScanIntervalHours);
    var counts = runtime.Queue.Counts;

    return Results.Json(new
    {
        phase = runtime.Status.Phase,
        paused = runtime.Governor.IsPaused,
        pauseReason = runtime.Governor.PauseReason,
        deleteEnabled = runtime.Config.Delete.Enabled,
        inActiveHours = runtime.Governor.IsWithinActiveHours(now),
        activeHours = runtime.Config.Delete.ActiveHours,
        cooldownUntil = runtime.Governor.CooldownUntil,
        cooldownSeconds = cooldown == null ? 0 : (long)cooldown.Value.TotalSeconds,
        cooldownReason = runtime.Governor.CooldownReason,
        hardRisk = runtime.Governor.HardRisk,
        lastScanAt = lastScan,
        nextScanAt = lastScan.HasValue ? lastScan.Value + interval : (DateTimeOffset?)null,
        snapshotCreatedAt = runtime.Index.CreatedAt,
        snapshotItems = runtime.Index.Count,
        currentPath = runtime.Status.CurrentPath,
        directoriesScanned = runtime.Status.DirectoriesScanned,
        scanStartedAt = runtime.Status.LastScanStarted,
        scanFinishedAt = runtime.Status.LastScanFinished,
        reviewSummary = runtime.Status.ReviewSummary,
        nextWakeAt = runtime.Status.NextWakeAt,
        currentBatch = runtime.Status.CurrentBatch,
        lastError = runtime.Status.LastError,
        queue = new
        {
            pending = counts.Pending,
            pendingReview = counts.PendingReview,
            done = counts.Done,
            failed = counts.Failed,
            skipped = counts.Skipped,
            total = counts.Total
        },
        deletedToday = runtime.Governor.DeletedToday,
        dailyLimit = runtime.Config.Delete.MaxItemsPerDay,
        deletedThisHour = runtime.Governor.DeletedThisHour,
        hourlyLimit = runtime.Config.Delete.MaxItemsPerHour,
        deletedThisRun = runtime.Governor.DeletedThisRun,
        runLimit = runtime.Config.Delete.MaxItemsPerRun,
        totalDeleted = runtime.Governor.TotalDeleted,
        roots = runtime.Config.OpenList.RootPaths,
        openlistUrl = runtime.Config.OpenList.Url,
        manualAdFolders = runtime.Manual.AdFolders.Count,
        manualProtectedFolders = runtime.Manual.ProtectedFolders.Count,
        keywordCount = runtime.Rules.Keywords.Count,
        batchSize = runtime.Config.Delete.BatchSize,
        pauseSeconds = runtime.Config.Delete.PauseSeconds,
        jitterSeconds = runtime.Config.Delete.JitterSeconds,
        scanIntervalHours = runtime.Config.Scan.ScanIntervalHours,
        scanDepth = runtime.Config.Scan.Depth,
        recentLogs = runtime.Logger.Recent.TakeLast(60).ToArray()
    }, JsonFile.Options);
});

app.MapGet("/api/queue", (string? status, int? limit) =>
{
    var items = runtime.Queue.Query(status, limit ?? 200);
    return Results.Json(items, JsonFile.Options);
});

app.MapGet("/api/logs", (int? limit) =>
{
    var n = Math.Clamp(limit ?? 100, 1, 200);
    return Results.Json(runtime.Logger.Recent.TakeLast(n).ToArray(), JsonFile.Options);
});

app.MapPost("/api/pause", () =>
{
    runtime.Governor.Pause("Web 面板手动暂停");
    runtime.Status.SetPhase("IDLE");
    return Results.Json(new { ok = true, paused = true }, JsonFile.Options);
});

app.MapPost("/api/resume", () =>
{
    runtime.Governor.Resume();
    runtime.Status.SetPhase("IDLE");
    return Results.Json(new { ok = true, paused = false }, JsonFile.Options);
});

app.MapPost("/api/scan", () =>
{
    runtime.Status.RequestScan();
    return Results.Json(new { ok = true, message = "已请求立即扫描" }, JsonFile.Options);
});

app.MapPost("/api/cooldown/clear", () =>
{
    runtime.Governor.ClearCooldown();
    runtime.Status.RequestScan();
    return Results.Json(new { ok = true, message = "冷却已清除，并请求重新扫描" }, JsonFile.Options);
});

app.MapPost("/api/queue/retry", () =>
{
    var count = runtime.Queue.RetryFailed();
    runtime.Status.RequestScan();
    return Results.Json(new { ok = true, retried = count }, JsonFile.Options);
});

app.MapGet("/api/config", () => Results.Json(BuildConfigView(runtime.Config), JsonFile.Options));

app.MapPost("/api/config/test", async (ConfigUpdateRequest req) =>
{
    var probe = runtime.Config.Clone();
    var error = ApplyRequest(probe, req);
    if (error != null)
        return Results.Json(new { ok = false, message = error }, JsonFile.Options);
    if (string.IsNullOrWhiteSpace(probe.OpenList.Password))
        return Results.Json(new { ok = false, message = "密码为空，无法测试连接" }, JsonFile.Options);

    using var client = new OpenListClient(probe, runtime.Logger);
    try
    {
        using var cts = new CancellationTokenSource(
            TimeSpan.FromSeconds(probe.OpenList.RequestTimeoutSeconds + 10));
        await client.LoginAsync(cts.Token);
        return Results.Json(new { ok = true, message = $"连接成功：{probe.OpenList.Url}" }, JsonFile.Options);
    }
    catch (OperationCanceledException)
    {
        return Results.Json(new { ok = false, message = "连接超时，请检查地址是否可从容器访问" }, JsonFile.Options);
    }
    catch (Exception ex)
    {
        return Results.Json(new { ok = false, message = ex.Message }, JsonFile.Options);
    }
});

app.MapPost("/api/config", (ConfigUpdateRequest req) =>
{
    var next = runtime.Config.Clone();
    var error = ApplyRequest(next, req);
    if (error != null)
        return Results.Json(new { ok = false, message = error }, JsonFile.Options);
    if (string.IsNullOrWhiteSpace(next.OpenList.Username))
        return Results.Json(new { ok = false, message = "用户名不能为空" }, JsonFile.Options);
    if (string.IsNullOrWhiteSpace(next.OpenList.Password))
        return Results.Json(new { ok = false, message = "密码不能为空（留空表示沿用当前密码）" }, JsonFile.Options);

    var rescanned = runtime.ApplyConfig(next);
    return Results.Json(new
    {
        ok = true,
        message = rescanned
            ? "配置已保存并生效，已请求重新扫描"
            : "配置已保存并生效（未改动连接/路径/扫描参数，不打断当前扫描）",
        rescan = rescanned,
        config = BuildConfigView(runtime.Config)
    }, JsonFile.Options);
});

app.MapGet("/api/keywords", () =>
{
    var path = runtime.KeywordsPath;
    var lines = File.Exists(path)
        ? File.ReadAllLines(path)
            .Select(l => l.Trim().TrimStart('\uFEFF'))
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToList()
        : new List<string>();
    return Results.Json(new { path, count = lines.Count, keywords = lines }, JsonFile.Options);
});

app.MapPost("/api/keywords", (KeywordsRequest req) =>
{
    if (req.Keywords == null)
        return Results.Json(new { ok = false, message = "缺少 keywords 字段" }, JsonFile.Options);

    var keywords = NormalizeKeywords(req.Keywords, out var error);
    if (error != null)
        return Results.Json(new { ok = false, message = error }, JsonFile.Options);

    var path = runtime.KeywordsPath;
    var dir = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    var tmp = path + ".tmp";
    File.WriteAllLines(tmp, keywords, new UTF8Encoding(false));
    File.Move(tmp, path, true);

    runtime.Rules.Reload();
    runtime.Status.RequestReview();
    runtime.Logger.Info($"广告关键词已更新: {keywords.Count} 条");
    return Results.Json(new
    {
        ok = true,
        message = $"关键词已保存（{keywords.Count} 条），已请求重算队列",
        count = keywords.Count
    }, JsonFile.Options);
});

app.MapGet("/api/manual", () => Results.Json(runtime.Manual, JsonFile.Options));

app.MapPost("/api/manual", (ManualRulesRequest req) =>
{
    var next = new ManualRules
    {
        AdFolders = req.AdFolders ?? runtime.Manual.AdFolders.ToList(),
        ProtectedFolders = req.ProtectedFolders ?? runtime.Manual.ProtectedFolders.ToList()
    };
    next.Normalize();

    var roots = runtime.Config.OpenList.RootPaths;
    var outside = next.AdFolders.Concat(next.ProtectedFolders)
        .Where(p => !next.IsUnderAnyRoot(p, roots))
        .ToList();
    if (outside.Count > 0)
        return Results.Json(new
        {
            ok = false,
            message = "以下路径不在根路径内：" + string.Join(", ", outside.Take(3))
        }, JsonFile.Options);

    runtime.SaveManual(next);
    return Results.Json(new
    {
        ok = true,
        message = $"手动名单已保存：广告 {runtime.Manual.AdFolders.Count} 个，保护 {runtime.Manual.ProtectedFolders.Count} 个，已请求重算队列",
        manual = runtime.Manual
    }, JsonFile.Options);
});

app.MapGet("/api/fs/browse", (string? path) =>
{
    if (runtime.Index.Current == null)
        return Results.Json(new { ok = false, message = "还没有快照，请先扫描" }, JsonFile.Options);

    var roots = runtime.Config.OpenList.RootPaths;
    var current = string.IsNullOrWhiteSpace(path)
        ? roots.FirstOrDefault() ?? "/"
        : AppConfig.NormalizePath(path);

    var item = runtime.Index.Find(current);
    var children = runtime.Index.ChildrenOf(current)
        .Where(i => i.IsDir)
        .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
        .Select(i => new { name = i.Name, path = i.Path, truncated = i.Truncated })
        .ToList();

    return Results.Json(new
    {
        ok = true,
        path = current,
        parent = current == "/" ? null : Scanner.ParentOf(current),
        roots,
        isRoot = roots.Contains(current, StringComparer.Ordinal),
        exists = item != null,
        truncated = item?.Truncated ?? false,
        ad = runtime.Manual.IsManualAd(current),
        protectedFolder = runtime.Manual.IsProtected(current),
        children
    }, JsonFile.Options);
});

app.MapPost("/api/review", () =>
{
    if (runtime.Index.Current == null)
        return Results.Json(new { ok = false, message = "还没有快照，请先扫描" }, JsonFile.Options);
    runtime.Status.RequestReview();
    return Results.Json(new { ok = true, message = "已请求重算队列（不重新扫盘）" }, JsonFile.Options);
});

app.MapPost("/api/queue/skip", (QueueSkipRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.Path))
        return Results.Json(new { ok = false, message = "缺少 path" }, JsonFile.Options);

    var count = runtime.Queue.MarkSkipped(req.Path.Trim(), req.Reason ?? "手动忽略");
    return Results.Json(new
    {
        ok = count > 0,
        skipped = count,
        message = count > 0 ? "已忽略该项" : "队列中没有可忽略的该项"
    }, JsonFile.Options);
});

static List<string> NormalizeKeywords(IEnumerable<string> input, out string? error)
{
    error = null;
    var result = new List<string>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var raw in input)
    {
        var line = (raw ?? "").Trim();
        if (line.Length == 0 || line.StartsWith('#')) continue;
        if (line.Length > 100)
        {
            error = "关键词过长（最多 100 字符）：" + line[..20] + "...";
            return result;
        }
        if (seen.Add(line)) result.Add(line);
        if (result.Count > 5000)
        {
            error = "关键词数量不能超过 5000 条";
            return result;
        }
    }
    return result;
}

static object BuildConfigView(AppConfig c) => new
{
    openlist = new
    {
        url = c.OpenList.Url,
        username = c.OpenList.Username,
        password = string.IsNullOrEmpty(c.OpenList.Password) ? "" : "******",
        rootPaths = c.OpenList.RootPaths,
        requestTimeoutSeconds = c.OpenList.RequestTimeoutSeconds,
        minRequestIntervalMs = c.OpenList.MinRequestIntervalMs
    },
    scan = c.Scan,
    delete = c.Delete,
    safety = c.Safety
};

static string? ApplyRequest(AppConfig target, ConfigUpdateRequest req)
{
    if (!string.IsNullOrWhiteSpace(req.Url))
    {
        var url = req.Url.Trim().TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return "OpenList 地址必须是 http:// 或 https:// 开头的完整地址";
        target.OpenList.Url = url;
    }

    if (!string.IsNullOrWhiteSpace(req.Username))
        target.OpenList.Username = req.Username.Trim();

    // 空密码或打码值表示沿用当前密码。
    if (!string.IsNullOrEmpty(req.Password) && req.Password != "******")
        target.OpenList.Password = req.Password;

    if (req.RootPaths != null)
    {
        var roots = req.RootPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(AppConfig.NormalizePath)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (roots.Count == 0) return "至少需要一个根路径";
        target.OpenList.RootPaths = roots;
    }

    if (req.RequestTimeoutSeconds is int timeout) target.OpenList.RequestTimeoutSeconds = timeout;
    if (req.MinRequestIntervalMs is int interval) target.OpenList.MinRequestIntervalMs = interval;
    if (req.ScanDepth is int depth) target.Scan.Depth = depth;
    if (req.ScanDelayMs is int delay) target.Scan.DelayMs = delay;
    if (req.ScanIntervalHours is double hours) target.Scan.ScanIntervalHours = hours;
    if (req.DeleteEnabled is bool enabled) target.Delete.Enabled = enabled;
    if (req.BatchSize is int batch) target.Delete.BatchSize = batch;
    if (req.PauseSeconds is int pause) target.Delete.PauseSeconds = pause;
    if (req.JitterSeconds is int jitter) target.Delete.JitterSeconds = jitter;
    if (req.MaxItemsPerRun is int perRun) target.Delete.MaxItemsPerRun = perRun;
    if (req.MaxItemsPerHour is int perHour) target.Delete.MaxItemsPerHour = perHour;
    if (req.MaxItemsPerDay is int perDay) target.Delete.MaxItemsPerDay = perDay;
    if (req.MaxRequestsPerHour is int perHourRequests) target.Delete.MaxRequestsPerHour = perHourRequests;

    if (req.MainVideoMinMb is long mainVideoMb) target.Safety.MainVideoMinMb = mainVideoMb;
    if (req.MaxPromoVideoSizeMb is long promoMb) target.Safety.MaxPromoVideoSizeMb = promoMb;
    if (req.SingleImageProtectMb is long imageMb) target.Safety.SingleImageProtectMb = imageMb;
    if (req.PhotoSetMinCount is int photoCount) target.Safety.PhotoSetMinCount = photoCount;
    if (req.PhotoSetMinTotalMb is long photoTotalMb) target.Safety.PhotoSetMinTotalMb = photoTotalMb;
    if (req.FakeShellMaxSmallVideos is int fakeVideos) target.Safety.FakeShellMaxSmallVideos = fakeVideos;
    if (req.ScatterMinFileCount is int scatterCount) target.Safety.ScatterMinFileCount = scatterCount;
    if (req.ScatterMaxFileSizeMb is long scatterMb) target.Safety.ScatterMaxFileSizeMb = scatterMb;
    if (req.ScatterAggressive is bool scatterAggressive) target.Safety.ScatterAggressive = scatterAggressive;
    if (req.CleanScatterFolders is bool cleanScatter) target.Safety.CleanScatterFolders = cleanScatter;
    if (req.ProtectPhotoSets is bool protectPhotoSets) target.Safety.ProtectPhotoSets = protectPhotoSets;
    if (req.SnapshotMinAgeMinutes is int snapshotAge) target.Safety.SnapshotMinAgeMinutes = snapshotAge;
    if (req.DeleteAllSmallFolders is bool allSmallFolders) target.Safety.DeleteAllSmallFolders = allSmallFolders;
    if (req.AllSmallFolderMaxMb is long allSmallMb) target.Safety.AllSmallFolderMaxMb = allSmallMb;
    if (req.AllSmallFolderMinFiles is int allSmallCount) target.Safety.AllSmallFolderMinFiles = allSmallCount;

    if (req.ActiveHours != null)
    {
        var ranges = req.ActiveHours
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .ToList();
        foreach (var range in ranges)
        {
            var parts = range.Split('-', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 ||
                !TimeSpan.TryParse(parts[0], out _) ||
                !TimeSpan.TryParse(parts[1], out _))
                return $"执行时段格式不正确：{range}（示例 02:00-06:00）";
        }
        target.Delete.ActiveHours = ranges;
    }

    target.Normalize();
    return null;
}

app.Run();
