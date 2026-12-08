using System.Text.RegularExpressions;

namespace OpenList.Core.Rules;

/// <summary>
/// 文件名净化：移除广告域名、@、前缀符号和可选的纯英文推广码，保留扩展名。
/// 只做重命名，不删除文件。
/// </summary>
public static class NameCleaner
{
    private static readonly Regex DomainRegex = new(
        @"(?i)(?<![a-z0-9\-])(?:[a-z0-9][a-z0-9\-]{1,62}\.)+(?:com|net|org|cc|vip|la|xyz|top|pw|icu|shop|site|club|online|live|fun|space|website|store|app|link|ink|wang)(?![a-z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AtSignRegex = new(@"\s*@\s*", RegexOptions.Compiled);

    private static readonly Regex LeadingJunkRegex = new(
        "^[\\s@\\-_.·|•●○◆◇■□▶►⚫⚪\uFE0F\uD83D\uDD1E]+",
        RegexOptions.Compiled);

    private static readonly Regex TrailingJunkRegex = new(
        "[\\s@\\-_.·|]+$",
        RegexOptions.Compiled);

    private static readonly Regex BracketCodeRegex = new(
        "【[A-Za-z0-9._\\-]{4,}】",
        RegexOptions.Compiled);

    private static readonly Regex MultiSpaceRegex = new(@"\s{2,}", RegexOptions.Compiled);

    public static string Clean(string fileName, bool removeBracketCodes) =>
        Clean(fileName, removeBracketCodes, null, useBuiltinRules: true);

    public static string Clean(
        string fileName,
        bool removeBracketCodes,
        IReadOnlyList<string>? customRules,
        bool useBuiltinRules = true)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return fileName;

        var ext = Path.GetExtension(fileName);
        var stem = ext.Length > 0 ? fileName[..^ext.Length] : fileName;
        var changed = false;

        if (customRules != null)
        {
            foreach (var raw in customRules)
            {
                var rule = (raw ?? "").Trim();
                if (rule.Length == 0 || rule.StartsWith('#')) continue;

                if (rule.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
                {
                    var body = rule["regex:".Length..];
                    var sep = body.IndexOf("=>", StringComparison.Ordinal);
                    var pattern = (sep >= 0 ? body[..sep] : body).Trim();
                    var replacement = sep >= 0 ? body[(sep + 2)..] : "";
                    if (pattern.Length == 0) continue;
                    try
                    {
                        var next = Regex.Replace(
                            stem,
                            pattern,
                            replacement,
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                            TimeSpan.FromMilliseconds(100));
                        if (!string.Equals(next, stem, StringComparison.Ordinal))
                        {
                            stem = next;
                            changed = true;
                        }
                    }
                    catch (ArgumentException) { }
                    catch (RegexMatchTimeoutException) { }
                    continue;
                }

                var arrow = rule.IndexOf("=>", StringComparison.Ordinal);
                if (arrow >= 0)
                {
                    var from = rule[..arrow];
                    var to = rule[(arrow + 2)..];
                    if (from.Length > 0 && stem.Contains(from, StringComparison.OrdinalIgnoreCase))
                    {
                        stem = stem.Replace(from, to, StringComparison.OrdinalIgnoreCase);
                        changed = true;
                    }
                    continue;
                }

                if (stem.Contains(rule, StringComparison.OrdinalIgnoreCase))
                {
                    stem = stem.Replace(rule, " ", StringComparison.OrdinalIgnoreCase);
                    changed = true;
                }
            }
        }

        if (useBuiltinRules)
        {
            if (DomainRegex.IsMatch(stem))
            {
                stem = DomainRegex.Replace(stem, " ");
                changed = true;
            }

            if (stem.Contains('@'))
            {
                stem = AtSignRegex.Replace(stem, " ");
                changed = true;
            }
        }

        if (removeBracketCodes && BracketCodeRegex.IsMatch(stem))
        {
            stem = BracketCodeRegex.Replace(stem, " ");
            changed = true;
        }

        if (useBuiltinRules && LeadingJunkRegex.IsMatch(stem))
        {
            stem = LeadingJunkRegex.Replace(stem, "");
            changed = true;
        }

        // 没有命中任何规则时，不要仅因为空格/结尾符号就改名。
        if (!changed) return fileName;

        if (useBuiltinRules)
            stem = LeadingJunkRegex.Replace(stem, "");
        stem = TrailingJunkRegex.Replace(stem, "");
        stem = MultiSpaceRegex.Replace(stem, " ").Trim();

        if (stem.Length < 2) return fileName;

        var result = stem + ext;
        if (result == fileName || result.Length > 240) return fileName;
        return result;
    }

    public static bool ValidateCustomRules(IEnumerable<string>? rules, out string? error)
    {
        error = null;
        if (rules == null) return true;
        var count = 0;
        foreach (var raw in rules)
        {
            var rule = (raw ?? "").Trim();
            if (rule.Length == 0 || rule.StartsWith('#')) continue;
            count++;
            if (count > 500)
            {
                error = "自定义净化规则最多 500 条";
                return false;
            }
            if (rule.Length > 200)
            {
                error = "单条净化规则过长（最多 200 字符）：" + rule[..20] + "...";
                return false;
            }
            if (rule.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            {
                var body = rule["regex:".Length..];
                var sep = body.IndexOf("=>", StringComparison.Ordinal);
                var pattern = (sep >= 0 ? body[..sep] : body).Trim();
                if (pattern.Length == 0)
                {
                    error = "regex: 规则缺少正则表达式";
                    return false;
                }
                try
                {
                    _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                        TimeSpan.FromMilliseconds(100));
                }
                catch (ArgumentException ex)
                {
                    error = $"正则表达式无效（{pattern}）：{ex.Message}";
                    return false;
                }
            }
        }
        return true;
    }
}
