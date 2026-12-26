using Xunit;

namespace ServiceLib.Tests.Services;

public sealed class CoreUpdateRouteTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForReady_DoesNotTreatAnOpenPortAsAReadySocksProxy(bool authenticated)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var proxy = new WebProxy($"socks5://127.0.0.1:{port}");
        if (authenticated) proxy.Credentials = new NetworkCredential("fixture", "fixture");
        var route = new CoreUpdateRoute(proxy, port, CancellationToken.None);
        var waiting = route.WaitUntilReadyAsync(timeout.Token);

        using (var connection = await listener.AcceptTcpClientAsync(timeout.Token))
        {
            var stream = connection.GetStream();
            var greeting = new byte[3];
            await stream.ReadExactlyAsync(greeting, timeout.Token);
            Assert.Equal(new byte[] { 5, 1, authenticated ? (byte)2 : (byte)0 }, greeting);
            Assert.False(waiting.IsCompleted);
            await stream.WriteAsync(new byte[] { 5, 255 }, timeout.Token);
        }

        using (var connection = await listener.AcceptTcpClientAsync(timeout.Token))
        {
            var stream = connection.GetStream();
            var greeting = new byte[3];
            await stream.ReadExactlyAsync(greeting, timeout.Token);
            await stream.WriteAsync(new byte[] { 5, greeting[2] }, timeout.Token);
        }

        Assert.True(await waiting);
    }

    [Fact]
    public async Task WaitForReady_ReturnsWhenTheCoreStopsDuringHandshake()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stopping = new CancellationTokenSource();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var route = new CoreUpdateRoute(new WebProxy($"socks5://127.0.0.1:{port}"), port, stopping.Token);
        var waiting = route.WaitUntilReadyAsync(timeout.Token);
        using var connection = await listener.AcceptTcpClientAsync(timeout.Token);

        stopping.Cancel();

        Assert.False(await waiting.WaitAsync(timeout.Token));
    }

    [Fact]
    public async Task RequiredProxyFailure_DoesNotSendMetadataOrDownloadDirectly()
    {
        using var destination = new TcpListener(IPAddress.Loopback, 0);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        destination.Start();
        proxy.Start();
        var port = ((IPEndPoint)destination.LocalEndpoint).Port;
        var proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var downloader = new DownloadService();
        typeof(DownloadService).GetProperty("RequiredProxy", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(downloader, new WebProxy($"http://127.0.0.1:{proxyPort}"));
        var url = $"http://127.0.0.1:{port}/update";

        var metadata = downloader.UrlRedirectAsync(url, true, timeout.Token);
        await RejectProxyRequestAsync();
        Assert.Null(await metadata);

        var path = Path.Combine(Path.GetTempPath(), $"component-update-{Guid.NewGuid():N}.zip");
        try
        {
            var download = downloader.DownloadFileWithProgressAsync(url, path, true,
                new Progress<DownloadProgressSnapshot>(), timeout.Token);
            await RejectProxyRequestAsync();
            await Assert.ThrowsAsync<HttpRequestException>(() => download);
            Assert.False(destination.Pending());
            Assert.False(File.Exists(path));
        }
        finally { File.Delete(path); }

        async Task RejectProxyRequestAsync()
        {
            using var connection = await proxy.AcceptTcpClientAsync(timeout.Token);
            var stream = connection.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            Assert.Equal($"GET {url} HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
            await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                timeout.Token);
        }
    }
}
