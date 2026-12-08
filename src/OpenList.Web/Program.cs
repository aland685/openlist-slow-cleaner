using OpenList.Core;
using OpenList.Core.Api;
using OpenList.Core.Models;
using OpenList.Core.Rules;
using OpenList.Core.Services;
using OpenList.Web;
using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);

var rawVersion = Assembly.GetEntryAssembly()?
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
    ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3)
    ?? "3.1.0";
var appVersion = "v" + rawVersion.Split('+')[0].TrimStart('v', 'V');

var runtime = AppRuntime.Create();
var loginFailures = new ConcurrentDictionary<string, LoginThrottle>();
var fileMetaCache = new ConcurrentDictionary<string, (OpenListFileMeta Meta, DateTimeOffset ExpiresAt)>(StringComparer.Ordinal);
using var streamHttp = new HttpClient(new HttpClientHandler
{
    UseProxy = false,
    AllowAutoRedirect = true,
    AutomaticDecompression = System.Net.DecompressionMethods.None
})
{
    Timeout = Timeout.InfiniteTimeSpan
};
builder.Services.AddSingleton(runtime);
builder.Services.AddHostedService<OpenList.Web.CleanerHostedService>();

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(runtime.Paths.KeysDir))
    .SetApplicationName("openlist-slow-cleaner");

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "olc_auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/login.html";
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.SlidingExpiration = true;
        options.Events = new CookieAuthenticationEvents
        {
            OnRedirectToLogin = ctx =>
            {
                if (ctx.Request.Path.StartsWithSegments("/api"))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    ctx.Response.ContentType = "application/json; charset=utf-8";
                    return ctx.Response.WriteAsync("{\"ok\":false,\"message\":\"未登录或登录已过期\"}");
                }
                ctx.Response.Redirect(ctx.RedirectUri);
                return Task.CompletedTask;
            },
            OnValidatePrincipal = ctx =>
            {
                if (!runtime.Auth.Enabled) return Task.CompletedTask;
                var stamp = ctx.Principal?.FindFirst("olc_stamp")?.Value;
                if (!string.Equals(stamp, runtime.Auth.Stamp, StringComparison.Ordinal))
                {
                    ctx.RejectPrincipal();
                    return ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
                return Task.CompletedTask;
            }
        };
    });

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "http://0.0.0.0:12882");

var app = builder.Build();

app.UseForwardedHeaders();

app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});

app.UseAuthentication();

var publicPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    "/login.html", "/api/auth/login", "/api/auth/me", "/api/health", "/favicon.ico"
};

app.Use(async (ctx, next) =>
{
    if (!runtime.Auth.Enabled ||
        ctx.User.Identity?.IsAuthenticated == true ||
        publicPaths.Contains(ctx.Request.Path.Value ?? ""))
    {
        await next();
        return;
    }

    if (ctx.Request.Path.StartsWithSegments("/api"))
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsync("{\"ok\":false,\"message\":\"未登录或登录已过期\"}");
        return;
    }

    ctx.Response.Redirect("/login.html");
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Json(new
{
    status = "ok",
    version = appVersion,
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
        version = appVersion,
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
        rename = new
        {
            enabled = runtime.Config.Safety.RenameLargeFiles,
            running = runtime.Renamer.IsRunning,
            pending = runtime.Renamer.PendingCount(),
            renamedThisRun = runtime.Renamer.RenamedThisRun,
            failedThisRun = runtime.Renamer.FailedThisRun,
            currentItem = runtime.Renamer.CurrentItem,
            lastRunAt = runtime.Renamer.LastRunAt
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

app.MapGet("/api/queue", (string? status, string? fileType, string? sort, int? limit, int? page, int? pageSize) =>
{
    // 不带 page/pageSize 时保持旧的数组返回，兼容已有调用。
    if (page == null && pageSize == null)
    {
        var legacy = runtime.Queue.Query(status, limit ?? 200, 0, fileType, sort);
        return Results.Json(legacy, JsonFile.Options);
    }

    var size = Math.Clamp(pageSize ?? limit ?? 20, 1, 200);
    var total = runtime.Queue.Count(status, fileType);
    var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size));
    var current = Math.Clamp(page ?? 1, 1, totalPages);
    var items = runtime.Queue.Query(status, size, (current - 1) * size, fileType, sort);
    var typeCounts = runtime.Queue.TypeBreakdown(status);

    return Results.Json(new
    {
        items,
        total,
        page = current,
        pageSize = size,
        totalPages,
        typeCounts
    }, JsonFile.Options);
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
        applied = "hot",
        restartRequired = false,
        restartKind = (string?)null,
        restartReasons = Array.Empty<string>(),
        config = BuildConfigView(runtime.Config)
    }, JsonFile.Options);
});

