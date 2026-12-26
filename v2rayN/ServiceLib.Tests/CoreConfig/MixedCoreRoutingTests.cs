using AwesomeAssertions;
using ServiceLib.UdpTest;
using System.Buffers.Binary;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace ServiceLib.Tests.CoreConfig;

[Collection("UDP interception config")]
public class MixedCoreRoutingTests
{
    [Theory]
    [InlineData("raw")]
    [InlineData("ws")]
    [InlineData("grpc")]
    [InlineData("httpupgrade")]
    public async Task SingboxHy2_ShouldGenerateVmessRuleRegardlessOfSavedXrayPreference(string transport)
    {
        var context = CreateContext(24561, "test-auth", string.Empty);
        var vmess = CoreConfigTestFactory.CreateVmessNode(ECoreType.Xray, "secondary", "vmess");
        vmess.Network = transport;
        vmess.SetTransportExtra(vmess.GetTransportExtra() with { Path = "/routing-test" });
        (await CoreConfigContextBuilder.ResolveNodeAsync(context, vmess, false)).Item2.Success.Should().BeTrue();
        context.AllProxiesMap["node:secondary"] = vmess;
        var generated = new CoreConfigSingboxService(context).GenerateClientConfigContent();
        generated.Success.Should().BeTrue(generated.Msg);
        var root = JsonNode.Parse(generated.Data!.ToString()!)!;
        var outbounds = root["outbounds"]!.AsArray();
        outbounds.Should().Contain(item => item!["type"]!.GetValue<string>() == "hysteria2");
        var secondary = outbounds.Single(item => item!["type"]!.GetValue<string>() == "vmess")!;
        secondary["uuid"]!.GetValue<string>().Should().Be(vmess.Password);
        vmess.CoreType.Should().Be(ECoreType.Xray);
        root["route"]!["rules"]!.AsArray().Any(item =>
            item!["domain"] is JsonArray domains && domains.Any(domain => domain!.GetValue<string>() == "service.test")
            && item["outbound"]!.GetValue<string>() == secondary["tag"]!.GetValue<string>()).Should().BeTrue();
        await PrivacyRoutingTests.CheckCoreIfConfigured(generated.Data.ToString()!,
            "SINGBOX_VALIDATION_EXE", ["check", "-c"]);
    }

