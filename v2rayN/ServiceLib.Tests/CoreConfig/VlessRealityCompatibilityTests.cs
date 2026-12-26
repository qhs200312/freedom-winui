using AwesomeAssertions;
using Xunit;

namespace ServiceLib.Tests.CoreConfig;

[Collection("UDP interception config")]
public class VlessRealityCompatibilityTests
{
    private const string SyntheticShare =
        "vless://a3482e88-686a-4a58-8126-99c9df64b7bf@192.0.2.10:30001"
        + "?encryption=none&flow=xtls-rprx-vision&security=reality&sni=www.example.com"
        + "&fp=chrome&pbk=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA&sid=105e23a3db934793&type=tcp#fixture";

    [Theory]
    [InlineData(ECoreType.Xray)]
    [InlineData(ECoreType.sing_box)]
    public async Task RealityVisionShare_ShouldPreserveSecurityParametersInGeneratedConfiguration(ECoreType core)
    {
        var node = VLESSFmt.Resolve(SyntheticShare, out _)!;
        node.Should().NotBeNull();
        node.IndexId = "reality-fixture";
        node.CoreType = core;
        node.Network.Should().Be(nameof(ETransport.raw));
        node.GetProtocolExtra().Flow.Should().Be("xtls-rprx-vision");
        var config = CoreConfigTestFactory.CreateConfig(core);
        config.GuiItem.EnableUdpInterception = false;
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var context = CoreConfigTestFactory.CreateContext(config, node, core);
        var generated = core == ECoreType.Xray
            ? new CoreConfigV2rayService(context).GenerateClientConfigContent()
            : new CoreConfigSingboxService(context).GenerateClientConfigContent();
        generated.Success.Should().BeTrue(generated.Msg);
        var root = JsonNode.Parse(generated.Data!.ToString()!)!;
        var outbound = root["outbounds"]!.AsArray().Single(item => item!["tag"]!.GetValue<string>() == Global.ProxyTag)!;
        if (core == ECoreType.Xray)
        {
            outbound["settings"]!["vnext"]![0]!["users"]![0]!["flow"]!.GetValue<string>().Should().Be("xtls-rprx-vision");
            var tls = outbound["streamSettings"]!["realitySettings"]!;
            tls["serverName"]!.GetValue<string>().Should().Be(node.Sni);
            tls["fingerprint"]!.GetValue<string>().Should().Be("chrome");
            tls["publicKey"]!.GetValue<string>().Should().Be(node.PublicKey);
            tls["shortId"]!.GetValue<string>().Should().Be(node.ShortId);
        }
        else
        {
            outbound["flow"]!.GetValue<string>().Should().Be("xtls-rprx-vision");
            var tls = outbound["tls"]!;
            tls["server_name"]!.GetValue<string>().Should().Be(node.Sni);
            tls["utls"]!["fingerprint"]!.GetValue<string>().Should().Be("chrome");
            tls["reality"]!["public_key"]!.GetValue<string>().Should().Be(node.PublicKey);
            tls["reality"]!["short_id"]!.GetValue<string>().Should().Be(node.ShortId);
        }
        await PrivacyRoutingTests.CheckCoreIfConfigured(generated.Data.ToString()!,
            core == ECoreType.Xray ? "XRAY_VALIDATION_EXE" : "SINGBOX_VALIDATION_EXE",
            core == ECoreType.Xray ? ["run", "-test", "-c"] : ["check", "-c"]);
    }

    [Fact]
    public async Task SuppliedNode_WhenExplicitlyConfigured_ShouldRecordRedactedIsolatedConnectivity()
    {
        var share = Environment.GetEnvironmentVariable("VLESS_REALITY_LIVE_SHARE");
        if (string.IsNullOrEmpty(share)) Assert.Skip("Set VLESS_REALITY_LIVE_SHARE for an explicitly authorized live diagnostic.");
        var node = VLESSFmt.Resolve(share!, out _)!;
        node.Should().NotBeNull();
        node.IndexId = "live-diagnostic";
        node.Remarks = "live-diagnostic";
        var results = new List<object>();
        var profileDb = Environment.GetEnvironmentVariable("VLESS_REALITY_PROFILE_DB");
        if (!string.IsNullOrEmpty(profileDb))
        {
            using var db = new SQLiteConnection(profileDb, SQLiteOpenFlags.ReadOnly);
            var saved = db.Table<ProfileItem>().Where(item => item.Password == node.Password).ToList();
            var settingsPath = Path.Combine(Path.GetDirectoryName(profileDb)!, Global.ConfigFileName);
            var savedConfig = JsonUtils.Deserialize<Config>(await File.ReadAllTextAsync(settingsPath, TestContext.Current.CancellationToken));
            var allRules = (savedConfig?.RoutingBasicItem.CustomRules ?? []).Concat(
                db.Table<RoutingItem>().ToList().SelectMany(item => JsonUtils.Deserialize<List<RulesItem>>(item.RuleSet) ?? []));
            foreach (var item in saved)
                results.Add(new { stage = "saved-node", core = item.CoreType?.ToString() ?? "default",
                    transport = item.GetNetwork(), flow = item.GetProtocolExtra().Flow,
                    serverMatches = item.Address == node.Address && item.Port == node.Port,
                    realityFieldsMatch = item.StreamSecurity == node.StreamSecurity && item.PublicKey == node.PublicKey
                        && item.ShortId == node.ShortId && item.Sni == node.Sni && item.Fingerprint == node.Fingerprint,
                    referencedByRouting = allRules.Any(rule => rule.Enabled
                        && rule.OutboundTag == RoutingNodeSelection.Reference(item.IndexId)) });
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var clock = Stopwatch.StartNew();
            using var tcp = new TcpClient();
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await tcp.ConnectAsync(node.Address, node.Port, connectTimeout.Token);
                results.Add(new { stage = "server-tcp", attempt, success = true, milliseconds = clock.ElapsedMilliseconds });
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                results.Add(new { stage = "server-tcp", attempt, success = false, milliseconds = clock.ElapsedMilliseconds,
                    error = ex is SocketException socket ? socket.SocketErrorCode.ToString() : "Timeout" });
            }
        }

