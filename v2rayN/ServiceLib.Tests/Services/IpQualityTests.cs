using ServiceLib.Services.IpQuality;
using Xunit;

namespace ServiceLib.Tests.Services;

public sealed class IpQualityTests
{
    private const string Ip = "203.0.113.8";
    private static readonly DateTimeOffset Now = new(2026, 11, 7, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("ident.me", """{"ip":"203.0.113.8","type":"isp","aso":"通信公司","asn":64500}""", IpNetworkType.Residential, false)]
    [InlineData("ip-api", """{"status":"success","hosting":true,"mobile":true,"proxy":true,"isp":"ISP","as":"AS64501 Test"}""", IpNetworkType.Hosting, false)]
    [InlineData("ipquery", """{"isp":{"org":"Network","asn":"AS64502"},"risk":{"is_mobile":true,"is_vpn":true}}""", IpNetworkType.Mobile, false)]
    [InlineData("iplocate", """{"company":{"name":"Example","type":"Residential"},"asn":{"type":"Hosting","asn":64503},"privacy":{"is_proxy":true}}""", IpNetworkType.Hosting, false)]
    [InlineData("ipapi.is", """{"is_mobile":true,"company":{"type":"Business","name":"Example"},"asn":{"asn":64504}}""", IpNetworkType.Mobile, false)]
    [InlineData("proxycheck", """{"status":"ok","203.0.113.8":{"network":{"type":"Business","organisation":"Example","asn":"64505"},"detections":{"hosting":false,"vpn":true}}}""", IpNetworkType.Business, false)]
    [InlineData("ident.me", """{"ip":"203.0.113.8","type":"business","aso":"Example"}""", IpNetworkType.Business, false)]
    [InlineData("ipquery", """{"isp":{"org":"Telecom Business Company","asn":64500}}""", IpNetworkType.Residential, true)]
    public void ProvidersNormalizeMetadataAndNeverClassifyByOrganizationName(string source, string json, IpNetworkType type, bool inferred)
    {
        var result = IpQualityParser.Parse(source, json, Ip, Now);
        Assert.Equal(type, result.Type);
        Assert.Equal(inferred, result.Inferred);
        Assert.Equal(Ip, result.Ip);
        Assert.Equal(source, result.Source);
        Assert.Equal(Now, result.CheckedAt);
        if (source == "ident.me" && type == IpNetworkType.Business)
        {
            Assert.True(result.TypeNeedsConfirmation);
            Assert.Equal("质量未知 · 商业（待核实）", result.Label);
        }
    }

    [Theory]
    [InlineData("isp", IpNetworkType.Residential)]
    [InlineData("Residential", IpNetworkType.Residential)]
    [InlineData("Hosting", IpNetworkType.Hosting)]
    [InlineData("Wireless", IpNetworkType.Mobile)]
    [InlineData("business", IpNetworkType.Business)]
    [InlineData("education", IpNetworkType.Business)]
    [InlineData("government", IpNetworkType.Business)]
    [InlineData("banking", IpNetworkType.Business)]
    [InlineData("Telecom", IpNetworkType.Unknown)]
    public void DeclaredTypes(string declared, IpNetworkType type) => Assert.Equal(type, IpQualityParser.MapType(declared));

    [Theory]
    [InlineData("ident.me", "{}")]
    [InlineData("ident.me", """{"type":"isp"}""")]
    [InlineData("ident.me", """{"ip":"203.0.113.9","type":"hosting"}""")]
    [InlineData("ip-api", """{"status":"fail","org":"Some Company"}""")]
    [InlineData("ipquery", """{"risk":{"is_datacenter":false}}""")]
    [InlineData("iplocate", """{"privacy":{},"company":{},"asn":{}}""")]
    [InlineData("ipapi.is", """{"error":"quota","company":{"type":"isp"}}""")]
    [InlineData("proxycheck", """{"status":"ok","203.0.113.9":{"network":{"type":"Business"}}}""")]
    [InlineData("ipquery", """{"success":false,"isp":{"org":"Example"}}""")]
    public void InvalidOrMismatchingDataDoesNotInferResidential(string source, string json) =>
        Assert.Throws<FormatException>(() => IpQualityParser.Parse(source, json, Ip, Now));

