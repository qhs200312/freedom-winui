using AwesomeAssertions;
using System.Security.Cryptography.X509Certificates;
using ServiceLib.UdpTest;
using Xunit;

namespace ServiceLib.Tests.CoreConfig;

[Collection("UDP interception config")]
public sealed class XrayRoutingBridgeTests
{
    private const string Share = "vless://a3482e88-686a-4a58-8126-99c9df64b7bf@192.0.2.10:30001"
        + "?encryption=none&flow=xtls-rprx-vision&security=reality&sni=www.example.com"
        + "&fp=chrome&pbk=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA&sid=105e23a3db934793&type=tcp#fixture";

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(ECoreType.Xray, true, true)]
    [InlineData(ECoreType.sing_box, true, false)]
    [InlineData(ECoreType.Xray, false, false)]
    public async Task WebsiteSecondary_ShouldHonorNativeCoreAndPreserveStoredNode(ECoreType? savedCore,
        bool routing, bool bridged)
    {
        var originalConfig = AppManager.Instance.Config;
        try
        {
            var (context, node) = CreateContext(Share);
            node.CoreType = savedCore;
            var original = JsonUtils.Serialize(node);
            var (resolved, result) = await CoreConfigContextBuilder.ResolveNodeAsync(context, node, false, routing);
            result.Errors.Should().BeEmpty();
            JsonUtils.Serialize(node).Should().Be(original);
            if (!bridged)
            {
                context.XrayRoutingBridges.Should().BeEmpty();
                resolved.ConfigType.Should().Be(EConfigType.VLESS);
                return;
            }
            resolved.ConfigType.Should().Be(EConfigType.SOCKS);
            resolved.Address.Should().Be(Global.Loopback);
            resolved.CoreType.Should().Be(ECoreType.sing_box);
            resolved.Username.Should().NotBeNullOrWhiteSpace();
            resolved.Password.Length.Should().BeGreaterThanOrEqualTo(32);
            var repeated = await CoreConfigContextBuilder.ResolveNodeAsync(context, node, false, true);
            repeated.Item1.Should().BeSameAs(resolved);
            context.XrayRoutingBridges.Should().ContainSingle();
            context.AllProxiesMap[RoutingNodeSelection.Reference(node.IndexId)] = resolved;
            var main = new CoreConfigSingboxService(context).GenerateClientConfigContent();
            main.Success.Should().BeTrue(main.Msg);
            main.Data!.ToString().Should().NotContain(node.Password).And.NotContain(node.PublicKey);
            var helper = new CoreConfigV2rayService(context).GenerateRoutingBridgeConfig(context.XrayRoutingBridges.Values);
            var root = JsonNode.Parse(helper)!;
            root["inbounds"]![0]!["listen"]!.GetValue<string>().Should().Be(Global.Loopback);
            root["inbounds"]![0]!["settings"]!["auth"]!.GetValue<string>().Should().Be("password");
            root["inbounds"]![0]!["settings"]!["accounts"]![0]!["pass"]!.GetValue<string>().Should().Be(resolved.Password);
            root["outbounds"]!.AsArray().Should().ContainSingle();
            root["outbounds"]![0]!["protocol"]!.GetValue<string>().Should().Be("vless");
            var tls = root["outbounds"]![0]!["streamSettings"]!["realitySettings"]!;
            tls["serverName"]!.GetValue<string>().Should().Be(node.Sni);
            tls["publicKey"]!.GetValue<string>().Should().Be(node.PublicKey);
            tls["shortId"]!.GetValue<string>().Should().Be(node.ShortId);
            root["outbounds"]![0]!["settings"]!["vnext"]![0]!["users"]![0]!["flow"]!
                .GetValue<string>().Should().Be("xtls-rprx-vision");
            root["metrics"].Should().BeNull();
            root["dns"].Should().BeNull();
            await PrivacyRoutingTests.CheckCoreIfConfigured(helper, "XRAY_VALIDATION_EXE", ["run", "-test", "-c"]);
            await PrivacyRoutingTests.CheckCoreIfConfigured(main.Data.ToString()!, "SINGBOX_VALIDATION_EXE", ["check", "-c"]);
        }
        finally { CoreConfigTestFactory.BindAppManagerConfig(originalConfig); }
    }

    [Fact]
    public async Task ExplicitSingboxDefaultAndFullTemplate_ShouldNotSilentlyChangeCore()
    {
        var original = AppManager.Instance.Config;
        try
        {
            var (context, node) = CreateContext(Share);
            node.CoreType = null;
            context.AppConfig.CoreTypeItem.Add(new() { ConfigType = EConfigType.VLESS, CoreType = ECoreType.sing_box });
            var resolved = await CoreConfigContextBuilder.ResolveNodeAsync(context, node, false, true);
            resolved.Item1.ConfigType.Should().Be(EConfigType.VLESS);
            context.XrayRoutingBridges.Should().BeEmpty();
            context.AppConfig.CoreTypeItem.RemoveAll(item => item.ConfigType == EConfigType.VLESS);
            context = context with { FullConfigTemplate = new() { Enabled = true } };
            var invalid = await CoreConfigContextBuilder.ResolveNodeAsync(context, node, false, true);
            invalid.Item2.Success.Should().BeFalse();
            context.XrayRoutingBridges.Should().BeEmpty();
        }
        finally { CoreConfigTestFactory.BindAppManagerConfig(original); }
    }

    [Fact]
    public async Task NativeHelperInsideAProxyChain_ShouldFailBeforeGeneratingAnUnusableDetour()
    {
        var original = AppManager.Instance.Config;
        try
        {
            var (context, node) = CreateContext(Share);
            await CoreConfigContextBuilder.ResolveNodeAsync(context, node, false, true);
            var chain = CoreConfigTestFactory.CreateProxyChainNode(ECoreType.sing_box, "chain", "chain", [node.IndexId]);
            context.AllProxiesMap[chain.IndexId] = chain;
            var action = () => RoutingNodeSelection.ValidateReferences(context);
            action.Should().Throw<InvalidOperationException>().WithMessage("*VLESS*");
        }
        finally { CoreConfigTestFactory.BindAppManagerConfig(original); }
    }

    [Fact]
    public async Task MissingExecutable_ShouldClearHelperAndDeleteTemporaryConfiguration()
    {
        var original = AppManager.Instance.Config;
        var service = new XrayRoutingBridgeService();
        try
        {
            var (context, node) = CreateContext(Share);
            await CoreConfigContextBuilder.ResolveNodeAsync(context, node, false, true);
            var before = Directory.GetDirectories(Path.GetTempPath(), "freedom-xray-routing-*").ToHashSet();
            var attempt = () => service.StartAsync([context], Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe"), null);
            await attempt.Should().ThrowAsync<Exception>();
            Directory.GetDirectories(Path.GetTempPath(), "freedom-xray-routing-*").Except(before).Should().BeEmpty();
            service.WorkingSet64.Should().Be(0);
        }
        finally
        {
            await service.StopAsync();
            CoreConfigTestFactory.BindAppManagerConfig(original);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionBridge_WithHy2Main_ShouldRouteAndOwnOneHelper(bool live)
    {
        var share = live ? Environment.GetEnvironmentVariable("VLESS_REALITY_LIVE_SHARE") : Share;
        if (string.IsNullOrEmpty(share)) Assert.Skip("Set VLESS_REALITY_LIVE_SHARE for the authorized Reality routing test.");
        var xray = Environment.GetEnvironmentVariable("XRAY_VALIDATION_EXE");
        var singbox = Environment.GetEnvironmentVariable("SINGBOX_VALIDATION_EXE");
        if (string.IsNullOrEmpty(xray) || string.IsNullOrEmpty(singbox)) Assert.Skip("Set both core executables.");
        var original = AppManager.Instance.Config;
        var directory = Path.Combine(Path.GetTempPath(), $"routing-bridge-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var manager = new CoreManager();
        var service = (XrayRoutingBridgeService)typeof(CoreManager)
            .GetField("_xrayRoutingBridges", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        var attached = 0;
        var pathsBefore = Directory.GetDirectories(Path.GetTempPath(), "freedom-xray-routing-*").ToHashSet();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        var token = timeout.Token;
        try
        {
            await using var primaryExit = new UdpInterceptionRuntimeTests.EchoSocksProxy();
            await using var secondaryExit = new UdpInterceptionRuntimeTests.EchoSocksProxy();
            using var rsa = RSA.Create(2048);
            var certRequest = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            certRequest.CertificateExtensions.Add(san.Build());
            using var certificate = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var certPath = Path.Combine(directory, "cert.pem");
            var keyPath = Path.Combine(directory, "key.pem");
            await File.WriteAllTextAsync(certPath, certificate.ExportCertificatePem(), token);
            await File.WriteAllTextAsync(keyPath, rsa.ExportPkcs8PrivateKeyPem(), token);
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var hy2Port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            udp.Close();
            var (context, node) = CreateContext(share!);
            context.Node.Port = hy2Port;
            context.Node.Cert = certificate.ExportCertificatePem();
            var hy2Json = $$$"""
                {"log":{"level":"error"},"inbounds":[{"type":"hysteria2","listen":"127.0.0.1",
                "listen_port":{{{hy2Port}}},"users":[{"name":"fixture","password":"{{{context.Node.Password}}}"}],
                "tls":{"enabled":true,"certificate_path":{{{JsonSerializer.Serialize(certPath)}}},
                "key_path":{{{JsonSerializer.Serialize(keyPath)}}}}}],
                "outbounds":[{"type":"socks","tag":"exit","server":"127.0.0.1","server_port":{{{primaryExit.Port}}}}],
                "route":{"final":"exit"}}
                """;
            await using var hy2 = await NativeCore.StartAsync(singbox!, hy2Json, directory, "hy2", token);
            var resolved = await CoreConfigContextBuilder.ResolveNodeAsync(context, node, false, true);
            resolved.Item2.Success.Should().BeTrue();
            var bridge = context.XrayRoutingBridges.Values.Single();
            NativeCore? server = null;
            try
            {
                if (!live)
                {
                    // Exercise the owned native forwarding path locally without public server dependencies.
                    bridge.Node.StreamSecurity = "";
                    bridge.Node.SetProtocolExtra(bridge.Node.GetProtocolExtra() with { Flow = "" });
                    bridge.Node.Address = Global.Loopback;
                    bridge.Node.Port = Utils.GetFreePort();
                    var json = $$$"""
                        {"log":{"loglevel":"error"},"inbounds":[{"listen":"127.0.0.1","port":{{{bridge.Node.Port}}},
                        "protocol":"vless","settings":{"clients":[{"id":"{{{node.Password}}}"}],"decryption":"none"},
                        "streamSettings":{"network":"raw"}}],
                        "outbounds":[{"protocol":"socks","settings":{"servers":[{"address":"127.0.0.1","port":{{{secondaryExit.Port}}}}]}}]}
                        """;
                    server = await NativeCore.StartAsync(xray!, json, directory, "vless-server", token);
                    await WaitPortAsync(bridge.Node.Port, token);
                }
                // Two exits share one helper, each with its own listener, password, and routing rule.
                var clone = JsonUtils.DeepCopy(bridge.Node);
                clone.IndexId = "secondary-two";
                var second = XrayRoutingBridge.Create(clone, context);
                context.XrayRoutingBridges.Add(clone.IndexId, second);
                second.SocksNode.Port.Should().NotBe(bridge.SocksNode.Port);
                second.SocksNode.Password.Should().NotBe(bridge.SocksNode.Password);
                var log = new ConcurrentQueue<string>();
                await service.StartAsync([context], xray!, (_, message) => { log.Enqueue(message); return Task.CompletedTask; },
                    _ => attached++, token);
                attached.Should().Be(1);
                manager.MainWorkingSet64.Should().Be(0);
                manager.AuxiliaryWorkingSet64.Should().BeGreaterThan(0);
                manager.WorkingSet64.Should().BeGreaterThan(0);
                var helperDirectories = Directory.GetDirectories(Path.GetTempPath(), "freedom-xray-routing-*").Except(pathsBefore).ToArray();
                helperDirectories.Should().ContainSingle();
                var helperJson = await File.ReadAllTextAsync(Path.Combine(helperDirectories[0], "routing.json"), token);
                var helperRoot = JsonNode.Parse(helperJson)!;
                helperRoot["inbounds"]!.AsArray().Count.Should().Be(2);
                await AssertRejectsUnauthenticatedAsync(bridge.SocksNode.Port, token);
                context.AllProxiesMap[RoutingNodeSelection.Reference(node.IndexId)] = resolved.Item1;
                var generated = new CoreConfigSingboxService(context).GenerateClientConfigContent();
                generated.Success.Should().BeTrue(generated.Msg);
                await using var client = await NativeCore.StartAsync(singbox!, generated.Data!.ToString()!,
                    directory, "main", token);
                var port = context.AppConfig.Inbound[0].LocalPort;
                await WaitPortAsync(port, token);
                bool? liveStunAvailable = null;
                if (live)
                {
                    using var handler = new SocketsHttpHandler
                    {
                        Proxy = new WebProxy($"socks5://127.0.0.1:{port}"), UseProxy = true,
                        ConnectTimeout = TimeSpan.FromSeconds(8)
                    };
                    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
                    foreach (var url in new[] { "https://www.gstatic.com/generate_204",
                                 "https://cp.cloudflare.com/generate_204", "https://www.gstatic.com/generate_204" })
                    {
                        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
                        ((int)response.StatusCode).Should().Be(204);
                    }
                    liveStunAvailable = await ServiceLib.Services.Privacy.UdpInterceptionService.ProbeExternalStunAsync(port);
                    primaryExit.ObservedTcp.Should().BeEmpty("matched public websites must use the VLESS exit");
                    await MixedCoreRoutingTests.TcpEchoAsync(port, "198.51.100.17", token);
                    primaryExit.ObservedTcp.Count.Should().Be(1);
                }
                else
                {
                    await MixedCoreRoutingTests.CheckPathsAsync(port, primaryExit, secondaryExit, token);
                    // Every listener belongs to the same process and supports authenticated forwarding.
                    using var handler = new SocketsHttpHandler
                    {
                        Proxy = new WebProxy($"socks5://127.0.0.1:{second.SocksNode.Port}")
                        {
                            Credentials = new NetworkCredential(second.SocksNode.Username, second.SocksNode.Password)
                        }
                    };
                    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
                    // The echo target returns the HTTP request, proving connection routing without a real website.
                    try { await http.GetAsync("http://service.test:54321/", token); } catch (HttpRequestException) { }
                    secondaryExit.ObservedTcp.Count.Should().BeGreaterThan(1);
                }
                var samples = new List<object>();
                for (var sample = 0; sample < 10; sample++)
                {
                    samples.Add(new { mainBytes = client.WorkingSet, helperBytes = service.WorkingSet64 });
                    await Task.Delay(100, token);
                }
                if (!live)
                {
                    await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
                    {
                        for (var index = 0; index < 12; index++)
                            await MixedCoreRoutingTests.TcpEchoAsync(port,
                                index % 2 == 0 ? "service.test" : "198.51.100.17", token);
                    }));
                    samples.Add(new { mainBytes = client.WorkingSet, helperBytes = service.WorkingSet64 });
                }
                var artifacts = Environment.GetEnvironmentVariable("VLESS_ROUTING_ARTIFACTS");
                if (!string.IsNullOrEmpty(artifacts))
                {
                    Directory.CreateDirectory(artifacts);
                    await File.WriteAllTextAsync(Path.Combine(artifacts, live ? "live-bridge.json" : "local-bridge.json"),
                        JsonSerializer.Serialize(new
                        {
                            mode = live ? "HY2-main-plus-Real-VLESS-Reality" : "HY2-main-plus-local-VLESS",
                            routed = true, helperProcesses = attached, helperExits = 2,
                            http204Responses = live ? 3 : 0, liveStunAvailable, samples
                        }, new JsonSerializerOptions { WriteIndented = true }), token);
                }
                await service.StopAsync();
                service.WorkingSet64.Should().Be(0);
                manager.WorkingSet64.Should().Be(0);
                helperDirectories.Should().OnlyContain(path => !Directory.Exists(path));
                Utils.IsTcpPortAvailable(bridge.SocksNode.Port, IPAddress.Loopback).Should().BeTrue();
                Utils.IsUdpPortAvailable(bridge.SocksNode.Port, IPAddress.Loopback).Should().BeTrue();
                var primaryCount = primaryExit.ObservedTcp.Count;
                using (var failureTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                {
                    var failed = () => MixedCoreRoutingTests.TcpEchoAsync(port, "service.test", failureTimeout.Token);
                    await failed.Should().ThrowAsync<Exception>();
                }
                primaryExit.ObservedTcp.Count.Should().Be(primaryCount, "a stopped helper must never fall back to HY2");
                if (!live)
                {
                    await service.StartAsync([context], xray!, null, cancellationToken: token);
                    await MixedCoreRoutingTests.TcpEchoAsync(port, "service.test", token);
                    await service.StopAsync();
                    using var occupied = new TcpListener(IPAddress.Loopback, 0);
                    occupied.Start();
                    var blocked = XrayRoutingBridge.Create(clone, context);
                    blocked.SocksNode.Port = ((IPEndPoint)occupied.LocalEndpoint).Port;
                    var invalidContext = context with
                    {
                        XrayRoutingBridges = new() { ["blocked"] = blocked }
                    };
                    var start = () => service.StartAsync([context, invalidContext], xray!, null, cancellationToken: token);
                    await start.Should().ThrowAsync<Exception>();
                    service.WorkingSet64.Should().Be(0);
                    Utils.IsTcpPortAvailable(bridge.SocksNode.Port, IPAddress.Loopback).Should().BeTrue();
                    Directory.GetDirectories(Path.GetTempPath(), "freedom-xray-routing-*").Except(pathsBefore).Should().BeEmpty();
                }
            }
            finally { if (server != null) await server.DisposeAsync(); }
        }
        finally
        {
            await service.StopAsync();
            CoreConfigTestFactory.BindAppManagerConfig(original);
            AppManager.Instance.Reset();
            Directory.Delete(directory, true);
        }
    }

    private static async Task AssertRejectsUnauthenticatedAsync(int port, CancellationToken token)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, token);
        var reply = new byte[2];
        await stream.ReadExactlyAsync(reply, token);
        reply.Should().Equal(5, 255);
    }

    private static (CoreConfigContext Context, ProfileItem Secondary) CreateContext(string share)
    {
        var config = CoreConfigTestFactory.CreateConfig(ECoreType.sing_box);
        config.GuiItem.EnableUdpInterception = false;
        config.CoreBasicItem.LogEnabled = false;
        config.CoreBasicItem.EnableCacheFile4Sbox = false;
        config.Inbound[0].LocalPort = Utils.GetFreePort();
        config.Inbound[0].SniffingEnabled = false;
        CoreConfigTestFactory.BindAppManagerConfig(config);
        AppManager.Instance.Reset();
        var main = new ProfileItem
        {
            IndexId = "primary", ConfigType = EConfigType.Hysteria2, CoreType = ECoreType.sing_box,
            Address = Global.Loopback, Port = 24432, Password = Guid.NewGuid().ToString("N"),
            StreamSecurity = "tls", Sni = "localhost", Network = "raw", Remarks = "test-hy2"
        };
        main.SetProtocolExtra(main.GetProtocolExtra() with { UpMbps = 0, DownMbps = 0 });
        var node = VLESSFmt.Resolve(share, out _)!;
        node.IndexId = "secondary";
        node.Remarks = "test-vless";
        node.CoreType = ECoreType.Xray;
        var context = CoreConfigTestFactory.CreateContext(config, main, ECoreType.sing_box);
        context.RoutingItem!.RuleSet = JsonUtils.Serialize(new List<RulesItem>
        {
            new() { Domain = ["full:service.test", "full:www.gstatic.com", "full:cp.cloudflare.com",
                    "full:stun.l.google.com", "full:stun.cloudflare.com"],
                Ip = ["1.1.1.1/32"], OutboundTag = RoutingNodeSelection.Reference(node.IndexId) },
            new() { Network = "tcp,udp", OutboundTag = Global.ProxyTag }
        });
        return (context, node);
    }

    private static async Task WaitPortAsync(int port, CancellationToken token)
    {
        for (var index = 0; index < 100; index++)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                return;
            }
            catch (SocketException) { await Task.Delay(50, token); }
        }
        throw new TimeoutException("Test core listener did not start.");
    }

    private sealed class NativeCore : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly Task<string> _output;
        private readonly Task<string> _error;
        private NativeCore(Process process)
        {
            _process = process;
            _output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            _error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        }

        public static async Task<NativeCore> StartAsync(string executable, string json, string directory,
            string name, CancellationToken token)
        {
            var path = Path.Combine(directory, name + ".json");
            await File.WriteAllTextAsync(path, json, token);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = directory
            };
            foreach (var arg in new[] { "run", "-c", path }) start.ArgumentList.Add(arg);
            return new(Process.Start(start)!);
        }

        public long WorkingSet
        {
            get { _process.Refresh(); return _process.WorkingSet64; }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited) _process.Kill(true);
            await _process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(_output, _error);
            _process.Dispose();
        }
    }
}