app.MapPost("/api/config/reset", () =>
{
    var rescanned = runtime.ResetToDefaults();
    return Results.Json(new
    {
        ok = true,
        message = rescanned
            ? "已恢复默认设置（保留 OpenList 连接与根路径，删除开关已关闭），已请求重新扫描"
            : "已恢复默认设置（保留 OpenList 连接与根路径，删除开关已关闭），已请求重算队列",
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
        count = keywords.Count,
        applied = "hot",
        restartRequired = false,
        restartKind = (string?)null,
        restartReasons = Array.Empty<string>()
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

app.MapGet("/api/extensions", () =>
{
    var rules = ReadExtensionRules(runtime.ExtensionsPath, runtime);
    return Results.Json(new
    {
        rules,
        archiveMaxFileSizeMb = runtime.Config.Safety.ArchiveMaxFileSizeMb
    }, JsonFile.Options);
});

app.MapPost("/api/extensions", (ExtensionsRequest req) =>
{
    if (req.Rules == null)
        return Results.Json(new { ok = false, message = "缺少 rules 字段" }, JsonFile.Options);

    var rules = NormalizeExtensionRules(req.Rules, out var error);
    if (error != null)
        return Results.Json(new { ok = false, message = error }, JsonFile.Options);

    var path = runtime.ExtensionsPath;
    var dir = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    var tmp = path + ".tmp";
    var lines = new List<string>
    {
        "# OpenList 扩展名规则",
        "# 格式: 扩展名|1 删除 / 0 不处理 / 2 保护|说明"
    };
    lines.AddRange(rules.Select(r => $"{r.Ext}|{ModeToFlag(r.Mode)}|{r.Note}"));
    File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
    File.Move(tmp, path, true);

    if (req.ArchiveMaxFileSizeMb is long limit)
        runtime.SetArchiveLimit(limit);
    else
    {
        runtime.Rules.Reload();
        runtime.Status.RequestReview();
    }

    return Results.Json(new
    {
        ok = true,
        message = "扩展名规则已保存，已重新加载并重算队列",
        applied = "hot",
        restartRequired = false,
        restartKind = (string?)null,
        restartReasons = Array.Empty<string>(),
        rules,
        archiveMaxFileSizeMb = runtime.Config.Safety.ArchiveMaxFileSizeMb
    }, JsonFile.Options);
});

app.MapGet("/api/rename/preview", (int? limit) =>
{
    var items = runtime.Renamer.Preview(limit ?? 30)
        .Select(c => new { path = c.Path, oldName = c.OldName, newName = c.NewName, size = c.Size })
        .ToList();
    return Results.Json(new
    {
        minSizeMb = runtime.Config.Safety.RenameMinSizeMb,
        count = items.Count,
        items
    }, JsonFile.Options);
});

app.MapGet("/api/rename/queue", (int? page, int? pageSize) =>
{
    var size = Math.Clamp(pageSize ?? 20, 1, 200);
    var (slice, total) = runtime.Renamer.QueryQueue(page ?? 1, size);
    var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size));
    var current = Math.Clamp(page ?? 1, 1, totalPages);
    var items = slice.Select(c => new { path = c.Path, oldName = c.OldName, newName = c.NewName, size = c.Size }).ToList();
    return Results.Json(new
    {
        items,
        total,
        page = current,
        pageSize = size,
        totalPages,
        minSizeMb = runtime.Config.Safety.RenameMinSizeMb
    }, JsonFile.Options);
});

app.MapPost("/api/rename/ignore", (QueueSkipRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.Path))
        return Results.Json(new { ok = false, message = "缺少 path" }, JsonFile.Options);

    var ok = runtime.IgnoreRenamePath(req.Path.Trim());
    return Results.Json(new
    {
        ok,
        message = ok ? "已从待改名队列忽略该文件" : "该文件已在忽略列表或路径无效"
    }, JsonFile.Options);
});