    [Theory]
    [InlineData("ident.me", """{"ip":"203.0.113.8","type":"Residential"}""", IpQualityGrade.Excellent)]
    [InlineData("ip-api", """{"status":"success","hosting":true,"proxy":true}""", IpQualityGrade.Normal)]
    [InlineData("ipapi.is", """{"company":{"type":"Business"},"is_vpn":true}""", IpQualityGrade.Excellent)]
    [InlineData("ipapi.is", """{"company":{"type":"isp"},"is_tor":true}""", IpQualityGrade.Risk)]
    [InlineData("iplocate", """{"company":{"type":"Wireless"},"privacy":{"is_abuser":true}}""", IpQualityGrade.Risk)]
    [InlineData("proxycheck", """{"status":"ok","203.0.113.8":{"network":{"type":"Residential"},"detections":{"tor":true}}}""", IpQualityGrade.Risk)]
    public void GradesFollowTypeAndRiskOnly(string source, string json, IpQualityGrade grade) =>
        Assert.Equal(grade, IpQualityParser.Parse(source, json, Ip, Now).Grade);

    [Fact]
    public void PrecedenceAndRiskAreCombined()
    {
        var inferred = Parse("ipquery", """{"isp":{"org":"Example"}}""");
        var pending = Parse("ident.me", """{"ip":"203.0.113.8","type":"business"}""");
        var mobile = Parse("ipapi.is", """{"is_mobile":true,"is_tor":true}""");
        var hosting = Parse("iplocate", """{"company":{"type":"Hosting"}}""");
        var best = IpQualityParser.SelectBest([inferred, pending, mobile, hosting])!;
        Assert.Equal(IpNetworkType.Hosting, best.Type);
        Assert.Equal(IpQualityGrade.Risk, best.Grade);
        Assert.False(best.TypeNeedsConfirmation);
        Assert.Contains("推断", inferred.Label);
        Assert.Equal("质量未知", IpQualityResult.Unknown(Ip).Label);
    }

    [Fact]
    public void IdentBusinessRemainsPendingWithoutExplicitConfirmation()
    {
        var pending = Parse("ident.me", """{"ip":"203.0.113.8","type":"business"}""");
        var inferred = Parse("ipquery", """{"isp":{"org":"Example"}}""");
        Assert.True(IpQualityParser.SelectBest([pending, inferred])!.TypeNeedsConfirmation);
        Assert.Equal(IpQualityGrade.Unknown, IpQualityParser.SelectBest([pending, inferred])!.Grade);
    }

    [Fact]
    public void EquivalentIpv6AndAsnAreNormalized()
    {
        var result = IpQualityParser.Parse("ident.me", """{"ip":"2001:db8:0:0::8","type":"isp","asn":64500}""",
            "2001:db8::8", Now);
        Assert.Equal("2001:db8::8", result.Ip);
        Assert.Equal("AS64500", result.Asn);
    }

    [Fact]
    public async Task FirstWaveRunsTogetherAndCancelsInFlightRequestsAfterReliableResult()
    {
        var entered = 0;
        var canceled = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(async (request, token) =>
        {
            if (Interlocked.Increment(ref entered) == 3) allStarted.SetResult();
            await allStarted.Task.WaitAsync(token);
            if (request.RequestUri!.Host == "ident.me") return Json("""{"ip":"203.0.113.8","type":"isp"}""");
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { Interlocked.Increment(ref canceled); throw; }
            throw new InvalidOperationException();
        });
        var result = await new IpQualityService().QueryAsync(Ip, client, TestContext.Current.CancellationToken);
        Assert.True(result.IsReliable);
        Assert.Equal(3, entered);
        Assert.Equal(2, canceled);
    }

    [Fact]
    public async Task FallbackOrderPrefersExplicitOverUnconfirmedAndInferred()
    {
        var requests = new ConcurrentQueue<string>();
        using var client = Client((request, _) =>
        {
            var host = request.RequestUri!.Host;
            requests.Enqueue(host);
            return Task.FromResult(Json(host switch
            {
                "ident.me" => """{"ip":"203.0.113.8","type":"business"}""",
                "ip-api.com" => """{"status":"success","org":"Example"}""",
                "api.ipquery.io" => """{"isp":{"org":"Example"}}""",
                "iplocate.io" => "{}",
                "api.ipapi.is" => """{"company":{"type":"Business"}}""",
                _ => throw new InvalidOperationException("Should stop before proxycheck")
            }));
        });
        var result = await new IpQualityService().QueryAsync(Ip, client, TestContext.Current.CancellationToken);
        Assert.True(result.IsReliable);
        Assert.Equal(IpNetworkType.Business, result.Type);
        Assert.Equal("ipapi.is", result.Source);
        Assert.Equal(["iplocate.io", "api.ipapi.is"], requests.Skip(3));
    }

