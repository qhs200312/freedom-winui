using Xunit;

namespace ServiceLib.Tests.CoreConfig;

[Collection("UDP interception config")]
public sealed class WebsiteRoutingTests
{
    [Fact]
    public void ExistingFanzaRuleIncludesServiceHostsWithoutChangingSavedConfiguration()
    {
        var saved = new List<RulesItem>
        {
            new() { Id = "site", Domain = ["domain:special.fanza.jp"], OutboundTag = "node:japan" },
            new() { Id = "exception", Domain = ["domain:accounts.dmm.com"], OutboundTag = Global.ProxyTag }
        };
        var before = JsonUtils.Serialize(saved);
        var effective = WebsiteRoutingPolicy.EffectiveRules(saved,
            [new() { Network = "tcp,udp", OutboundTag = Global.ProxyTag }]);
        Assert.Equal(before, JsonUtils.Serialize(saved));
        Assert.Equal("site", effective[0].Id);
        Assert.Equal("exception", effective[1].Id);
        var companions = effective.Single(r => r.Id == "site-companions");
        Assert.Contains("domain:fanza.jp", companions.Domain!);
        Assert.Contains("domain:dmm.com", companions.Domain!);
        Assert.Contains("domain:dmm.co.jp", companions.Domain!);
        Assert.Equal("node:japan", companions.OutboundTag);
        Assert.True(effective.IndexOf(companions) < effective.Count - 1);
    }

    [Theory]
    [InlineData("domain:unrelated.example")]
    [InlineData("domain:evildmm.com")]
    [InlineData("domain:dmm.com.evil.test")]
    [InlineData("full:special.fanza.jp")]
    [InlineData("regexp:.*dmm.*")]
    public void UnrelatedAndExplicitExactMatchesAreNotBroadened(string domain)
    {
        var rules = WebsiteRoutingPolicy.EffectiveRules(
            [new() { Domain = [domain], OutboundTag = "node:japan" }], []);
        Assert.Single(rules);
        Assert.Equal([domain], rules[0].Domain);
    }

    [Fact]
    public void DisabledProcessAndDnsOnlyRulesDoNotCreateWebsiteAssociations()
    {
        var rules = WebsiteRoutingPolicy.EffectiveRules(
        [
            new() { Domain = ["domain:special.fanza.jp"], Enabled = false },
            new() { Domain = ["domain:special.fanza.jp"], Process = ["chrome.exe"] },
            new() { Domain = ["domain:special.fanza.jp"], RuleType = ERuleType.DNS }
        ], []);
        Assert.Equal(3, rules.Count);
    }

    [Fact]
    public void AssociationsAreInsertedBeforeACustomDefaultAndAreNotDuplicatedAcrossGeneration()
    {
        var context = CreateContext(ECoreType.sing_box);
        context.AppConfig.RoutingBasicItem.CustomRules.Add(new()
        {
            Id = "default", Network = "tcp,udp", OutboundTag = Global.ProxyTag
        });
        var first = context.RoutingRules;
        Assert.True(first.FindIndex(r => r.Id == "site-companions") < first.FindIndex(r => r.Id == "default"));
        Assert.Equal(JsonUtils.Serialize(first), JsonUtils.Serialize(context.RoutingRules));
        Assert.Equal(2, context.AppConfig.RoutingBasicItem.CustomRules.Count);
    }