app.MapPost("/api/rename", async (CancellationToken ct) =>
{
    var result = await runtime.Renamer.RunAsync(ct);
    return Results.Json(new
    {
        ok = true,
        renamed = result.Renamed,
        skipped = result.Skipped,
        failed = result.Failed,
        messages = result.Messages,
        message = $"净化完成：成功 {result.Renamed} 项，失败 {result.Failed} 项"
    }, JsonFile.Options);
});

app.MapPost("/api/rename/test", (RenameTestRequest req) =>
{
    var sample = (req.SampleName ?? "").Trim();
    if (string.IsNullOrEmpty(sample))
        return Results.Json(new { ok = false, message = "请输入测试文件名" }, JsonFile.Options);

    var rules = req.CustomRules ?? runtime.Config.Safety.RenameCustomRules;
    if (!NameCleaner.ValidateCustomRules(rules, out var error))
        return Results.Json(new { ok = false, message = error }, JsonFile.Options);

    var useBuiltin = req.UseBuiltinRules ?? runtime.Config.Safety.RenameUseBuiltinRules;
    var removeBrackets = req.RemoveBracketCodes ?? runtime.Config.Safety.RenameRemoveBracketCodes;
    var cleaned = NameCleaner.Clean(sample, removeBrackets, rules, useBuiltin);
    return Results.Json(new
    {
        ok = true,
        oldName = sample,
        newName = cleaned,
        changed = !string.Equals(sample, cleaned, StringComparison.Ordinal)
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

app.MapPost("/api/queue/clear-done", () =>
{
    var removed = runtime.Queue.ClearDone();
    if (removed.Count > 0)
        runtime.Index.EvictMany(removed);
    return Results.Json(new
    {
        ok = true,
        cleared = removed.Count,
        message = removed.Count > 0 ? $"已清空 {removed.Count} 条已删除记录" : "没有可清空的已删除记录"
    }, JsonFile.Options);
});

app.MapGet("/api/fs/stream", async (HttpContext ctx, string? path, bool? download, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(path))
        return Results.Json(new { ok = false, message = "缺少 path" }, JsonFile.Options, statusCode: StatusCodes.Status400BadRequest);

    var normalized = AppConfig.NormalizePath(path);
    if (!runtime.Manual.IsUnderAnyRoot(normalized, runtime.Config.OpenList.RootPaths))
        return Results.Json(new { ok = false, message = "路径不在配置的根路径内" }, JsonFile.Options, statusCode: StatusCodes.Status403Forbidden);

    var clientUa = ctx.Request.Headers.TryGetValue("User-Agent", out var reqUa) && !string.IsNullOrWhiteSpace(reqUa)
        ? reqUa.ToString()
        : "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";
    var cacheKey = $"{normalized}|{clientUa}";

    async Task<(OpenListFileMeta Meta, bool FromCache)> ResolveMetaAsync(bool forceRefresh)
    {
        var now = DateTimeOffset.UtcNow;
        if (!forceRefresh && fileMetaCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now)
            return (cached.Meta, true);

        var fresh = await runtime.Client.GetFileMetaAsync(normalized, ct, clientUa).ConfigureAwait(false);
        if (fileMetaCache.Count > 200)
        {
            foreach (var kv in fileMetaCache)
            {
                if (kv.Value.ExpiresAt <= now)
                    fileMetaCache.TryRemove(kv.Key, out _);
            }
        }
        fileMetaCache[cacheKey] = (fresh, now.AddMinutes(3));
        return (fresh, false);
    }

    OpenListFileMeta meta;
    bool fromCache;
    try
    {
        (meta, fromCache) = await ResolveMetaAsync(forceRefresh: false).ConfigureAwait(false);
    }
    catch (OpenListApiException ex)
    {
        return Results.Json(new { ok = false, message = ex.Message }, JsonFile.Options,
            statusCode: ex.Code is >= 400 and < 600 ? ex.Code : StatusCodes.Status502BadGateway);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Json(new { ok = false, message = ex.Message }, JsonFile.Options, statusCode: StatusCodes.Status502BadGateway);
    }

    List<(string Url, bool IsProxy)> BuildCandidateUrls(OpenListFileMeta m)
    {
        var list = new List<(string Url, bool IsProxy)>();
        var baseUrl = runtime.Client.BaseUrl;

        if (!string.IsNullOrWhiteSpace(m.RawUrl))
        {
            var rawUrl = m.RawUrl.StartsWith('/') && !string.IsNullOrWhiteSpace(baseUrl)
                ? baseUrl + m.RawUrl
                : m.RawUrl;
            if (Uri.TryCreate(rawUrl, UriKind.Absolute, out _))
                list.Add((rawUrl, false));
        }

        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            var encoded = string.Join('/', normalized.TrimStart('/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
            var proxyUrl = $"{baseUrl}/p/{encoded}";
            if (!string.IsNullOrWhiteSpace(m.Sign))
                proxyUrl += $"?sign={Uri.EscapeDataString(m.Sign)}";
            if (!list.Any(x => string.Equals(x.Url, proxyUrl, StringComparison.Ordinal)))
                list.Add((proxyUrl, true));
        }

        if (list.Count == 0)
            throw new InvalidOperationException("openlist.url 未配置且未返回有效直链");
        return list;
    }

    HttpRequestMessage BuildUpstreamRequest(string targetUrl, OpenListFileMeta m, bool isProxy)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, targetUrl);
        if (ctx.Request.Headers.TryGetValue("Range", out var rangeVal) && !string.IsNullOrWhiteSpace(rangeVal))
            req.Headers.TryAddWithoutValidation("Range", rangeVal.ToArray());
        if (ctx.Request.Headers.TryGetValue("If-Range", out var ifRangeVal) && !string.IsNullOrWhiteSpace(ifRangeVal))
            req.Headers.TryAddWithoutValidation("If-Range", ifRangeVal.ToArray());

        var hasUa = false;
        if (isProxy)
        {
            var token = runtime.Client.CurrentToken;
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.TryAddWithoutValidation("Authorization", token);
        }
        else
        {
            foreach (var kv in m.Headers)
            {
                if (string.Equals(kv.Key, "Host", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(kv.Key, "Range", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(kv.Key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                    hasUa = true;
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }

        if (!hasUa)
            req.Headers.TryAddWithoutValidation("User-Agent", clientUa);

        return req;
    }

    async Task<(HttpResponseMessage? Resp, string? LastError)> TryOpenUpstreamAsync(OpenListFileMeta m)
    {
        var errors = new List<string>();
        foreach (var (url, isProxy) in BuildCandidateUrls(m))
        {
            try
            {
                using var req = BuildUpstreamRequest(url, m, isProxy);
                var resp = await streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                    return (resp, null);
                errors.Add($"{(isProxy ? "openlist-proxy" : "raw-url")}: HTTP {(int)resp.StatusCode}");
                resp.Dispose();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"{(isProxy ? "openlist-proxy" : "raw-url")}: {ex.Message}");
            }
        }
        return (null, errors.Count > 0 ? string.Join("; ", errors) : null);
    }

    HttpResponseMessage? upstream = null;
    try
    {
        string? lastErr;
        (upstream, lastErr) = await TryOpenUpstreamAsync(meta).ConfigureAwait(false);

        if (upstream == null && fromCache)
        {
            fileMetaCache.TryRemove(cacheKey, out _);
            (meta, _) = await ResolveMetaAsync(forceRefresh: true).ConfigureAwait(false);
            (upstream, lastErr) = await TryOpenUpstreamAsync(meta).ConfigureAwait(false);
        }

        if (upstream == null)
        {
            runtime.Logger.Warn($"视频预览流读取失败: {normalized} | provider={meta.Provider} | {lastErr}");
            return Results.Json(
                new { ok = false, message = $"无法读取视频流（{lastErr ?? "上游无响应"}）" },
                JsonFile.Options,
                statusCode: StatusCodes.Status502BadGateway);
        }

        ctx.Response.StatusCode = (int)upstream.StatusCode;

        var fileName = !string.IsNullOrWhiteSpace(meta.Name) ? meta.Name : Scanner.NameOf(normalized);
        var upstreamType = upstream.Content.Headers.ContentType?.ToString();
        ctx.Response.ContentType = !string.IsNullOrWhiteSpace(upstreamType) &&
            !upstreamType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase)
            ? upstreamType
            : GuessMediaContentType(fileName);

        if (upstream.Content.Headers.ContentLength is long contentLength)
            ctx.Response.ContentLength = contentLength;

        if (upstream.Content.Headers.TryGetValues("Content-Range", out var contentRange))
            ctx.Response.Headers["Content-Range"] = contentRange.ToArray();

        ctx.Response.Headers["Accept-Ranges"] = upstream.Headers.TryGetValues("Accept-Ranges", out var acceptRanges)
            ? acceptRanges.ToArray()
            : new[] { "bytes" };

        if (upstream.Headers.ETag != null)
            ctx.Response.Headers["ETag"] = upstream.Headers.ETag.ToString();

        if (upstream.Content.Headers.LastModified is DateTimeOffset lastMod)
            ctx.Response.Headers["Last-Modified"] = lastMod.ToString("R");

        if (download == true)
            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";

        await upstream.Content.CopyToAsync(ctx.Response.Body, ct).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        // 客户端关闭或拖动进度条
    }
    catch (Exception ex) when (!ctx.Response.HasStarted)
    {
        return Results.Json(new { ok = false, message = "读取视频流失败: " + ex.Message }, JsonFile.Options,
            statusCode: StatusCodes.Status502BadGateway);
    }
    finally
    {
        upstream?.Dispose();
    }

    return Results.Empty;
});

app.MapPost("/api/auth/login", async (HttpContext ctx, LoginRequest req) =>
{
    if (!runtime.Auth.Enabled)
        return Results.Json(new { ok = true, authEnabled = false }, JsonFile.Options);

    var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    if (LoginLocked(loginFailures, ip, out var wait))
        return Results.Json(new { ok = false, message = $"尝试次数过多，请 {wait} 秒后再试" }, JsonFile.Options);

    if (!runtime.Auth.Verify(req.Username, req.Password))
    {
        LoginFailed(loginFailures, ip);
        runtime.Logger.Warn($"登录失败: {req.Username ?? "-"} from {ip}");
        return Results.Json(new { ok = false, message = "用户名或密码错误" }, JsonFile.Options);
    }

    LoginSucceeded(loginFailures, ip);
    await SignInAsync(ctx, runtime.Auth.Username, runtime.Auth.Stamp);
    runtime.Logger.Info($"登录成功: {runtime.Auth.Username} from {ip}");
    return Results.Json(new { ok = true, username = runtime.Auth.Username }, JsonFile.Options);
});

app.MapPost("/api/auth/logout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Json(new { ok = true }, JsonFile.Options);
});

app.MapGet("/api/auth/me", (HttpContext ctx) => Results.Json(new
{
    authEnabled = runtime.Auth.Enabled,
    authenticated = ctx.User.Identity?.IsAuthenticated == true,
    username = ctx.User.Identity?.Name
}, JsonFile.Options));

app.MapPost("/api/auth/password", async (HttpContext ctx, PasswordChangeRequest req) =>
{
    if (!runtime.Auth.Enabled)
        return Results.Json(new { ok = false, message = "鉴权未启用" }, JsonFile.Options);

    var error = runtime.Auth.ChangePassword(req.CurrentPassword, req.NewPassword);
    if (error != null)
        return Results.Json(new { ok = false, message = error }, JsonFile.Options);

    await SignInAsync(ctx, runtime.Auth.Username, runtime.Auth.Stamp);
    runtime.Logger.Warn($"管理员密码已修改，其他会话已失效: {runtime.Auth.Username}");
    return Results.Json(new { ok = true, message = "密码已更新，其他会话已失效" }, JsonFile.Options);
});

app.MapGet("/api/system/info", () => Results.Json(new
{
    port = 12882,
    uid = Environment.UserName,
    timezone = TimeZoneInfo.Local.Id,
    authEnabled = runtime.Auth.Enabled,
    allowRestart = AllowRestart(),
    inContainer = File.Exists("/.dockerenv"),
    version = appVersion
}, JsonFile.Options));

app.MapPost("/api/system/restart", (HttpContext ctx) =>
{
    if (!AllowRestart())
        return Results.Json(new { ok = false, message = "重启未启用（OPENLIST_ALLOW_RESTART=false）" }, JsonFile.Options);

    runtime.Logger.Warn($"收到重启请求: {ctx.User.Identity?.Name}");
    _ = Task.Run(async () =>
    {
        await Task.Delay(500);
        app.Lifetime.StopApplication();
    });
    return Results.Json(new { ok = true, message = "正在重启服务" }, JsonFile.Options);
});

static bool AllowRestart() => !string.Equals(
    Environment.GetEnvironmentVariable("OPENLIST_ALLOW_RESTART"), "false",
    StringComparison.OrdinalIgnoreCase);

static bool LoginLocked(ConcurrentDictionary<string, LoginThrottle> map, string ip, out int seconds)
{
    seconds = 0;
    if (!map.TryGetValue(ip, out var entry)) return false;
    if (entry.LockUntil <= DateTimeOffset.UtcNow) return false;
    seconds = (int)Math.Ceiling((entry.LockUntil - DateTimeOffset.UtcNow).TotalSeconds);
    return true;
}

static void LoginFailed(ConcurrentDictionary<string, LoginThrottle> map, string ip)
{
    map.AddOrUpdate(ip,
        _ => new LoginThrottle { Count = 1 },
        (_, old) =>
        {
            old.Count++;
            if (old.Count >= 5) old.LockUntil = DateTimeOffset.UtcNow.AddMinutes(5);
            return old;
        });
}

static void LoginSucceeded(ConcurrentDictionary<string, LoginThrottle> map, string ip) =>
    map.TryRemove(ip, out _);

static Task SignInAsync(HttpContext ctx, string username, string stamp) =>
    ctx.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.Name, username),
            new Claim("olc_stamp", stamp)
        }, CookieAuthenticationDefaults.AuthenticationScheme)),
        new AuthenticationProperties
        {
            IsPersistent = true,
            ExpiresUtc = DateTimeOffset.UtcNow.AddDays(7)
        });

