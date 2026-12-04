using System.Security.Cryptography;
using System.Text;

namespace OpenList.Core.Auth;

/// <summary>
/// 单管理员账号：PBKDF2-SHA256 哈希、随机盐、密码变更后使旧会话失效。
/// </summary>
public sealed class AuthService
{
    private const int Iterations = 210_000;
    private const int HashBytes = 32;
    private const int SaltBytes = 16;

    private readonly string _path;
    private readonly AppLogger _log;
    private readonly object _sync = new();
    private AuthRecord _record;

    public bool Enabled { get; }

    public string Username { get { lock (_sync) return _record.Username; } }
    public string Stamp { get { lock (_sync) return _record.Stamp; } }

    public AuthService(DataPaths paths, AppLogger log)
    {
        _path = paths.AuthFile;
        _log = log;
        Enabled = !string.Equals(
            Environment.GetEnvironmentVariable("OPENLIST_AUTH_ENABLED"), "false",
            StringComparison.OrdinalIgnoreCase);
        _record = LoadOrCreate();
    }

    private AuthRecord LoadOrCreate()
    {
        var record = JsonFile.Load<AuthRecord>(_path);
        if (record != null && !string.IsNullOrEmpty(record.Username) && !string.IsNullOrEmpty(record.Hash))
            return record;

        var user = Environment.GetEnvironmentVariable("OPENLIST_ADMIN_USER");
        if (string.IsNullOrWhiteSpace(user)) user = "admin";

        var password = Environment.GetEnvironmentVariable("OPENLIST_ADMIN_PASSWORD");
        var usingDefault = string.IsNullOrWhiteSpace(password);
        if (usingDefault) password = "admin";
        password ??= "admin";

        var created = Create(user.Trim(), password);
        Save(created);
        if (usingDefault)
            _log.Warn($"已使用默认管理员账号：{created.Username} / admin（请登录后在「设置 → 安全」修改密码）");
        else
            _log.Info($"已初始化管理员账号：{created.Username}");
        return created;
    }

    public bool Verify(string? username, string? password)
    {
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password)) return false;
        lock (_sync)
        {
            if (!string.Equals(username, _record.Username, StringComparison.Ordinal)) return false;
            return VerifyUnlocked(password);
        }
    }

    /// <summary>成功返回 null，失败返回错误信息。</summary>
    public string? ChangePassword(string? current, string? next)
    {
        if (string.IsNullOrWhiteSpace(next) || next.Length < 8)
            return "新密码至少 8 个字符";
        lock (_sync)
        {
            if (!VerifyUnlocked(current)) return "当前密码不正确";
            var updated = Create(_record.Username, next);
            _record = updated;
            Save(updated);
            _log.Info("管理员密码已更新");
            return null;
        }
    }

    private bool VerifyUnlocked(string? password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        var salt = Convert.FromBase64String(_record.Salt);
        var expected = Convert.FromBase64String(_record.Hash);
        var actual = Hash(password, salt, _record.Iterations);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static AuthRecord Create(string username, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        return new AuthRecord
        {
            Username = username,
            Salt = Convert.ToBase64String(salt),
            Hash = Convert.ToBase64String(Hash(password, salt, Iterations)),
            Iterations = Iterations,
            Stamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
            UpdatedAt = DateTimeOffset.Now
        };
    }

    private static byte[] Hash(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, iterations,
            HashAlgorithmName.SHA256, HashBytes);

    private void Save(AuthRecord record)
    {
        JsonFile.Save(_path, record);
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // 不支持 Unix 权限的文件系统忽略。
        }
    }
}

public sealed class AuthRecord
{
    public string Username { get; set; } = "admin";
    public string Salt { get; set; } = "";
    public string Hash { get; set; } = "";
    public int Iterations { get; set; } = 210_000;
    public string Stamp { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}
