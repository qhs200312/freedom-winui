namespace ServiceLib.Handler;

public static class ClipboardSubscriptionImport
{
    public static string? GetValidationError(string text)
    {
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) continue;
            if (IsSubscriptionUrl(line)) continue;
            var authority = line[(line.IndexOf("://", StringComparison.Ordinal) + 3)..].Split(['/', '?', '#'])[0];
            authority = authority[(authority.LastIndexOf('@') + 1)..];
            if (!authority.StartsWith('[') && Regex.IsMatch(authority, @"^[^:]+:\d+:\d+(?::\d+)*$", RegexOptions.CultureInvariant))
                return "订阅地址包含多个端口，无法导入。域名或 IP 后只能有一个“:端口”；请向订阅提供方确认正确地址，程序不会自动删改端口。";
            return "订阅地址格式不正确。请检查主机名、端口（1–65535）和 IPv6 方括号；示例：https://example.com:443/sub。";
        }
        return null;
    }

    public static bool IsSubscriptionUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && uri.Port is > 0 and <= 65535
        && !string.IsNullOrEmpty(uri.Host);

    public static HashSet<string> GetUrls(string text) => text
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(IsSubscriptionUrl).ToHashSet(StringComparer.Ordinal);

    public static List<string> SelectIds(HashSet<string> urls, IEnumerable<SubItem> subscriptions) => subscriptions
        .Where(item => item.Enabled && !string.IsNullOrEmpty(item.Id)
            && !string.IsNullOrWhiteSpace(item.Url) && urls.Contains(item.Url.Trim()))
        .Select(item => item.Id).Distinct(StringComparer.Ordinal).ToList();
}
