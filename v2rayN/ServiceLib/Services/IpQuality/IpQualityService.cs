namespace ServiceLib.Services.IpQuality;

/// <summary>Every request uses the caller's route-bound client. Never falls back to a direct connection.</summary>
public sealed class IpQualityService
{
    private static readonly Lazy<IpQualityService> _shared = new(() =>
        new(new IpQualityCache(Utils.GetConfigPath("ip_quality_cache.json"))));
    public static IpQualityService Shared => _shared.Value;
    private readonly IpQualityCache _cache;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _sourceTimeout;
    private readonly TimeSpan _totalTimeout;
    // Striped locks coalesce same-IP work without retaining unbounded IPs or sharing a canceled route/client.
    private readonly SemaphoreSlim[] _ipLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    public static readonly SemaphoreSlim BatchConcurrency = new(2);

    public IpQualityService(IpQualityCache? cache = null, TimeProvider? clock = null,
        TimeSpan? sourceTimeout = null, TimeSpan? totalTimeout = null)
    {
        _cache = cache ?? new();
        _clock = clock ?? TimeProvider.System;
        _sourceTimeout = sourceTimeout ?? TimeSpan.FromSeconds(8);
        _totalTimeout = totalTimeout ?? TimeSpan.FromSeconds(35);
    }

    public async Task<IpQualityResult> QueryAsync(string ip, HttpClient client, CancellationToken cancellationToken = default)
    {
        ip = IpQualityParser.NormalizeIp(ip);
        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(_totalTimeout);
        var gate = _ipLocks[(StringComparer.Ordinal.GetHashCode(ip) & int.MaxValue) % _ipLocks.Length];
        var acquired = false;
        List<IpQualityFailure> failures = [];
        List<IpQualityResult> results = [];
        try
        {
            try
            {
                await gate.WaitAsync(total.Token).ConfigureAwait(false);
                acquired = true;
                if (_cache.Get(ip, _clock.GetUtcNow()) is { } cached) return cached;

                using var wave = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
                var pending = IpQualityParser.Sources.Take(3).Select(source => RequestAsync(source, ip, client, wave.Token)).ToList();
                try
                {
                    while (pending.Count > 0)
                    {
                        var task = await Task.WhenAny(pending).ConfigureAwait(false);
                        pending.Remove(task);
                        Add(await task.ConfigureAwait(false));
                        // Include every already-completed response before applying precedence and risk flags.
                        foreach (var done in pending.Where(t => t.IsCompleted).ToList())
                        {
                            pending.Remove(done);
                            Add(await done.ConfigureAwait(false));
                        }
                        if (IpQualityParser.SelectBest(results)?.IsReliable == true)
                        {
                            wave.Cancel();
                            break;
                        }
                    }
                }
                finally
                {
                    wave.Cancel();
                    await Task.WhenAll(pending).ConfigureAwait(false);
                }

                foreach (var source in IpQualityParser.Sources.Skip(3))
                {
                    if (IpQualityParser.SelectBest(results)?.IsReliable == true || total.IsCancellationRequested) break;
                    Add(await RequestAsync(source, ip, client, total.Token).ConfigureAwait(false));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                failures.Add(new("all", "timeout", "整体检测超时"));
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (total.IsCancellationRequested && !failures.Any(f => f.Source == "all"))
                failures.Add(new("all", "timeout", "整体检测超时"));
            var result = (IpQualityParser.SelectBest(results) ?? IpQualityResult.Unknown(ip)) with
            {
                CheckedAt = _clock.GetUtcNow(), Failures = failures.ToArray()
            };
            if (acquired) await _cache.PutAsync(result, _clock.GetUtcNow()).ConfigureAwait(false);
            return result;
        }
        finally { if (acquired) gate.Release(); }

        void Add((IpQualityResult? Result, IpQualityFailure? Failure) outcome)
        {
            if (outcome.Result != null) results.Add(outcome.Result);
            if (outcome.Failure != null) failures.Add(outcome.Failure);
        }
    }

    private async Task<(IpQualityResult? Result, IpQualityFailure? Failure)> RequestAsync(
        string source, string ip, HttpClient client, CancellationToken cancellationToken)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.CancelAfter(_sourceTimeout);
        var value = Uri.EscapeDataString(ip);
        var url = source switch
        {
            "ident.me" => "https://ident.me/json",
            "ip-api" => $"http://ip-api.com/json/{value}?fields=status,isp,org,as,mobile,proxy,hosting",
            "ipquery" => $"https://api.ipquery.io/{value}?format=json",
            "iplocate" => $"https://iplocate.io/api/lookup/{value}",
            "ipapi.is" => $"https://api.ipapi.is/?q={value}",
            _ => $"https://proxycheck.io/v3/{value}"
        };
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, attempt.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return (null, new(source, "rate_limited", "HTTP 429：来源限流"));
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > 128 * 1024) throw new FormatException("响应过大");
            await using var stream = await response.Content.ReadAsStreamAsync(attempt.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int count;
            while ((count = await stream.ReadAsync(chunk, attempt.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + count > 128 * 1024) throw new FormatException("响应过大");
                buffer.Write(chunk, 0, count);
            }
            var result = IpQualityParser.Parse(source, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length),
                ip, _clock.GetUtcNow());
            return (result, null);
        }
        catch (OperationCanceledException)
        {
            return (null, new(source, cancellationToken.IsCancellationRequested ? "canceled" : "timeout",
                cancellationToken.IsCancellationRequested ? "检测已取消" : "单源请求超时"));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or FormatException)
        {
            return (null, new(source, "failed", ex.Message));
        }
    }

    public static HttpClient CreateProxyClient(IWebProxy proxy) => new(new SocketsHttpHandler
    {
        Proxy = proxy, UseProxy = true, AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All, ConnectTimeout = TimeSpan.FromSeconds(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };
}