    [Theory]
    [InlineData("kcp")]
    [InlineData("xhttp")]
    public async Task SingboxHy2_ShouldRejectUnsupportedVmessTransportBeforeStartingAnyCore(string transport)
    {
        var context = CreateContext(24561, "test-auth", string.Empty);
        var vmess = CoreConfigTestFactory.CreateVmessNode(ECoreType.Xray, "secondary", "vmess");
        vmess.Network = transport;
        var (_, validation) = await CoreConfigContextBuilder.ResolveNodeAsync(context, vmess, false);
        validation.Success.Should().BeFalse();
        validation.Errors.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ActualHy2AndVmess_ShouldRouteTcpAndUdpWithOneCoreOrAnExplicitSocksSidecar()
    {
        var singbox = Environment.GetEnvironmentVariable("SINGBOX_VALIDATION_EXE");
        var xray = Environment.GetEnvironmentVariable("XRAY_VALIDATION_EXE");
        if (string.IsNullOrEmpty(singbox) || string.IsNullOrEmpty(xray))
            Assert.Skip("Set SINGBOX_VALIDATION_EXE and XRAY_VALIDATION_EXE for the loopback experiment.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var directory = Path.Combine(Path.GetTempPath(), $"mixed-routing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var results = new List<object>();
        try
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var certPath = Path.Combine(directory, "test-cert.pem");
            var keyPath = Path.Combine(directory, "test-key.pem");
            await File.WriteAllTextAsync(certPath, certificate.ExportCertificatePem(), token);
            await File.WriteAllTextAsync(keyPath, rsa.ExportPkcs8PrivateKeyPem(), token);
            await using var primaryExit = new UdpInterceptionRuntimeTests.EchoSocksProxy();
            await using var secondaryExit = new UdpInterceptionRuntimeTests.EchoSocksProxy();
            using var udpReservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var hy2Port = ((IPEndPoint)udpReservation.Client.LocalEndPoint!).Port;
            udpReservation.Close();
            var vmessPort = Utils.GetFreePort();
            var uuid = Guid.NewGuid().ToString();
            var auth = Guid.NewGuid().ToString("N");
            var hy2Server = JsonNode.Parse($$$"""
                {"log":{"level":"error"},"inbounds":[{"type":"hysteria2","listen":"127.0.0.1",
                "listen_port":{{{hy2Port}}},"users":[{"name":"fixture","password":"{{{auth}}}"}],
                "tls":{"enabled":true,"certificate_path":{{{JsonSerializer.Serialize(certPath)}}},
                "key_path":{{{JsonSerializer.Serialize(keyPath)}}} } }],
                "outbounds":[{"type":"socks","tag":"exit","server":"127.0.0.1","server_port":{{{primaryExit.Port}}}}],
                "route":{"final":"exit"}}
                """)!;
            var vmessServer = JsonNode.Parse($$$"""
                {"log":{"loglevel":"error"},"inbounds":[{"listen":"127.0.0.1","port":{{{vmessPort}}},
                "protocol":"vmess","settings":{"clients":[{"id":"{{{uuid}}}","alterId":0}]},
                "streamSettings":{"network":"tcp"} }],
                "outbounds":[{"protocol":"socks","tag":"exit",
                "settings":{"servers":[{"address":"127.0.0.1","port":{{{secondaryExit.Port}}} } ] } } ] }
                """)!;
            await using var hy2 = await TestCore.StartAsync(singbox!, hy2Server.ToJsonString(), directory, "hy2-server", token);
            await using var vmessServerProcess = await TestCore.StartAsync(xray!, vmessServer.ToJsonString(), directory, "vmess-server", token);
            await WaitForPortAsync(vmessPort, token);
            for (var round = 0; round < 3; round++)
            {
                // Alternate order so the same mode does not always receive the cold start.
                foreach (var dual in round % 2 == 0 ? new[] { false, true } : new[] { true, false })
                {
                    var context = CreateContext(hy2Port, auth, certificate.ExportCertificatePem());
                    var secondary = CoreConfigTestFactory.CreateVmessNode(ECoreType.Xray, "secondary", "vmess");
                    secondary.Address = "127.0.0.1";
                    secondary.Port = vmessPort;
                    secondary.Password = uuid;
                    TestCore? sidecar = null;
                    try
                    {
                        if (dual)
                        {
                            var sidecarPort = Utils.GetFreePort();
                            var sidecarConfig = JsonNode.Parse($$$"""
                                {"log":{"loglevel":"error"},"inbounds":[{"listen":"127.0.0.1",
                                "port":{{{sidecarPort}}},"protocol":"socks","settings":{"auth":"password",
                                "accounts":[{"user":"fixture","pass":"{{{auth}}}"}],"udp":true}}],
                                "outbounds":[{"protocol":"vmess","settings":{"vnext":[{"address":"127.0.0.1",
                                "port":{{{vmessPort}}},"users":[{"id":"{{{uuid}}}","alterId":0,"security":"auto"}]}]},
                                "streamSettings":{"network":"tcp"} }]}
                                """)!;
                            sidecar = await TestCore.StartAsync(xray!, sidecarConfig.ToJsonString(), directory,
                                $"sidecar-{round}", token);
                            await WaitForPortAsync(sidecarPort, token);
                            secondary = CoreConfigTestFactory.CreateSocksNode(ECoreType.sing_box, "secondary", "vmess");
                            secondary.Port = sidecarPort;
                            secondary.Username = "fixture";
                            secondary.Password = auth;
                        }
                        context.AllProxiesMap["node:secondary"] = secondary;
                        var generated = new CoreConfigSingboxService(context).GenerateClientConfigContent();
                        generated.Success.Should().BeTrue(generated.Msg);
                        var json = generated.Data!.ToString()!;
                        await using var client = await TestCore.StartAsync(singbox!, json, directory,
                            $"client-{round}-{dual}", token);
                        var port = context.AppConfig.Inbound[0].LocalPort;
                        await WaitForPortAsync(port, token);
                        await CheckPathsAsync(port, primaryExit, secondaryExit, token);
                        var idle = await SampleAsync(client, sidecar, 15, token);
                        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
                        {
                            for (var index = 0; index < 40; index++)
                            {
                                await TcpEchoAsync(port, index % 2 == 0 ? "service.test" : "198.51.100.17", token);
                                await Task.Delay(5, token);
                            }
                        }, token)).ToArray();
                        var loaded = await SampleAsync(client, sidecar, 20, token);
                        await Task.WhenAll(workers);
                        results.Add(new { round, mode = dual ? "singbox-plus-xray" : "singbox-only", idle, loaded,
                            tcpConnections = 320, payloadBytesPerConnection = 4096, routesVerified = true });
                    }
                    finally { if (sidecar != null) await sidecar.DisposeAsync(); }
                }
            }
            var artifacts = Environment.GetEnvironmentVariable("MIXED_ROUTING_ARTIFACTS");
            if (!string.IsNullOrEmpty(artifacts))
            {
                Directory.CreateDirectory(artifacts);
                await File.WriteAllTextAsync(Path.Combine(artifacts, "memory-and-routing.json"),
                    JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }), token);
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static CoreConfigContext CreateContext(int hy2Port, string auth, string certificate)
    {
        var config = CoreConfigTestFactory.CreateConfig(ECoreType.sing_box);
        config.GuiItem.EnableUdpInterception = false;
        config.Inbound[0].LocalPort = Utils.GetFreePort();
        config.Inbound[0].SniffingEnabled = false;
        CoreConfigTestFactory.BindAppManagerConfig(config);
        AppManager.Instance.Reset();
        var main = new ProfileItem
        {
            IndexId = "primary", ConfigType = EConfigType.Hysteria2, CoreType = ECoreType.sing_box,
            Address = "127.0.0.1", Port = hy2Port, Password = auth, Network = "raw",
            StreamSecurity = "tls", Sni = "localhost", Cert = certificate, Remarks = "hy2"
        };
        main.SetProtocolExtra(main.GetProtocolExtra() with { UpMbps = 0, DownMbps = 0 });
        var context = CoreConfigTestFactory.CreateContext(config, main, ECoreType.sing_box);
        context.RoutingItem!.RuleSet = JsonUtils.Serialize(new List<RulesItem>
        {
            new() { Domain = ["full:service.test"], Ip = ["1.1.1.1/32"], OutboundTag = "node:secondary" },
            new() { Network = "tcp,udp", OutboundTag = Global.ProxyTag }
        });
        return context;
    }

