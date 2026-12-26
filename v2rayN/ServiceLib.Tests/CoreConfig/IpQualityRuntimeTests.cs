using ServiceLib.Services.IpQuality;
using Xunit;

namespace ServiceLib.Tests.CoreConfig;

/// <summary>Offline end-to-end: real proxy cores, separate fake egresses, real HTTP and SOCKS sockets.</summary>
[Collection("UDP interception config")]
public sealed class IpQualityRuntimeTests
{
    [Theory]
    [InlineData(ECoreType.Xray, "XRAY_VALIDATION_EXE")]
    [InlineData(ECoreType.sing_box, "SINGBOX_VALIDATION_EXE")]
    public async Task ActiveCoreIpLookupUsesTheSelectedNodeDespiteDirectRule(ECoreType core, string executableVariable)
    {
        var executable = Environment.GetEnvironmentVariable(executableVariable);
        if (string.IsNullOrEmpty(executable)) Assert.Skip($"Set {executableVariable} to exercise the real proxy core.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        await using var upstream = new EgressServer("203.0.113.3", "isp");
        using var mainListener = new TcpListener(IPAddress.Loopback, 0);
        using var diagnosticListener = new TcpListener(IPAddress.Loopback, 0);
        mainListener.Start();
        diagnosticListener.Start();
        var diagnosticPort = ((IPEndPoint)diagnosticListener.LocalEndpoint).Port;
        var config = CoreConfigTestFactory.CreateConfig(core);
        config.Inbound[0].LocalPort = ((IPEndPoint)mainListener.LocalEndpoint).Port;
        config.RoutingBasicItem.CustomRules =
        [
            new() { Domain = ["domain:quality.fixture.test"], OutboundTag = Global.DirectTag }
        ];
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var node = CoreConfigTestFactory.CreateSocksNode(core);
        node.Port = upstream.Port;
        node.Username = node.Password = "";
        var context = CoreConfigTestFactory.CreateContext(config, node, core) with { OutboundIpPort = diagnosticPort };
        var generated = core == ECoreType.Xray
            ? new CoreConfigV2rayService(context).GenerateClientConfigContent()
            : new CoreConfigSingboxService(context).GenerateClientConfigContent();
        Assert.True(generated.Success, generated.Msg);

        var directory = Directory.CreateTempSubdirectory("freedom-active-ip-");
        var path = Path.Combine(directory.FullName, "config.json");
        try
        {
            await File.WriteAllTextAsync(path, generated.Data.ToString(), token);
            var coreLog = new ConcurrentQueue<string>();
            using var process = new ProcessService(executable, $"run -c \"{path}\"", directory.FullName,
                true, false, null, null, logWriter: coreLog.Enqueue);
            mainListener.Stop();
            diagnosticListener.Stop();
            Func<Task<ProcessService?>> start = async () => { await process.StartAsync(); return process; };
            Assert.True(ReferenceEquals(process, await StartTestCore(start, () => [diagnosticPort], token)),
                string.Join(Environment.NewLine, coreLog));
            using var client = new HttpClient(new OfflineHttpHandler(diagnosticPort));
            using var response = await client.GetAsync("http://quality.fixture.test/?format=json", token);
            response.EnsureSuccessStatusCode();
            Assert.Contains("203.0.113.3", await response.Content.ReadAsStringAsync(token));
            Assert.Contains("quality.fixture.test", upstream.Hosts);
            await process.StopAsync();
            using var socket = new TcpClient();
            await Assert.ThrowsAsync<SocketException>(async () => await socket.ConnectAsync(IPAddress.Loopback, diagnosticPort, token));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(ECoreType.Xray, "XRAY_VALIDATION_EXE")]
    [InlineData(ECoreType.sing_box, "SINGBOX_VALIDATION_EXE")]
    public async Task RealCoreBatchUsesEachNodesEgressAndReleasesTemporaryResources(ECoreType core, string executableVariable)
    {
        var executable = Environment.GetEnvironmentVariable(executableVariable);
        if (string.IsNullOrEmpty(executable)) Assert.Skip($"Set {executableVariable} to exercise the real proxy core.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        await using var first = new EgressServer("203.0.113.1", "isp");
        await using var second = new EgressServer("203.0.113.2", "hosting");
        var config = CoreConfigTestFactory.CreateConfig(core);
        config.SpeedTestItem.SpeedPingTestUrl = "http://latency.fixture.test/probe";
        // These user rules would redirect the probes if inherited by a test configuration.
        config.RoutingBasicItem.CustomRules = [new() { Id = "wrong", Domain = ["domain:fixture.test"], OutboundTag = Global.DirectTag }];
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var nodes = new[] { first.Port, second.Port }.Select((port, index) =>
        {
            var node = CoreConfigTestFactory.CreateSocksNode(core, "quality-" + index);
            node.Port = port;
            node.Username = node.Password = "";
            return node;
        }).ToList();
        var context = CoreConfigTestFactory.CreateContext(config, nodes[0], core);
        context.AllProxiesMap[nodes[1].IndexId] = nodes[1];
        var selected = nodes.Select(node => new ServerTestItem
        {
            IndexId = node.IndexId, Profile = node, Address = node.Address, Port = node.Port, CoreType = core, ConfigType = node.ConfigType
        }).ToList();
        var generated = core == ECoreType.Xray
            ? new CoreConfigV2rayService(context).GenerateClientSpeedtestConfig(selected)
            : new CoreConfigSingboxService(context).GenerateClientSpeedtestConfig(selected);
        Assert.True(generated.Success);
        var directory = Path.Combine(Path.GetTempPath(), "ip-quality-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "test.json");
        await File.WriteAllTextAsync(path, generated.Data.ToString(), token);
        using var process = new ProcessService(executable!, $"run -c \"{path}\"", directory, false, false, null, null);
        typeof(ProcessService).GetProperty("TemporaryConfigPath", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(process, path);
        try
        {
            Func<Task<ProcessService?>> start = async () => { await process.StartAsync(); return process; };
            var startup = StartTestCore(start, () => selected.Select(item => item.Port).ToArray(), token);
            Assert.Same(process, await startup);
            var probe = new NodeIpQualityProbe(new(), port => new HttpClient(new OfflineHttpHandler(port)));
            var latencies = new List<int>();
            foreach (var item in selected)
                latencies.Add(await ConnectionHandler.GetRealPingTime(new WebProxy($"socks5://127.0.0.1:{item.Port}"), cancellationToken: token));
            Assert.All(latencies, delay => Assert.True(delay > 0));
            var results = await Task.WhenAll(selected.Select(item => probe.DetectAsync(item.Port, token)));
            Assert.Equal("203.0.113.1", results[0].Quality.Ip);
            Assert.Equal(IpNetworkType.Residential, results[0].Quality.Type);
            Assert.Equal("203.0.113.2", results[1].Quality.Ip);
            Assert.Equal(IpNetworkType.Hosting, results[1].Quality.Type);
            // Provider failure still leaves both measured latencies intact.
            first.FailQuality = second.FailQuality = true;
            var failedProbe = new NodeIpQualityProbe(new(), port => new HttpClient(new OfflineHttpHandler(port)));
            var failed = await failedProbe.DetectAsync(selected[0].Port, token);
            Assert.Equal(IpQualityGrade.Unknown, failed.Quality.Grade);
            Assert.All(latencies, delay => Assert.True(delay > 0));
            Assert.Contains(first.Hosts, host => host == "quality.fixture.test");
            Assert.Contains(second.Hosts, host => host == "quality.fixture.test");
        }
        finally
        {
            await process.StopAsync();
            process.Dispose();
            Assert.False(File.Exists(path));
            foreach (var item in selected)
            {
                using var socket = new TcpClient();
                await Assert.ThrowsAsync<SocketException>(async () => await socket.ConnectAsync(IPAddress.Loopback, item.Port, token));
            }
            Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task CancelingTemporaryCoreStartupKillsProcessDeletesConfigAndReleasesStartupGate()
    {
        var path = Path.Combine(Path.GetTempPath(), "ip-quality-cancel-" + Guid.NewGuid() + ".json");
        await File.WriteAllTextAsync(path, "{}", TestContext.Current.CancellationToken);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var process = new ProcessService("powershell.exe",
            "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 30\"", Path.GetTempPath(), false, false, null, null);
        typeof(ProcessService).GetProperty("TemporaryConfigPath", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(process, path);
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task<ProcessService?>> start = async () =>
        {
            await process.StartAsync(); started.SetResult(process.Id); return process;
        };
        var pending = StartTestCore(start, () => [Utils.GetFreePort()], cancel.Token);
        var pid = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(File.Exists(path));
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        var gate = (SemaphoreSlim)typeof(CoreManager).GetField("_speedtestStartup", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Assert.Equal(1, gate.CurrentCount);
    }

    private static Task<ProcessService?> StartTestCore(Func<Task<ProcessService?>> start, Func<int[]> ports, CancellationToken token) =>
        (Task<ProcessService?>)typeof(CoreManager).GetMethod("StartTestCoreAsync", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [start, ports, token])!;

    // Only the test transport rewrites HTTPS to an offline HTTP fixture. Production clients keep TLS enabled.
    private sealed class OfflineHttpHandler(int port) : DelegatingHandler(new SocketsHttpHandler
    {
        UseProxy = true, Proxy = new WebProxy($"socks5://127.0.0.1:{port}"), AllowAutoRedirect = false
    })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new UriBuilder(request.RequestUri!) { Scheme = "http", Port = 80, Host = "quality.fixture.test" }.Uri;
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class EgressServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly ConcurrentBag<Task> _connections = [];
        private readonly Task _accept;
        private readonly string _ip;
        private readonly string _type;
        public bool FailQuality { get; set; }
        public ConcurrentBag<string> Hosts { get; } = [];
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public EgressServer(string ip, string type)
        {
            _ip = ip; _type = type;
            _listener.Start();
            _accept = Accept();
        }
        private async Task Accept()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_lifetime.Token);
                    _connections.Add(Serve(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }
        private async Task Serve(TcpClient client)
        {
            using (client)
            try
            {
                var token = _lifetime.Token;
                var stream = client.GetStream();
                var header = new byte[2];
                await stream.ReadExactlyAsync(header, token);
                await stream.ReadExactlyAsync(new byte[header[1]], token);
                await stream.WriteAsync(new byte[] { 5, 0 }, token);
                var request = new byte[4];
                await stream.ReadExactlyAsync(request, token);
                var size = request[3] switch
                {
                    1 => 4, 4 => 16, 3 => await ReadByte(stream, token), _ => throw new IOException()
                };
                var address = new byte[size];
                await stream.ReadExactlyAsync(address, token);
                await stream.ReadExactlyAsync(new byte[2], token);
                Hosts.Add(request[3] == 3 ? Encoding.ASCII.GetString(address) : new IPAddress(address).ToString());
                await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, token);
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                var line = await reader.ReadLineAsync(token);
                if (line == null) return;
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token))) { }
                var discovery = line.Contains("/?format=json");
                var body = FailQuality && !discovery ? "{}"
                    : $$"""{"ip":"{{_ip}}","type":"{{_type}}","aso":"Offline Fixture","asn":64500,"country_code":"US","org":"Offline Fixture","status":"success","hosting":{{(_type == "hosting" ? "true" : "false")}}}""";
                var payload = Encoding.UTF8.GetBytes(body);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: {payload.Length}\r\n\r\n"), token);
                await stream.WriteAsync(payload, token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
        }
        private static async Task<int> ReadByte(Stream stream, CancellationToken token)
        {
            var buffer = new byte[1]; await stream.ReadExactlyAsync(buffer, token); return buffer[0];
        }
        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            _listener.Stop();
            await _accept;
            await Task.WhenAll(_connections);
            _lifetime.Dispose();
        }
    }
}