static List<ExtensionRule> ReadExtensionRules(string path, AppRuntime runtime)
{
    if (!File.Exists(path))
    {
        return runtime.Rules.AdExtensions.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .Select(x => new ExtensionRule { Ext = x, Mode = "delete", Note = "" })
            .Concat(runtime.Rules.ProtectedExtensions.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .Select(x => new ExtensionRule { Ext = x, Mode = "protect", Note = "" }))
            .ToList();
    }

    var list = new List<ExtensionRule>();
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

        list.Add(new ExtensionRule
        {
            Ext = ext,
            Mode = flag == 2 ? "protect" : flag == 0 ? "off" : "delete",
            Note = parts.Length >= 3 ? parts[2].Trim() : ""
        });
    }
    return list;
}

static List<ExtensionRule> NormalizeExtensionRules(List<ExtensionRuleDto> input, out string? error)
{
    error = null;
    var result = new List<ExtensionRule>();
    var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    foreach (var raw in input)
    {
        var ext = (raw.Ext ?? "").Trim().ToLowerInvariant();
        if (ext.Length == 0) continue;
        if (!ext.StartsWith('.')) ext = "." + ext;
        if (!Regex.IsMatch(ext, @"^\.[a-z0-9][a-z0-9._+-]{0,19}$"))
        {
            error = $"扩展名格式不正确：{raw.Ext}";
            return result;
        }

        var mode = (raw.Mode ?? "delete").Trim().ToLowerInvariant();
        mode = mode switch
        {
            "1" => "delete",
            "0" => "off",
            "2" => "protect",
            _ => mode
        };
        if (mode != "delete" && mode != "off" && mode != "protect")
        {
            error = $"扩展名 {ext} 的状态不正确：{raw.Mode}";
            return result;
        }

        var note = (raw.Note ?? "").Trim();
        if (note.Length > 80) note = note[..80];
        note = note.Replace("|", "/").Replace("\r", " ").Replace("\n", " ");

        var rule = new ExtensionRule { Ext = ext, Mode = mode, Note = note };
        if (index.TryGetValue(ext, out var existing))
            result[existing] = rule;
        else
        {
            index[ext] = result.Count;
            result.Add(rule);
        }

        if (result.Count > 500)
        {
            error = "扩展名数量不能超过 500 条";
            return result;
        }
    }

    if (result.Count == 0) error = "至少需要一个扩展名";
    return result;
}