    [Theory]
    [InlineData(ECoreType.Xray)]
    [InlineData(ECoreType.sing_box)]
    public async Task SelectedWebsiteDnsAndInterceptedUdpUseTheSameSecondary(ECoreType core)
    {
        var context = CreateContext(core);
        var json = UdpInterceptionRoutingTests.Generate(context);
        const string tag = "japan-proxy-JP";
        var dnsTag = WebsiteRoutingPolicy.DnsTag(tag);
        if (core == ECoreType.Xray)
        {
            var generated = JsonUtils.Deserialize<V2rayConfig>(json)!;
            var site = generated.routing.rules.FindIndex(r => r.inboundTag?.Contains("udp-interception") == true
                && r.domain?.Contains("domain:dmm.com") == true && r.outboundTag == tag);
            var fallback = generated.routing.rules.FindIndex(r => r.inboundTag?.Contains("udp-interception") == true
                && r.domain == null && r.ip == null);
            Assert.True(site >= 0 && site < fallback);
            Assert.NotNull(generated.inbounds.Single(i => i.tag == "udp-interception").sniffing);
            Assert.Contains("quic", generated.inbounds.Single(i => i.tag == "udp-interception").sniffing.destOverride!);
            Assert.True(generated.inbounds.Single(i => i.tag == "udp-interception").sniffing.routeOnly);
            var dns = JsonSerializer.SerializeToElement(generated.dns);
            var pinnedServers = dns.GetProperty("servers").EnumerateArray().Where(server =>
                server.ValueKind == JsonValueKind.Object && server.TryGetProperty("tag", out var value) && value.GetString() == dnsTag).ToList();
            Assert.NotEmpty(pinnedServers);
            Assert.Contains(pinnedServers, server => server.GetProperty("domains").EnumerateArray().Any(d => d.GetString() == "domain:dmm.com"));
            Assert.All(pinnedServers, server => Assert.True(server.GetProperty("finalQuery").GetBoolean()));
            var dnsRoute = generated.routing.rules.FindIndex(r => r.inboundTag?.Contains(dnsTag) == true);
            var catchAll = generated.routing.rules.FindIndex(r => r.inboundTag == null && r.network == "tcp,udp");
            Assert.True(dnsRoute >= 0 && dnsRoute < catchAll);
            Assert.Equal(tag, generated.routing.rules[dnsRoute].outboundTag);
        }
        else
        {
            var generated = JsonUtils.Deserialize<SingboxConfig>(json)!;
            var site = generated.route.rules.FindIndex(r => r.inbound?.Contains("udp-interception") == true
                && r.domain_suffix?.Contains("dmm.com") == true && r.outbound == tag);
            var fallback = generated.route.rules.FindIndex(r => r.inbound?.Contains("udp-interception") == true
                && r.action == null && r.domain == null && r.domain_suffix == null && r.ip_cidr == null);
            Assert.True(site >= 0 && site < fallback);
            var sniff = generated.route.rules.FindIndex(r => r.inbound?.Contains("udp-interception") == true && r.action == "sniff");
            Assert.True(sniff >= 0 && sniff < site);
            Assert.Contains("quic", generated.route.rules[sniff].sniffer!);
            Assert.Contains(generated.dns.rules, r => r.domain_suffix?.Contains("dmm.com") == true && r.server == dnsTag);
            Assert.Equal(tag, generated.dns.servers.Single(s => s.tag == dnsTag).detour);
            Assert.True(generated.dns.independent_cache);
        }
        await PrivacyRoutingTests.CheckCoreIfConfigured(json,
            core == ECoreType.Xray ? "XRAY_VALIDATION_EXE" : "SINGBOX_VALIDATION_EXE",
            core == ECoreType.Xray ? ["run", "-test", "-c"] : ["check", "-c"]);
    }

    [Theory]
    [InlineData(ECoreType.Xray)]
    [InlineData(ECoreType.sing_box)]
    public void OrdinaryDirectRulesStillCannotLeakInterceptedUdp(ECoreType core)
    {
        var context = CreateContext(core);
        context.AppConfig.RoutingBasicItem.CustomRules.Add(new()
        {
            Domain = ["domain:direct.test"], OutboundTag = Global.DirectTag
        });
        var json = UdpInterceptionRoutingTests.Generate(context);
        if (core == ECoreType.Xray)
            Assert.DoesNotContain(JsonUtils.Deserialize<V2rayConfig>(json)!.routing.rules,
                r => r.inboundTag?.Contains("udp-interception") == true && r.outboundTag == Global.DirectTag);
        else
            Assert.DoesNotContain(JsonUtils.Deserialize<SingboxConfig>(json)!.route.rules,
                r => r.inbound?.Contains("udp-interception") == true && r.outbound == Global.DirectTag);
    }

    internal static CoreConfigContext CreateContext(ECoreType core)
    {
        var context = UdpInterceptionRoutingTests.CreateContext(core);
        context.AppConfig.Inbound[0].SniffingEnabled = true;
        context.AppConfig.RoutingBasicItem.CustomRules =
        [
            new() { Id = "site", Domain = ["domain:special.fanza.jp"], OutboundTag = "node:japan" }
        ];
        var japan = CoreConfigTestFactory.CreateSocksNode(core, "japan", "JP");
        japan.Port = 12002;
        context.AllProxiesMap["node:japan"] = japan;
        context.RoutingItem!.RuleSet = JsonUtils.Serialize(new List<RulesItem>
        {
            new() { Network = "tcp,udp", OutboundTag = Global.ProxyTag }
        });
        return context;
    }
}
