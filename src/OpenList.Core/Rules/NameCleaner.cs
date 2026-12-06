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

    public static string Clean(string fileName, bool removeBracketCodes)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return fileName;

        var ext = Path.GetExtension(fileName);
        var stem = ext.Length > 0 ? fileName[..^ext.Length] : fileName;
        var changed = false;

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

        if (removeBracketCodes && BracketCodeRegex.IsMatch(stem))
        {
            stem = BracketCodeRegex.Replace(stem, " ");
            changed = true;
        }

        if (LeadingJunkRegex.IsMatch(stem))
        {
            stem = LeadingJunkRegex.Replace(stem, "");
            changed = true;
        }

        // 没有命中任何广告特征时，不要仅因为空格/结尾符号就改名。
        if (!changed) return fileName;

        stem = TrailingJunkRegex.Replace(stem, "");
        stem = MultiSpaceRegex.Replace(stem, " ").Trim();

        if (stem.Length < 2) return fileName;

        var result = stem + ext;
        if (result == fileName || result.Length > 240) return fileName;
        return result;
    }
}
