using System.Net.Http.Headers;

namespace ServiceLib.Services;

/// <summary>
/// Download
/// </summary>
public class DownloadService
{
    public event EventHandler<UpdateResult>? UpdateCompleted;

    public event ErrorEventHandler? Error;
    public event EventHandler<DownloadProgressSnapshot>? ProgressChanged;

    internal IWebProxy? RequiredProxy { get; init; }

    private static readonly string _tag = "DownloadService";

    /// <summary>
    /// Downloads data with the specified proxy and reports progress messages.
    /// </summary>
    public async Task<int> DownloadDataAsync(string url, IWebProxy webProxy, int downloadTimeout, Func<bool, string, Task> updateFunc,
        CancellationToken cancellationToken = default)
    {
        url = GithubMirror.Apply(url);
        try
        {
            var progress = new Progress<string>();
            progress.ProgressChanged += (sender, value) => updateFunc?.Invoke(false, $"{value}");

            await DownloaderHelper.Instance.DownloadDataAsync4Speed(webProxy,
                  url,
                  progress,
                  downloadTimeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await updateFunc?.Invoke(false, ex.Message);
            if (ex.InnerException != null)
            {
                await updateFunc?.Invoke(false, ex.InnerException.Message);
            }
        }
        return 0;
    }

    /// <summary>
    /// Downloads a file and reports progress through events.
    /// </summary>
    public async Task DownloadFileAsync(string url, string fileName, bool blProxy, int downloadTimeout)
    {
        await DownloadFileWithResultAsync(url, fileName, blProxy, downloadTimeout);
    }

    public async Task<bool> DownloadFileWithResultAsync(string url, string fileName, bool blProxy, int downloadTimeout)
    {
        url = GithubMirror.Apply(url);
        try
        {
            UpdateCompleted?.Invoke(this, new UpdateResult(false, $"{ResUI.Downloading}   {url}"));

            var progress = new InlineProgress<double>(value =>
            {
                if (value <= 100)
                {
                    ProgressChanged?.Invoke(this, new(0, null, value));
                    UpdateCompleted?.Invoke(this, new UpdateResult(false, $"...{value}%"));
                }
            });

            var webProxy = await GetWebProxy(blProxy, url);
            await DownloaderHelper.Instance.DownloadFileAsync(webProxy,
                url,
                fileName,
                progress,
                downloadTimeout);
            if (!File.Exists(fileName) || new FileInfo(fileName).Length == 0)
                throw new IOException("Downloaded file is missing or empty.");
            UpdateCompleted?.Invoke(this, new UpdateResult(true, fileName));
            return true;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);

            Error?.Invoke(this, new ErrorEventArgs(ex));
            if (ex.InnerException != null)
            {
                Error?.Invoke(this, new ErrorEventArgs(ex.InnerException));
            }
        }
        return false;
    }

