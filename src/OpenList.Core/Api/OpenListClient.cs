using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OpenList.Core.Models;

namespace OpenList.Core.Api;

public enum RiskLevel { Soft, Medium, Hard }

public sealed class RiskControlException : Exception
{
    public RiskLevel Level { get; }
    public TimeSpan SuggestedCooldown { get; }

    /// <summary>990019 异步锁：上一批删除还没处理完，适合短等待后重试，而不是长冷却。</summary>
    public bool AsyncLock { get; }

    public RiskControlException(RiskLevel level, string message, TimeSpan suggestedCooldown, bool asyncLock = false)
        : base(message)
    {
        Level = level;
        SuggestedCooldown = suggestedCooldown;
        AsyncLock = asyncLock;
    }
}

public sealed class OpenListApiException : Exception
{
    public int Code { get; }
    public string ApiPath { get; }

    public OpenListApiException(string apiPath, int code, string message)
        : base($"OpenList API {apiPath} 返回 {code}: {message}")
    {
        ApiPath = apiPath;
        Code = code;
    }
}

/// <summary>写请求超时。服务端可能仍在执行，调用方应先核对实际结果再决定是否重试。</summary>
public sealed class OpenListTimeoutException : Exception
{
    public OpenListTimeoutException(string message) : base(message) { }
}

internal sealed class AuthExpiredException : Exception
{
}

public sealed record OpenListFileMeta(
    string Name,
    long Size,
    string RawUrl,
    string Sign,
    string Provider,
    IReadOnlyDictionary<string, string> Headers);