    internal static async Task CheckPathsAsync(int port, UdpInterceptionRuntimeTests.EchoSocksProxy primary,
        UdpInterceptionRuntimeTests.EchoSocksProxy secondary, CancellationToken token)
    {
        var primaryTcp = primary.ObservedTcp.Count;
        var secondaryTcp = secondary.ObservedTcp.Count;
        var primaryUdp = primary.Observed.Count;
        var secondaryUdp = secondary.Observed.Count;
        await TcpEchoAsync(port, "service.test", token);
        secondary.ObservedTcp.Count.Should().Be(secondaryTcp + 1);
        primary.ObservedTcp.Count.Should().Be(primaryTcp);
        await TcpEchoAsync(port, "198.51.100.17", token);
        primary.ObservedTcp.Count.Should().Be(primaryTcp + 1);
        foreach (var host in new[] { "1.1.1.1", "198.51.100.17" })
        {
            using var channel = new Socks5UdpChannel("127.0.0.1", port);
            (await channel.EstablishUdpAssociationAsync(token)).Should().BeTrue();
            var payload = Encoding.ASCII.GetBytes(host);
            await channel.SendAsync(host, 54321, payload);
            var (_, reply) = await channel.ReceiveAsync(token);
            reply.Should().Equal(payload);
        }
        secondary.Observed.Count.Should().Be(secondaryUdp + 1);
        primary.Observed.Count.Should().Be(primaryUdp + 1);
    }