    /// <summary>Cancelable streamed update download with numeric progress and an idle timeout.</summary>
    public async Task DownloadFileWithProgressAsync(string url, string fileName, bool useProxy,
        IProgress<DownloadProgressSnapshot> progress, CancellationToken cancellationToken = default)
    {
        url = GithubMirror.Apply(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = await CreateUpdateClientAsync(url, useProxy);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var output = new FileStream(fileName, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous);
        long received = 0;
        Report();
        var buffer = new byte[81920];
        while (true)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var count = await input.ReadAsync(buffer, timeout.Token);
            if (count == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
            received += count;
            Report();
        }
        if (received == 0 || (total.HasValue && received != total))
            throw new IOException("The update download is empty or incomplete.");
        await output.FlushAsync(timeout.Token);

        void Report()
        {
            var snapshot = new DownloadProgressSnapshot(received, total,
                total > 0 ? Math.Clamp(received * 100d / total.Value, 0, 100) : null);
            progress.Report(snapshot);
            ProgressChanged?.Invoke(this, snapshot);
        }
    }

    public async Task<string?> DownloadUpdateChecksumAsync(string url, CancellationToken cancellationToken = default)
    {
        url = GithubMirror.Apply(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = await CreateUpdateClientAsync(url, true);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[16 * 1024 + 1];
        var received = 0;
        while (received < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(received), timeout.Token);
            if (count == 0) return Encoding.UTF8.GetString(buffer, 0, received);
            received += count;
        }
        throw new InvalidDataException("The update checksum response is too large.");
    }

    private async Task<HttpClient> CreateUpdateClientAsync(string url, bool useProxy)
    {
        var proxy = await GetWebProxy(useProxy, url);
        var handler = new SocketsHttpHandler
        {
            Proxy = proxy, UseProxy = proxy != null, ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        var policy = CertPemManager.Instance.BuildCertificateChainPolicy();
        if (policy != null) handler.SslOptions.CertificateChainPolicy = policy;
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.TryParseAdd(Global.AppName);
        return client;
    }

    /// <summary>
    /// Gets redirect target URL without following redirects automatically.
    /// </summary>
    public async Task<string?> UrlRedirectAsync(string url, bool blProxy, CancellationToken cancellationToken = default)
    {
        url = GithubMirror.Apply(url);
        var webRequestHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            Proxy = await GetWebProxy(blProxy, url),
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        var certificateChainPolicy = CertPemManager.Instance.BuildCertificateChainPolicy();
        if (certificateChainPolicy != null)
        {
            webRequestHandler.SslOptions.CertificateChainPolicy = certificateChainPolicy;
            webRequestHandler.SslOptions.RemoteCertificateValidationCallback = null;
        }
        using var client = new HttpClient(webRequestHandler) { Timeout = TimeSpan.FromSeconds(15) };

        using var response = await client.GetAsync(url, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Redirect && response.Headers.Location is not null)
        {
            return response.Headers.Location.ToString();
        }
        else
        {
            Error?.Invoke(this, new ErrorEventArgs(new Exception("StatusCode error: " + response.StatusCode)));
            Logging.SaveLog("StatusCode error: " + url);
            return null;
        }
    }

    /// <summary>
    /// Tries to download string content using proxy switch setting.
    /// </summary>
    public async Task<string?> TryDownloadString(string url, bool blProxy, string userAgent)
    {
        url = GithubMirror.Apply(url);
        var webProxy = await GetWebProxy(blProxy, url);
        return await TryDownloadString(url, webProxy, userAgent);
    }

    internal async Task<string> DownloadUpdateMetadataAsync(string url, CancellationToken cancellationToken)
    {
        url = GithubMirror.Apply(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var client = await CreateUpdateClientAsync(url, true);
        return await client.GetStringAsync(url, timeout.Token);
    }

    public async Task<string> DownloadRoutingRulesAsync(string url, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        cancellationToken = timeout.Token;
        var uri = new Uri(GithubMirror.Apply(RoutingRuleImporter.NormalizeSourceUrl(url).AbsoluteUri));
        var proxy = await GetWebProxy(true, uri.AbsoluteUri);
        using var handler = new SocketsHttpHandler
        {
            Proxy = proxy, UseProxy = proxy != null, ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        var chainPolicy = CertPemManager.Instance.BuildCertificateChainPolicy();
        if (chainPolicy != null) handler.SslOptions.CertificateChainPolicy = chainPolicy;
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.TryParseAdd(Utils.GetVersion(false));
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > 32 * 1024 * 1024)
            throw new InvalidDataException("规则下载超过 32 MiB 限制。");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        return await RoutingRuleImporter.ReadTextAsync(reader, cancellationToken);
    }

    /// <summary>
    /// Tries to download string content with a specified proxy.
    /// </summary>
    public async Task<string?> TryDownloadString(string url, IWebProxy? webProxy, string userAgent)
    {
        var timeout = 15;
        try
        {
            var result1 = await DownloadStringAsync(url, webProxy, userAgent, timeout);
            if (result1.IsNotEmpty())
            {
                return result1;
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            Error?.Invoke(this, new ErrorEventArgs(ex));
            if (ex.InnerException != null)
            {
                Error?.Invoke(this, new ErrorEventArgs(ex.InnerException));
            }
        }

        try
        {
            var result2 = await DownloadStringViaDownloader(url, webProxy, userAgent, timeout);
            if (result2.IsNotEmpty())
            {
                return result2;
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            Error?.Invoke(this, new ErrorEventArgs(ex));
            if (ex.InnerException != null)
            {
                Error?.Invoke(this, new ErrorEventArgs(ex.InnerException));
            }
        }

        return null;
    }

    /// <summary>
    /// Downloads string content via HttpClient.
    /// </summary>
    private async Task<string?> DownloadStringAsync(string url, IWebProxy? webProxy, string userAgent, int timeout)
    {
        url = GithubMirror.Apply(url);
        try
        {
            var connectTimeout = Math.Clamp(timeout / 5, 2, 5);
            var handler = new SocketsHttpHandler
            {
                Proxy = webProxy,
                UseProxy = webProxy != null,
                ConnectTimeout = TimeSpan.FromSeconds(connectTimeout)
            };
            var certificateChainPolicy = CertPemManager.Instance.BuildCertificateChainPolicy();
            if (certificateChainPolicy != null)
            {
                handler.SslOptions.CertificateChainPolicy = certificateChainPolicy;
                handler.SslOptions.RemoteCertificateValidationCallback = null;
            }

            using var client = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };

            if (userAgent.IsNullOrEmpty())
            {
                userAgent = Utils.GetVersion(false);
            }
            client.DefaultRequestHeaders.UserAgent.TryParseAdd(userAgent);

            Uri uri = new(url);
            //Authorization Header
            if (uri.UserInfo.IsNotEmpty())
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Utils.Base64Encode(uri.UserInfo));
            }

            using var cts = new CancellationTokenSource();
            cts.CancelAfter(TimeSpan.FromSeconds(timeout));

            return await client.GetStringAsync(url, cts.Token);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            Error?.Invoke(this, new ErrorEventArgs(ex));
            if (ex.InnerException != null)
            {
                Error?.Invoke(this, new ErrorEventArgs(ex.InnerException));
            }
        }

        return null;
    }

    /// <summary>
    /// Downloads string content via DownloaderHelper.
    /// </summary>
    private async Task<string?> DownloadStringViaDownloader(string url, IWebProxy? webProxy, string userAgent, int timeout)
    {
        url = GithubMirror.Apply(url);
        try
        {
            if (userAgent.IsNullOrEmpty())
            {
                userAgent = Utils.GetVersion(false);
            }
            var result = await DownloaderHelper.Instance.DownloadStringAsync(webProxy, url, userAgent, timeout);
            return result;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            Error?.Invoke(this, new ErrorEventArgs(ex));
            if (ex.InnerException != null)
            {
                Error?.Invoke(this, new ErrorEventArgs(ex.InnerException));
            }
        }
        return null;
    }

    /// <summary>
    /// Uses the configured system proxy first, then falls back to the local SOCKS proxy.
    /// </summary>
    private async Task<IWebProxy?> GetWebProxy(bool blProxy, string destinationUrl)
    {
        if (!blProxy)
        {
            return null;
        }

        if (RequiredProxy is not null) return RequiredProxy;

        var systemProxy = GetSystemProxy(destinationUrl, HttpClient.DefaultProxy);
        if (systemProxy != null)
        {
            return systemProxy;
        }

        var port = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        if (await SocketCheck(Global.Loopback, port) == false)
        {
            return null;
        }

        return ConnectionHandler.GetLocalWebProxy();
    }

    internal static IWebProxy? GetSystemProxy(string destinationUrl, IWebProxy? systemProxy)
    {
        if (systemProxy == null || !Uri.TryCreate(destinationUrl, UriKind.Absolute, out var destination))
        {
            return null;
        }

        try
        {
            var proxyUri = systemProxy.GetProxy(destination);
            if (systemProxy.IsBypassed(destination) || proxyUri == null || proxyUri == destination)
            {
                return null;
            }
            var credentials = ConnectionHandler.GetLocalProxyCredentials(AppManager.Instance.Config);
            if (credentials != null
                && proxyUri.IsLoopback
                && proxyUri.Port == AppManager.Instance.GetLocalPort(EInboundProtocol.socks))
            {
                return new WebProxy(proxyUri) { Credentials = credentials };
            }
            return systemProxy;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return null;
        }
    }

    /// <summary>
    /// Checks whether the specified TCP endpoint is reachable.
    /// </summary>
    private async Task<bool> SocketCheck(string ip, int port)
    {
        try
        {
            IPEndPoint point = new(IPAddress.Parse(ip), port);
            using Socket? sock = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await sock.ConnectAsync(point);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
