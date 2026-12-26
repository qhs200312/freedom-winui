using ServiceLib.Services.IpQuality;
using Xunit;

namespace ServiceLib.Tests.Services;

public sealed class NodeIpQualityTests
{
    [Fact]
    public async Task EachNodeUsesItsOwnTemporaryPortAndEgressAndDisposesItsClient()
    {
        var observed = new ConcurrentBag<(int Port, string Url)>();
        var disposed = 0;
        var service = new IpQualityService();
        var probe = new NodeIpQualityProbe(service, port => new HttpClient(new Handler((request, _) =>
        {
            var ip = port == 12001 ? "203.0.113.1" : "203.0.113.2";
            observed.Add((port, request.RequestUri!.ToString()));
            var json = request.RequestUri.Host == "api.ipify.org"
                ? $$"""{"ip":"{{ip}}","country_code":"US","org":"Fixture Network"}"""
                : request.RequestUri.Host == "ident.me"
                    ? $$"""{"ip":"{{ip}}","type":"{{(port == 12001 ? "isp" : "hosting")}}"}"""
                    : "{}";
            return Task.FromResult(IpQualityTests.Json(json));
        }, () => Interlocked.Increment(ref disposed))));
        var results = await Task.WhenAll(probe.DetectAsync(12001, TestContext.Current.CancellationToken),
            probe.DetectAsync(12002, TestContext.Current.CancellationToken));
        Assert.Equal("203.0.113.1", results[0].Quality.Ip);
        Assert.Equal(IpNetworkType.Residential, results[0].Quality.Type);
        Assert.Equal("203.0.113.2", results[1].Quality.Ip);
        Assert.Equal(IpNetworkType.Hosting, results[1].Quality.Type);
        Assert.Equal(2, disposed);
        Assert.All(observed.Where(r => r.Url.Contains("ip-api.com") || r.Url.Contains("api.ipquery.io")), request =>
            Assert.Contains(request.Port == 12001 ? "203.0.113.1" : "203.0.113.2", request.Url));
    }

    [Fact]
    public async Task FailedQualityRetainsSuccessfullyObservedEgressAndDoesNotThrow()
    {
        var disposed = false;
        var probe = new NodeIpQualityProbe(new(), _ => new HttpClient(new Handler((request, _) =>
        {
            if (request.RequestUri!.Host == "api.ipify.org")
                return Task.FromResult(IpQualityTests.Json("""{"ip":"203.0.113.8","country_code":"US","org":"Fixture"}"""));
            throw new HttpRequestException("Quality provider unavailable");
        }, () => disposed = true)));
        var result = await probe.DetectAsync(12003, TestContext.Current.CancellationToken);
        Assert.Equal("203.0.113.8", result.Details!.Ip);
        Assert.Equal(IpQualityGrade.Unknown, result.Quality.Grade);
        Assert.Equal(6, result.Quality.Failures.Count);
        Assert.True(disposed);
    }

    [Fact]
    public async Task BatchHasAtMostTwoQueriesAndCancellationReleasesClientsAndSlots()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clients = 0;
        var disposed = 0;
        var probe = new NodeIpQualityProbe(new(), _ =>
        {
            if (Interlocked.Increment(ref clients) == 2) started.TrySetResult();
            return new HttpClient(new Handler(async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return IpQualityTests.Json("{}");
            }, () => Interlocked.Increment(ref disposed)));
        });
        var tasks = Enumerable.Range(0, 5).Select(port => probe.DetectAsync(12000 + port, cancel.Token)).ToList();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(2, clients);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(tasks));
        Assert.Equal(clients, disposed);
        Assert.Equal(2, IpQualityService.BatchConcurrency.CurrentCount);
    }

    [Fact]
    public void ChangingNodeConfigurationChangesItsFingerprint()
    {
        var profile = new ProfileItem { IndexId = "same", Address = "node.test", Port = 443, Password = "old" };
        var before = NodeIpQualityProbe.Fingerprint(profile);
        profile.Password = "new";
        Assert.NotEqual(before, NodeIpQualityProbe.Fingerprint(profile));
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, Action dispose) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing) dispose();
            base.Dispose(disposing);
        }
    }
}