    internal static async Task TcpEchoAsync(int port, string host, CancellationToken token)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, token);
        var method = new byte[2];
        await stream.ReadExactlyAsync(method, token);
        method.Should().Equal(5, 0);
        var address = Encoding.ASCII.GetBytes(host);
        var request = new byte[address.Length + 7];
        request[0] = 5;
        request[1] = 1;
        request[3] = 3;
        request[4] = (byte)address.Length;
        address.CopyTo(request, 5);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(request.Length - 2), 54321);
        await stream.WriteAsync(request, token);
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        header[1].Should().Be(0);
        var length = header[3] switch { 1 => 4, 4 => 16, _ => throw new InvalidDataException("Unexpected SOCKS reply.") };
        await stream.ReadExactlyAsync(new byte[length + 2], token);
        var payload = new byte[4096];
        Random.Shared.NextBytes(payload);
        await stream.WriteAsync(payload, token);
        var reply = new byte[payload.Length];
        await stream.ReadExactlyAsync(reply, token);
        reply.Should().Equal(payload);
    }

    private sealed record MemoryPoint(long WorkingSet, long PrivateBytes);
    private sealed record MemorySamples(MemoryPoint[] Main, MemoryPoint[] Auxiliary);

    private static async Task<MemorySamples> SampleAsync(TestCore main, TestCore? auxiliary, int count, CancellationToken token)
    {
        var first = new List<MemoryPoint>();
        var second = new List<MemoryPoint>();
        for (var index = 0; index < count; index++)
        {
            first.Add(main.Memory());
            if (auxiliary != null) second.Add(auxiliary.Memory());
            await Task.Delay(100, token);
        }
        return new(first.ToArray(), second.ToArray());
    }

    private static async Task WaitForPortAsync(int port, CancellationToken token)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            try
            {
                using var socket = new TcpClient();
                await socket.ConnectAsync(IPAddress.Loopback, port, token);
                return;
            }
            catch (SocketException) { await Task.Delay(50, token); }
        }
        throw new TimeoutException($"Loopback core did not listen on {port}.");
    }

    private sealed class TestCore : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly Task<string> _output;
        private readonly Task<string> _error;
        private readonly string _path;

        private TestCore(Process process, string path)
        {
            _process = process;
            _path = path;
            _output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            _error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        }

        public static async Task<TestCore> StartAsync(string executable, string json, string directory,
            string name, CancellationToken token)
        {
            var path = Path.Combine(directory, name + ".json");
            await File.WriteAllTextAsync(path, json, token);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = directory
            };
            foreach (var argument in new[] { "run", "-c", path }) start.ArgumentList.Add(argument);
            return new(Process.Start(start)!, path);
        }

        public MemoryPoint Memory()
        {
            _process.Refresh();
            _process.HasExited.Should().BeFalse();
            return new(_process.WorkingSet64, _process.PrivateMemorySize64);
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited) _process.Kill(true);
            await _process.WaitForExitAsync(CancellationToken.None);
            var log = await _output + Environment.NewLine + await _error;
            var artifacts = Environment.GetEnvironmentVariable("MIXED_ROUTING_ARTIFACTS");
            if (!string.IsNullOrEmpty(artifacts))
            {
                Directory.CreateDirectory(artifacts);
                await File.WriteAllTextAsync(Path.Combine(artifacts, Path.GetFileNameWithoutExtension(_path) + ".log"), log);
            }
            _process.Dispose();
        }
    }
}