public sealed class OpenListClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly AppConfig _config;
    private readonly AppLogger _log;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private string? _token;
    private DateTimeOffset _lastRequestAt = DateTimeOffset.MinValue;

    public OpenListClient(AppConfig config, AppLogger log)
    {
        _config = config;
        _log = log;
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler)
        {
            // 单请求超时在 SendOnceAsync 里按读/写分别控制。
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public string BaseUrl => (_config.OpenList.Url ?? "").TrimEnd('/');

    public string? CurrentToken => _token;

    /// <summary>丢弃当前 token，下一次请求会重新登录。地址/账号/密码变更后调用。</summary>
    public void ResetAuth()
    {
        _token = null;
    }

    public async Task LoginAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("openlist.url 未配置");

        var body = new
        {
            username = _config.OpenList.Username,
            password = _config.OpenList.Password
        };

        JsonElement root;
        try
        {
            root = await SendOnceAsync("/api/auth/login", body, auth: false, write: false, ct)
                .ConfigureAwait(false);
        }
        catch (AuthExpiredException)
        {
            throw new InvalidOperationException("OpenList 登录失败：用户名或密码错误");
        }
        catch (OpenListApiException ex) when (ex.Code == 401)
        {
            throw new InvalidOperationException("OpenList 登录失败：用户名或密码错误");
        }

        if (!root.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("token", out var tokenEl) ||
            string.IsNullOrWhiteSpace(tokenEl.GetString()))
        {
            throw new OpenListApiException("/api/auth/login", 200, "登录响应中没有 token");
        }

        _token = tokenEl.GetString();
        _log.Info($"OpenList 登录成功: {BaseUrl}");
    }

    public async Task<List<FsItem>> ListDirectoryAsync(string path, CancellationToken ct)
    {
        const int perPage = 200;
        var result = new List<FsItem>();

        for (var page = 1; page <= 100; page++)
        {
            var body = new
            {
                path,
                password = "",
                page,
                per_page = perPage,
                refresh = false
            };

            var root = await PostAsync("/api/fs/list", body, auth: true, write: false, ct)
                .ConfigureAwait(false);

            if (!root.TryGetProperty("data", out var data) || data.ValueKind == JsonValueKind.Null)
                break;

            var total = data.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number
                ? t.GetInt32()
                : 0;

            var pageCount = 0;
            if (data.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in content.EnumerateArray())
                {
                    pageCount++;
                    var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (string.IsNullOrEmpty(name)) continue;

                    var isDir = item.TryGetProperty("is_dir", out var d) && d.ValueKind == JsonValueKind.True;
                    long size = 0;
                    if (item.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number)
                        size = s.GetInt64();

                    DateTimeOffset? modified = null;
                    if (item.TryGetProperty("modified", out var m) &&
                        m.ValueKind == JsonValueKind.String &&
                        DateTimeOffset.TryParse(m.GetString(), out var dt))
                    {
                        modified = dt;
                    }

                    result.Add(new FsItem
                    {
                        Name = name,
                        Path = Combine(path, name),
                        Parent = path,
                        IsDir = isDir,
                        Size = size,
                        Modified = modified
                    });
                }
            }

            if (pageCount == 0) break;
            if (total > 0)
            {
                // 某些 OpenList 版本会把 per_page 限制到 100，不能只看 pageCount < perPage。
                if (result.Count >= total) break;
            }
            else if (pageCount < perPage)
            {
                break;
            }
        }

        return result;
    }

    public async Task RemoveAsync(string dir, IReadOnlyList<string> names, CancellationToken ct)
    {
        if (names.Count == 0) return;
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Contains('\\'))
                throw new ArgumentException($"非法的待删除文件名: {name}", nameof(names));
        }

        var body = new { dir, names };
        await PostAsync("/api/fs/remove", body, auth: true, write: true, ct).ConfigureAwait(false);
    }

    public async Task<JsonElement> GetAsync(string path, CancellationToken ct, string? userAgent = null)
    {
        var body = new { path, password = "" };
        return await PostAsync("/api/fs/get", body, auth: true, write: false, ct, userAgent).ConfigureAwait(false);
    }

    public async Task<OpenListFileMeta> GetFileMetaAsync(string path, CancellationToken ct, string? userAgent = null)
    {
        var root = await GetAsync(path, ct, userAgent).ConfigureAwait(false);
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new OpenListApiException("/api/fs/get", 404, "未找到文件信息");

        var name = data.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString() ?? ""
            : "";
        long size = 0;
        if (data.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number)
            size = s.GetInt64();
        var rawUrl = data.TryGetProperty("raw_url", out var r) && r.ValueKind == JsonValueKind.String
            ? r.GetString() ?? ""
            : "";
        var sign = data.TryGetProperty("sign", out var sg) && sg.ValueKind == JsonValueKind.String
            ? sg.GetString() ?? ""
            : "";
        var provider = data.TryGetProperty("provider", out var pv) && pv.ValueKind == JsonValueKind.String
            ? pv.GetString() ?? ""
            : "";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (data.TryGetProperty("header", out var headerEl) && headerEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in headerEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    var val = prop.Value.GetString();
                    if (!string.IsNullOrEmpty(val)) headers[prop.Name] = val;
                }
                else if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    var values = prop.Value.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString())
                        .Where(x => !string.IsNullOrEmpty(x))
                        .ToList();
                    if (values.Count > 0) headers[prop.Name] = string.Join(", ", values);
                }
            }
        }

        return new OpenListFileMeta(name, size, rawUrl, sign, provider, headers);
    }

    /// <summary>重命名文件或目录。path 是完整旧路径，newName 是新名字（不含父目录）。</summary>
    public async Task RenameAsync(string path, string newName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("重命名路径不能为空", nameof(path));
        if (string.IsNullOrWhiteSpace(newName) ||
            newName.Contains('/') || newName.Contains('\\'))
            throw new ArgumentException($"非法的重命名目标: {newName}", nameof(newName));

        var body = new { path, name = newName };
        await PostAsync("/api/fs/rename", body, auth: true, write: true, ct).ConfigureAwait(false);
    }

    public static string Combine(string dir, string name)
    {
        if (dir == "/") return "/" + name;
        return dir.TrimEnd('/') + "/" + name;
    }

    private async Task<JsonElement> PostAsync(string apiPath, object body, bool auth, bool write, CancellationToken ct, string? userAgent = null)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (auth && string.IsNullOrEmpty(_token))
                await LoginAsync(ct).ConfigureAwait(false);

            try
            {
                var root = await SendOnceAsync(apiPath, body, auth, write, ct, userAgent).ConfigureAwait(false);
                return root;
            }
            catch (AuthExpiredException)
            {
                _token = null;
                if (attempt >= 1) throw new InvalidOperationException("OpenList 登录状态反复失效，请检查账号密码");
                continue;
            }
        }

        throw new InvalidOperationException("OpenList 请求重试次数已用尽");
    }

    private async Task<JsonElement> SendOnceAsync(
        string apiPath, object body, bool auth, bool write, CancellationToken ct, string? userAgent = null)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await WaitRequestTurnAsync(write, ct).ConfigureAwait(false);

            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + apiPath);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.ConnectionClose = false;
            if (!string.IsNullOrWhiteSpace(userAgent))
                req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            if (auth)
            {
                if (string.IsNullOrEmpty(_token)) throw new AuthExpiredException();
                req.Headers.TryAddWithoutValidation("Authorization", _token);
            }

            var json = JsonSerializer.Serialize(body, JsonFile.Options);
            req.Content = new StringContent(json, new UTF8Encoding(false), "application/json");
            req.Content.Headers.ContentType!.CharSet = "utf-8";

            HttpResponseMessage? resp = null;
            string text;
            var timeout = TimeSpan.FromSeconds(write
                ? Math.Max(_config.OpenList.RequestTimeoutSeconds, 120)
                : _config.OpenList.RequestTimeoutSeconds);
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestCts.CancelAfter(timeout);
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, requestCts.Token)
                    .ConfigureAwait(false);
                text = await resp.Content.ReadAsStringAsync(requestCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (write)
                {
                    // 删除类请求超时：服务端可能仍在处理，直接交给调用方核对，不再盲目重试。
                    _log.Warn($"OpenList 写请求超时: {apiPath}（服务端可能仍在执行）");
                    throw new OpenListTimeoutException($"OpenList 写请求超时: {apiPath}");
                }
                _log.Warn($"OpenList 请求超时: {apiPath}，第 {attempt + 1} 次");
                await Task.Delay(TimeSpan.FromSeconds(2 + attempt * 3), ct).ConfigureAwait(false);
                continue;
            }
            catch (HttpRequestException ex)
            {
                _log.Warn($"OpenList 网络错误: {apiPath} | {ex.Message}，第 {attempt + 1} 次");
                await Task.Delay(TimeSpan.FromSeconds(2 + attempt * 3), ct).ConfigureAwait(false);
                continue;
            }
            finally
            {
                resp?.Dispose();
            }

            var status = (int)resp.StatusCode;
            if (status == 429)
            {
                throw new RiskControlException(RiskLevel.Medium,
                    $"HTTP 429 请求过多: {Trim(text)}", TimeSpan.FromMinutes(30));
            }
            if (status == 405 || status == 403 || status == 451)
            {
                throw new RiskControlException(RiskLevel.Hard,
                    $"HTTP {status} 被拒绝: {Trim(text)}", TimeSpan.FromHours(6));
            }
            if (status == 401)
                throw new AuthExpiredException();
            if (status >= 500 && attempt < 2)
            {
                _log.Warn($"OpenList HTTP {status}: {apiPath}，准备重试");
                await Task.Delay(TimeSpan.FromSeconds(3 + attempt * 4), ct).ConfigureAwait(false);
                continue;
            }
            if (status < 200 || status >= 300)
            {
                throw new OpenListApiException(apiPath, status, Trim(text));
            }

            if (string.IsNullOrWhiteSpace(text))
                throw new OpenListApiException(apiPath, status, "空响应");

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                throw new OpenListApiException(apiPath, status, "响应不是 JSON: " + Trim(text));
            }

            using (doc)
            {
                var root = doc.RootElement.Clone();
                var code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number
                    ? c.GetInt32()
                    : 200;
                var message = root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String
                    ? msg.GetString() ?? ""
                    : "";

                if (code == 401)
                    throw new AuthExpiredException();

                if (code == 990019)
                {
                    throw new RiskControlException(RiskLevel.Soft,
                        "OpenList/115 返回 990019 异步锁", TimeSpan.FromMinutes(5), asyncLock: true);
                }

                if (code != 200)
                {
                    // 990019 是 115 的异步锁（上一批还没处理完），不是真正风控，
                    // 只做短冷却，避免一次误判停 30 分钟。
                    if (message.Contains("990019", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new RiskControlException(RiskLevel.Soft,
                            $"OpenList/115 返回 990019 异步锁: {message}", TimeSpan.FromMinutes(5),
                            asyncLock: true);
                    }
                    if (ContainsRiskWords(message))
                    {
                        var level = message.Contains("访问已达上限", StringComparison.OrdinalIgnoreCase)
                            ? RiskLevel.Hard : RiskLevel.Medium;
                        throw new RiskControlException(level,
                            $"API {apiPath} 风控: {code} {message}",
                            level == RiskLevel.Hard ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(30));
                    }
                    throw new OpenListApiException(apiPath, code, message);
                }

                if (ContainsRiskWords(message))
                {
                    throw new RiskControlException(RiskLevel.Medium,
                        $"响应包含风控提示: {message}", TimeSpan.FromMinutes(15));
                }

                return root;
            }
        }

        throw new InvalidOperationException($"OpenList 请求失败: {apiPath}");
    }

    private async Task WaitRequestTurnAsync(bool write, CancellationToken ct)
    {
        await _requestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var intervalMs = Math.Max(_config.OpenList.MinRequestIntervalMs, write ? 1200 : 800);
            var nextAllowed = _lastRequestAt.AddMilliseconds(intervalMs);
            var delay = nextAllowed - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, ct).ConfigureAwait(false);
            _lastRequestAt = DateTimeOffset.UtcNow;
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private static bool ContainsRiskWords(string message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        return message.Contains("990019", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("风控", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("访问已达上限", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("blocked", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("too many requests", StringComparison.OrdinalIgnoreCase);
    }

    private static string Trim(string text)
    {
        text = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return text.Length <= 300 ? text : text[..300];
    }

    public void Dispose()
    {
        _http.Dispose();
        _requestGate.Dispose();
    }
}