    [Fact]
    public async Task LastFallbackParsesProxycheck()
    {
        using var client = Client((request, _) => Task.FromResult(Json(request.RequestUri!.Host == "proxycheck.io"
            ? """{"status":"ok","203.0.113.8":{"network":{"type":"Hosting"}}}""" : "{}")));
        var result = await new IpQualityService().QueryAsync(Ip, client, TestContext.Current.CancellationToken);
        Assert.Equal("proxycheck", result.Source);
        Assert.Equal(IpNetworkType.Hosting, result.Type);
        Assert.Equal(5, result.Failures.Count);
    }

    [Fact]
    public async Task FailuresKeepPerSourceRateLimitTimeoutAndMismatch()
    {
        using var client = Client(async (request, token) =>
        {
            switch (request.RequestUri!.Host)
            {
                case "ident.me": return Json("""{"ip":"203.0.113.9","type":"isp"}""");
                case "ip-api.com": return new(HttpStatusCode.TooManyRequests);
                case "api.ipquery.io": await Task.Delay(Timeout.Infinite, token); break;
            }
            return Json("{}");
        });
        var result = await new IpQualityService(sourceTimeout: TimeSpan.FromMilliseconds(80)).QueryAsync(Ip, client, TestContext.Current.CancellationToken);
        Assert.Equal(IpQualityGrade.Unknown, result.Grade);
        Assert.Contains(result.Failures, f => f.Source == "ident.me" && f.Reason.Contains("不一致"));
        Assert.Contains(result.Failures, f => f.Source == "ip-api" && f.Code == "rate_limited");
        Assert.Contains(result.Failures, f => f.Source == "ipquery" && f.Code == "timeout");
        Assert.Equal(6, result.Failures.Count);
    }

    [Fact]
    public async Task OverallTimeoutIsBounded()
    {
        using var client = Client(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Json("{}");
        });
        var timer = Stopwatch.StartNew();
        var result = await new IpQualityService(totalTimeout: TimeSpan.FromMilliseconds(80)).QueryAsync(Ip, client, TestContext.Current.CancellationToken);
        Assert.Contains(result.Failures, f => f.Source == "all" && f.Code == "timeout");
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task CancellationDrainsRequestsReleasesIpLockAndDoesNotCacheFailure()
    {
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        using var client = Client(async (_, token) =>
        {
            Interlocked.Increment(ref active);
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); return Json("{}"); }
            finally { Interlocked.Decrement(ref active); }
        });
        var service = new IpQualityService();
        var query = service.QueryAsync(Ip, client, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
        Assert.Equal(0, active);
        using var working = Client((_, _) => Task.FromResult(Json("""{"ip":"203.0.113.8","type":"isp"}""")));
        Assert.True((await service.QueryAsync(Ip, working, TestContext.Current.CancellationToken)).IsReliable);
    }

    [Fact]
    public async Task SameIpCoalescesAndSuccessCachePersistsForThreeDays()
    {
        var path = Path.Combine(Path.GetTempPath(), "ip-quality-" + Guid.NewGuid() + ".json");
        try
        {
            // Cache loading checks the wall clock; start this persistence test at
            // today's time so a fixed historical fixture does not expire on disk.
            var clock = new Clock(DateTimeOffset.UtcNow);
            var calls = 0;
            using var client = Client((_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(Json("""{"ip":"203.0.113.8","type":"isp"}"""));
            });
            var service = new IpQualityService(new(path), clock);
            await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => service.QueryAsync(Ip, client, TestContext.Current.CancellationToken)));
            Assert.Equal(3, calls);
            clock.Advance(TimeSpan.FromDays(2));
            var restored = new IpQualityService(new(path), clock);
            Assert.True((await restored.QueryAsync(Ip, client, TestContext.Current.CancellationToken)).IsReliable);
            Assert.Equal(3, calls);
            clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1));
            await restored.QueryAsync(Ip, client, TestContext.Current.CancellationToken);
            Assert.Equal(6, calls);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task FailedIpCoolsDownForFiveMinutes()
    {
        var clock = new Clock(Now);
        var calls = 0;
        using var client = Client((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(Json("{}"));
        });
        var service = new IpQualityService(clock: clock);
        await service.QueryAsync(Ip, client, TestContext.Current.CancellationToken);
        await service.QueryAsync(Ip, client, TestContext.Current.CancellationToken);
        Assert.Equal(6, calls);
        clock.Advance(TimeSpan.FromMinutes(5));
        await service.QueryAsync(Ip, client, TestContext.Current.CancellationToken);
        Assert.Equal(12, calls);
    }

    private static IpQualityResult Parse(string source, string json) => IpQualityParser.Parse(source, json, Ip, Now);
    internal static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    internal static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) => new(new Handler(send));
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