static int ModeToFlag(string mode) => mode switch
{
    "off" => 0,
    "protect" => 2,
    _ => 1
};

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
    if (req.RenameLargeFiles is bool renameLarge) target.Safety.RenameLargeFiles = renameLarge;
    if (req.RenameMinSizeMb is long renameMb) target.Safety.RenameMinSizeMb = renameMb;
    if (req.RenameRemoveBracketCodes is bool renameBrackets) target.Safety.RenameRemoveBracketCodes = renameBrackets;
    if (req.RenameUseBuiltinRules is bool renameBuiltin) target.Safety.RenameUseBuiltinRules = renameBuiltin;
    if (req.RenameCustomRules != null)
    {
        if (!NameCleaner.ValidateCustomRules(req.RenameCustomRules, out var ruleErr))
            return ruleErr;
        target.Safety.RenameCustomRules = req.RenameCustomRules.ToList();
    }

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

static string GuessMediaContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
{
    ".mp4" or ".m4v" => "video/mp4",
    ".mkv" => "video/x-matroska",
    ".webm" => "video/webm",
    ".mov" => "video/quicktime",
    ".ts" or ".m2ts" => "video/mp2t",
    ".avi" => "video/x-msvideo",
    ".flv" => "video/x-flv",
    ".wmv" => "video/x-ms-wmv",
    ".mpg" or ".mpeg" => "video/mpeg",
    _ => "application/octet-stream"
};

app.Run();

public sealed class LoginThrottle
{
    public int Count { get; set; }
    public DateTimeOffset LockUntil { get; set; }
}

public sealed class ExtensionRule
{
    public string Ext { get; set; } = "";
    public string Mode { get; set; } = "delete";
    public string Note { get; set; } = "";
}
