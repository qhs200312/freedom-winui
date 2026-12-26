namespace ServiceLib.Common;

/// <summary>
/// Rewrites GitHub download URLs through a configured domestic acceleration mirror.
/// </summary>
public static class GithubMirror
{
    private static readonly string[] GithubHosts =
    [
        "https://github.com/",
        "https://raw.githubusercontent.com/",
        "https://objects.githubusercontent.com/",
        "https://api.github.com/",
        "https://gist.github.com/",
        "https://codeload.github.com/"
    ];

    /// <summary>
    /// Prefixes GitHub URLs with the configured mirror; non-GitHub URLs and empty mirror are returned unchanged.
    /// </summary>
    public static string Apply(string? url)
    {
        if (url.IsNullOrEmpty())
        {
            return url ?? string.Empty;
        }

        var mirror = AppManager.Instance.Config?.ConstItem?.GithubMirror?.Trim();
        if (mirror.IsNullOrEmpty())
        {
            return url;
        }

        var isGithub = false;
        foreach (var host in GithubHosts)
        {
            if (url.StartsWith(host, StringComparison.OrdinalIgnoreCase))
            {
                isGithub = true;
                break;
            }
        }
        if (!isGithub)
        {
            return url;
        }

        if (!mirror.EndsWith('/'))
        {
            mirror += "/";
        }
        return mirror + url;
    }
}