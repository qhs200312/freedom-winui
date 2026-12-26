namespace ServiceLib.Handler;

public static class ConnectionHandler
{
    private static readonly string _tag = "ConnectionHandler";

    /// <summary>
    /// Runs ping and IP checks and returns a formatted result string.
    /// </summary>
    public static async Task<string> RunAvailabilityCheck()
    {
        var time = await GetRealPingTimeInfo();
        var ip = time > 0 ? await GetIPInfo() : Global.None;

        return string.Format(ResUI.TestMeOutput, time, ip);
    }

    /// <summary>
    /// Gets IP information using the default local proxy.
    /// </summary>
    private static async Task<string?> GetIPInfo()
    {
        var webProxy = GetLocalWebProxy();

        var ipInfo = await GetIPInfo(webProxy);
        return ipInfo?.ToString() ?? Global.None;
    }

    /// <summary>
    /// Measures real ping time using configured test URL.
    /// </summary>
    private static async Task<int> GetRealPingTimeInfo()
    {
        var responseTime = -1;
        try
        {
            var webProxy = GetLocalWebProxy();

            for (var i = 0; i < 2; i++)
            {
                responseTime = await GetRealPingTime(webProxy);
                if (responseTime > 0)
                {
                    break;
                }
                await Task.Delay(500);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return -1;
        }
        return responseTime;
    }

    /// <summary>
    /// Creates local SOCKS proxy instance.
    /// </summary>
    public static WebProxy GetLocalWebProxy()
    {
        var port = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        return new WebProxy($"socks5://{Global.Loopback}:{port}")
        {
            Credentials = GetLocalProxyCredentials(AppManager.Instance.Config)
        };
    }

    public static NetworkCredential? GetLocalProxyCredentials(Config? config)
    {
        var inbound = config?.Inbound?.FirstOrDefault();
        return inbound is { AllowLANConn: true, NewPort4LAN: false }
            && inbound.User.IsNotEmpty() && inbound.Pass.IsNotEmpty()
                ? new NetworkCredential(inbound.User, inbound.Pass)
                : null;
    }

    /// <summary>
    /// Measures response time by sending HTTP requests through proxy.
    /// </summary>
    public static async Task<int> GetRealPingTime(IWebProxy? webProxy, int downloadTimeout = 9, CancellationToken cancellationToken = default)
    {
        var url = AppManager.Instance.Config.SpeedTestItem.SpeedPingTestUrl;
        var responseTime = -1;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(downloadTimeout));
            using var client = new HttpClient(new SocketsHttpHandler()
            {
                Proxy = webProxy,
                UseProxy = webProxy != null,
                ConnectTimeout = TimeSpan.FromSeconds(3)
            });

            List<int> oneTime = [];
            for (var i = 0; i < 2; i++)
            {
                var timer = Stopwatch.StartNew();
                using var response = await client.GetAsync(url, cts.Token).ConfigureAwait(false);
                timer.Stop();
                oneTime.Add((int)timer.Elapsed.TotalMilliseconds);
                await Task.Delay(100, cts.Token);
            }
            responseTime = oneTime.Where(x => x > 0).OrderBy(x => x).FirstOrDefault();
        }
        catch
        {
        }
        return responseTime;
    }

    /// <summary>
    /// Gets IP and country information through specified proxy.
    /// </summary>
    public static async Task<IpInfoResult?> GetIPInfo(IWebProxy? webProxy)
    {
        return await GetIPInfo(webProxy, null);
    }

    /// <summary>
    /// Gets IP and country information through specified proxy and API endpoint.
    /// </summary>
    public static async Task<IpInfoResult?> GetIPInfo(IWebProxy? webProxy, string? apiUrl)
    {
        try
        {
            var url = apiUrl.IsNullOrEmpty() ? AppManager.Instance.Config.SpeedTestItem.IPAPIUrl : apiUrl;
            if (url.IsNullOrEmpty())
            {
                return null;
            }

            var downloadHandle = new DownloadService();
            var result = await downloadHandle.TryDownloadString(url, webProxy, "");
            if (result == null)
            {
                return null;
            }

            var ipInfo = JsonUtils.Deserialize<IPAPIInfo>(result);
            if (ipInfo == null)
            {
                return null;
            }

            var ip = ipInfo.ip ?? ipInfo.clientIp ?? ipInfo.ip_addr ?? ipInfo.query;
            var countryValue = ipInfo.country;
            var isCountryCode = countryValue is { Length: 2 } && countryValue.All(char.IsAsciiLetter);
            var country = ipInfo.country_code
                          ?? ipInfo.countryCode
                          ?? ipInfo.location?.country_code
                          ?? (isCountryCode ? countryValue : null)
                          ?? "unknown";
            var countryName = ipInfo.country_name
                              ?? ipInfo.location?.country
                              ?? (!isCountryCode ? countryValue : null);
            var region = ipInfo.region ?? ipInfo.region_name ?? ipInfo.regionName ?? ipInfo.location?.state;
            var city = ipInfo.city ?? ipInfo.location?.city;
            var organization = ipInfo.org ?? ipInfo.isp ?? ipInfo.organization;

            return new IpInfoResult(country, ip, countryName, region, city, organization);
        }
        catch
        {
            return null;
        }
    }
}