        var directory = Path.Combine(Path.GetTempPath(), $"freedom-reality-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var core in new[] { ECoreType.Xray, ECoreType.sing_box })
            {
                var executable = Environment.GetEnvironmentVariable(core == ECoreType.Xray
                    ? "XRAY_VALIDATION_EXE" : "SINGBOX_VALIDATION_EXE");
                if (string.IsNullOrEmpty(executable)) continue;
                node.CoreType = core;
                var config = CoreConfigTestFactory.CreateConfig(core);
                config.GuiItem.EnableUdpInterception = false;
                config.Inbound[0].LocalPort = Utils.GetFreePort();
                config.Inbound[0].SniffingEnabled = false;
                config.CoreBasicItem.Loglevel = "debug";
                config.CoreBasicItem.LogEnabled = false;
                config.CoreBasicItem.EnableCacheFile4Sbox = false;
                CoreConfigTestFactory.BindAppManagerConfig(config);
                AppManager.Instance.Reset();
                var context = CoreConfigTestFactory.CreateContext(config, node, core);
                context.RoutingItem!.RuleSet = JsonUtils.Serialize(new List<RulesItem>
                {
                    new() { Network = "tcp,udp", OutboundTag = Global.ProxyTag }
                });
                var generated = core == ECoreType.Xray
                    ? new CoreConfigV2rayService(context).GenerateClientConfigContent()
                    : new CoreConfigSingboxService(context).GenerateClientConfigContent();
                generated.Success.Should().BeTrue(generated.Msg);
                results.Add(new { stage = "generated-config", core = core.ToString(),
                    configuration = Redact(generated.Data!.ToString()!, node) });
                var path = Path.Combine(directory, core + ".json");
                await File.WriteAllTextAsync(path, generated.Data!.ToString(), token);
                var start = new ProcessStartInfo(executable!)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                    RedirectStandardError = true, WorkingDirectory = directory
                };
                foreach (var argument in new[] { "run", "-c", path }) start.ArgumentList.Add(argument);
                using var process = Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
                var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
                try
                {
                    var ready = false;
                    for (var attempt = 0; attempt < 100 && !process.HasExited; attempt++)
                    {
                        try
                        {
                            using var tcp = new TcpClient();
                            await tcp.ConnectAsync(IPAddress.Loopback, config.Inbound[0].LocalPort, token);
                            ready = true;
                            break;
                        }
                        catch (SocketException) { await Task.Delay(50, token); }
                    }
                    if (ready)
                    {
                        using var handler = new SocketsHttpHandler
                        {
                            Proxy = new WebProxy($"socks5://127.0.0.1:{config.Inbound[0].LocalPort}"),
                            UseProxy = true, ConnectTimeout = TimeSpan.FromSeconds(8)
                        };
                        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
                        foreach (var url in new[] { "https://www.gstatic.com/generate_204",
                                     "https://cp.cloudflare.com/generate_204", "https://www.gstatic.com/generate_204" })
                        {
                            var clock = Stopwatch.StartNew();
                            try
                            {
                                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
                                results.Add(new { stage = "proxy-http", core = core.ToString(), host = new Uri(url).Host,
                                    success = response.IsSuccessStatusCode, status = (int)response.StatusCode,
                                    milliseconds = clock.ElapsedMilliseconds });
                            }
                            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                            {
                                results.Add(new { stage = "proxy-http", core = core.ToString(), host = new Uri(url).Host,
                                    success = false, milliseconds = clock.ElapsedMilliseconds,
                                    error = Redact(ex.Message, node) });
                            }
                        }
                    }
                    results.Add(new { stage = "core-ready", core = core.ToString(), success = ready });
                }
                finally
                {
                    if (!process.HasExited) process.Kill(true);
                    await process.WaitForExitAsync(CancellationToken.None);
                    var logs = await output + Environment.NewLine + await error;
                    results.Add(new { stage = "core-log", core = core.ToString(),
                        log = Redact(logs.Length > 12000 ? logs[^12000..] : logs, node) });
                }
            }
        }
        finally
        {
            Directory.Delete(directory, true);
            var artifacts = Environment.GetEnvironmentVariable("VLESS_REALITY_ARTIFACTS");
            if (!string.IsNullOrEmpty(artifacts))
            {
                Directory.CreateDirectory(artifacts);
                await File.WriteAllTextAsync(Path.Combine(artifacts, "live-results.redacted.json"),
                    JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }), CancellationToken.None);
            }
        }
    }

    private static string Redact(string text, ProfileItem node)
    {
        foreach (var value in new[] { node.Password, node.Address, node.PublicKey, node.ShortId, node.Sni })
            if (!string.IsNullOrEmpty(value)) text = text.Replace(value, "[redacted]", StringComparison.OrdinalIgnoreCase);
        return text;
    }
}
