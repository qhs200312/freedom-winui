using System.Buffers.Binary;
using ServiceLib.UdpTest;
using Xunit;

namespace ServiceLib.Tests.CoreConfig;

[Collection("UDP interception config")]
public sealed class WebsiteRoutingRuntimeTests
{
    [Theory]
    [InlineData(ECoreType.Xray, "XRAY_VALIDATION_EXE")]
    [InlineData(ECoreType.sing_box, "SINGBOX_VALIDATION_EXE")]
    public async Task ServiceFamilyTcpInterceptedUdpAndDnsUseJapanWhileUnrelatedTrafficUsesMain(
        ECoreType core, string executableVariable)
    {
        var executable = Environment.GetEnvironmentVariable(executableVariable);
        if (string.IsNullOrEmpty(executable)) Assert.Skip($"Set {executableVariable} for offline actual-core verification.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        await using var main = new UdpInterceptionRuntimeTests.EchoSocksProxy(packet => DnsAnswer(packet, "203.0.113.11"));
        await using var japan = new UdpInterceptionRuntimeTests.EchoSocksProxy(packet => DnsAnswer(packet, "203.0.113.22"));
        var context = WebsiteRoutingTests.CreateContext(core);
        context.AppConfig.GuiItem.ProxyStunTraffic = false;
        context.AppConfig.Inbound[0].LocalPort = Utils.GetFreePort();
        context.AppConfig.SimpleDNSItem.RemoteDNS = "9.9.9.9";
        context.Node.Port = main.Port;
        context.Node.Username = context.Node.Password = "";
        var selected = context.AllProxiesMap["node:japan"];
        selected.Port = japan.Port;
        selected.Username = selected.Password = "";
        AppManager.Instance.Reset();
        AppManager.Instance.EnsureLocalPortsAvailable(includeUdpInterception: true);
        var normalPort = context.AppConfig.Inbound[0].LocalPort;
        var interceptedPort = AppManager.Instance.GetLocalPort(EInboundProtocol.udpInterception);
        using var portProbe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var dnsPort = ((IPEndPoint)portProbe.Client.LocalEndPoint!).Port;
        portProbe.Close();
        var root = JsonNode.Parse(UdpInterceptionRoutingTests.Generate(context))!;
        AddDnsFixture(root, core, dnsPort);
        var directory = Path.Combine(Path.GetTempPath(), "website-routing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Process? process = null;
        Task<string>? stdout = null;
        Task<string>? stderr = null;
        try
        {
            var path = Path.Combine(directory, "config.json");
            await File.WriteAllTextAsync(path, root.ToJsonString(), token);
            var start = new ProcessStartInfo(executable!)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = directory
            };
            foreach (var argument in new[] { "run", "-c", path }) start.ArgumentList.Add(argument);
            process = Process.Start(start)!;
            stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            Assert.True(await ServiceLib.Services.Privacy.UdpInterceptionService.ProbeLocalUdpAsync(normalPort));

            foreach (var host in new[] { "special.fanza.jp", "accounts.dmm.com", "api.dmm.co.jp", "cdn.dmm.com" })
                await TcpProbe(normalPort, host, host, token);
            await TcpProbe(normalPort, "unrelated.fixture.test", "unrelated.fixture.test", token);
            Assert.Equal(4, japan.ObservedTcp.Count);
            Assert.Single(main.ObservedTcp);

            // A transparent/intercepted connection may contain an IP instead of a SOCKS hostname.
            // Its HTTP Host must still select the website exit after sniffing.
            await TcpProbe(interceptedPort, "198.51.100.9", "accounts.dmm.com", token);
            Assert.Equal(5, japan.ObservedTcp.Count);
            Assert.Single(main.ObservedTcp);

            foreach (var host in new[] { "accounts.dmm.com", "unrelated.fixture.test" })
            {
                // A SOCKS UDP association is a routed flow; use a separate flow for each destination.
                using var udp = new Socks5UdpChannel(Global.Loopback, interceptedPort);
                Assert.True(await udp.EstablishUdpAssociationAsync(token));
                var payload = Encoding.ASCII.GetBytes("udp-route-check");
                await udp.SendAsync(host, 54321, payload);
                var (_, reply) = await udp.ReceiveAsync(token);
                Assert.Equal(payload, reply);
            }
            Assert.Contains(japan.Observed, observed => observed.Host == "accounts.dmm.com");
            Assert.Contains(main.Observed, observed => observed.Host == "unrelated.fixture.test");

            foreach (var host in new[] { "special.fanza.jp", "accounts.dmm.com", "api.dmm.co.jp" })
                await Resolve(dnsPort, host, "203.0.113.22", token);
            await Resolve(dnsPort, "unrelated-dns.fixture.test", "203.0.113.11", token);
            Assert.Contains(japan.Observed, observed => observed.Host == "9.9.9.9" && observed.Port == 53);
            Assert.Contains(main.Observed, observed => observed.Host == "9.9.9.9" && observed.Port == 53);
        }
        finally
        {
            if (process != null)
            {
                if (!process.HasExited) process.Kill(true);
                await process.WaitForExitAsync(CancellationToken.None);
                var log = await stdout! + Environment.NewLine + await stderr!;
                var artifacts = Environment.GetEnvironmentVariable("WEBSITE_ROUTING_ARTIFACTS");
                if (!string.IsNullOrEmpty(artifacts))
                {
                    Directory.CreateDirectory(artifacts);
                    await File.WriteAllTextAsync(Path.Combine(artifacts, core + "-runtime.log"), log, CancellationToken.None);
                    await File.WriteAllTextAsync(Path.Combine(artifacts, core + "-config.json"), root.ToJsonString(), CancellationToken.None);
                }
                process.Dispose();
            }
            File.Delete(Path.Combine(directory, "config.json"));
            Directory.Delete(directory);
        }
    }

    private static void AddDnsFixture(JsonNode root, ECoreType core, int port)
    {
        if (core == ECoreType.Xray)
        {
            root["inbounds"]!.AsArray().Add(JsonNode.Parse($$$"""
                {"tag":"fixture-dns","listen":"127.0.0.1","port":{{{port}}},"protocol":"dokodemo-door",
                 "settings":{"address":"9.9.9.9","port":53,"network":"udp"}}
                """));
            root["outbounds"]!.AsArray().Add(JsonNode.Parse("""{"tag":"fixture-dns-out","protocol":"dns"}"""));
            root["routing"]!["rules"]!.AsArray().Insert(0,
                JsonNode.Parse("""{"type":"field","inboundTag":["fixture-dns"],"outboundTag":"fixture-dns-out"}"""));
        }
        else
        {
            root["inbounds"]!.AsArray().Add(JsonNode.Parse($$"""
                {"tag":"fixture-dns","listen":"127.0.0.1","listen_port":{{port}},"type":"direct",
                 "network":"udp","override_address":"9.9.9.9","override_port":53}
                """));
            root["route"]!["rules"]!.AsArray().Insert(0,
                JsonNode.Parse("""{"inbound":["fixture-dns"],"action":"hijack-dns"}"""));
        }
    }

    private static async Task TcpProbe(int port, string destination, string httpHost, CancellationToken token)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, token);
        var method = new byte[2];
        await stream.ReadExactlyAsync(method, token);
        Assert.Equal(new byte[] { 5, 0 }, method);
        var isIp = IPAddress.TryParse(destination, out var ip);
        var address = isIp ? ip!.GetAddressBytes()
            : new[] { (byte)destination.Length }.Concat(Encoding.ASCII.GetBytes(destination)).ToArray();
        var request = new byte[address.Length + 6];
        request[0] = 5; request[1] = 1; request[3] = isIp ? (byte)1 : (byte)3;
        address.CopyTo(request, 4);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(request.Length - 2), 443);
        await stream.WriteAsync(request, token);
        var reply = new byte[4];
        await stream.ReadExactlyAsync(reply, token);
        Assert.Equal(0, reply[1]);
        var length = reply[3] switch { 1 => 4, 4 => 16, _ => throw new IOException("Unexpected SOCKS reply") };
        await stream.ReadExactlyAsync(new byte[length + 2], token);
        var payload = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {httpHost}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(payload, token);
        var echo = new byte[payload.Length];
        await stream.ReadExactlyAsync(echo, token);
        Assert.Equal(payload, echo);
    }

    private static async Task Resolve(int port, string host, string expected, CancellationToken token)
    {
        var query = new List<byte> { 0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in host.Split('.'))
        {
            query.Add((byte)label.Length); query.AddRange(Encoding.ASCII.GetBytes(label));
        }
        query.AddRange([0, 0, 1, 0, 1]);
        using var client = new UdpClient();
        await client.SendAsync(query.ToArray(), new IPEndPoint(IPAddress.Loopback, port), token);
        var response = await client.ReceiveAsync(token);
        Assert.Equal(0x12, response.Buffer[0]);
        Assert.True(response.Buffer.AsSpan().IndexOf(IPAddress.Parse(expected).GetAddressBytes()) >= 0);
    }

    private static byte[] DnsAnswer(byte[] socksPacket, string address)
    {
        var offset = 4;
        offset += socksPacket[3] switch { 1 => 4, 4 => 16, 3 => 1 + socksPacket[4], _ => 0 };
        offset += 2;
        if (socksPacket.Length < offset + 12) return socksPacket;
        var questionEnd = offset + 12;
        while (questionEnd < socksPacket.Length && socksPacket[questionEnd] != 0)
            questionEnd += 1 + socksPacket[questionEnd];
        questionEnd += 5;
        if (questionEnd > socksPacket.Length) return socksPacket;
        var reply = socksPacket.AsSpan(0, questionEnd).ToArray().Concat(new byte[]
            { 0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4 }).Concat(IPAddress.Parse(address).GetAddressBytes()).ToArray();
        reply[offset + 2] = 0x81; reply[offset + 3] = 0x80;
        reply[offset + 6] = 0; reply[offset + 7] = 1;
        reply[offset + 8] = reply[offset + 9] = reply[offset + 10] = reply[offset + 11] = 0;
        return reply;
    }
}
