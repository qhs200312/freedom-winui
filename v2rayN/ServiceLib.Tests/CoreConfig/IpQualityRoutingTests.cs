using Xunit;

namespace ServiceLib.Tests.CoreConfig;

[Collection("UDP interception config")]
public sealed class IpQualityRoutingTests
{
    [Theory]
    [InlineData(ECoreType.Xray)]
    [InlineData(ECoreType.sing_box)]
    public void ActiveCoreIpLookupBypassesUserRulesOnLoopback(ECoreType core)
    {
        const int port = 12109;
        var config = CoreConfigTestFactory.CreateConfig(core);
        config.RoutingBasicItem.DomainStrategy = Global.IPIfNonMatch;
        config.RoutingBasicItem.CustomRules =
        [
            new() { Domain = ["domain:ipinfo.io"], OutboundTag = Global.DirectTag }
        ];
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var node = CoreConfigTestFactory.CreateSocksNode(core);
        var context = CoreConfigTestFactory.CreateContext(config, node, core) with { OutboundIpPort = port };
        var result = core == ECoreType.Xray
            ? new CoreConfigV2rayService(context).GenerateClientConfigContent()
            : new CoreConfigSingboxService(context).GenerateClientConfigContent();
        Assert.True(result.Success, result.Msg);
        var tag = nameof(EInboundProtocol.outboundIp);
        if (core == ECoreType.Xray)
        {
            var generated = JsonUtils.Deserialize<V2rayConfig>(result.Data.ToString())!;
            var inbound = Assert.Single(generated.inbounds, item => item.tag == tag);
            Assert.Equal(Global.Loopback, inbound.listen);
            Assert.Equal(port, inbound.port);
            var firstRule = generated.routing.rules[0];
            Assert.Equal([tag], firstRule.inboundTag);
            Assert.Equal(Global.ProxyTag, firstRule.outboundTag);
            Assert.Null(firstRule.ip);
            Assert.Contains(generated.routing.rules, rule => rule.outboundTag == Global.DirectTag && rule.domain?.Count > 0);
        }
        else
        {
            var generated = JsonUtils.Deserialize<SingboxConfig>(result.Data.ToString())!;
            var inbound = Assert.Single(generated.inbounds, item => item.tag == tag);
            Assert.Equal(Global.Loopback, inbound.listen);
            Assert.Equal(port, inbound.listen_port);
            var firstRule = generated.route.rules[0];
            Assert.Equal([tag], firstRule.inbound);
            Assert.Equal(Global.ProxyTag, firstRule.outbound);
            Assert.Contains(generated.route.rules, rule => rule.outbound == Global.DirectTag && rule.domain_suffix?.Count > 0);
        }
    }

    [Theory]
    [InlineData(ECoreType.Xray)]
    [InlineData(ECoreType.sing_box)]
    public void SingleNodeTestForcesSelectedProxyRegardlessOfUserRules(ECoreType core)
    {
        var config = CoreConfigTestFactory.CreateConfig(core);
        var node = CoreConfigTestFactory.CreateSocksNode(core);
        var context = CoreConfigTestFactory.CreateContext(config, node, core) with
        {
            RoutingItem = new()
            {
                RuleSet = JsonUtils.Serialize(new List<RulesItem>
                {
                    new() { Network = "tcp,udp", OutboundTag = Global.DirectTag },
                    new() { Domain = ["domain:ident.me"], OutboundTag = "node:other" }
                })
            }
        };
        var result = core == ECoreType.Xray
            ? new CoreConfigV2rayService(context).GenerateClientSpeedtestConfig(12101)
            : new CoreConfigSingboxService(context).GenerateClientSpeedtestConfig(12101);
        Assert.True(result.Success);
        if (core == ECoreType.Xray)
        {
            var generated = JsonUtils.Deserialize<V2rayConfig>(result.Data.ToString())!;
            Assert.Equal(Global.ProxyTag, Assert.Single(generated.routing.rules).outboundTag);
            Assert.Equal(12101, Assert.Single(generated.inbounds).port);
        }
        else
        {
            var generated = JsonUtils.Deserialize<SingboxConfig>(result.Data.ToString())!;
            Assert.Empty(generated.route.rules);
            Assert.Equal(Global.ProxyTag, generated.route.final);
            Assert.Equal(12101, Assert.Single(generated.inbounds).listen_port);
        }
    }

    [Theory]
    [InlineData(ECoreType.Xray)]
    [InlineData(ECoreType.sing_box)]
    public void BatchHasIndependentInboundToOutboundRulesForEveryNode(ECoreType core)
    {
        var config = CoreConfigTestFactory.CreateConfig(core);
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var first = CoreConfigTestFactory.CreateSocksNode(core, "first");
        var second = CoreConfigTestFactory.CreateSocksNode(core, "second");
        second.Port = 2080;
        var context = CoreConfigTestFactory.CreateContext(config, first, core);
        context.AllProxiesMap[second.IndexId] = second;
        var selected = new[] { first, second }.Select(n => new ServerTestItem
        {
            IndexId = n.IndexId, Address = n.Address, Port = n.Port, Profile = n, ConfigType = n.ConfigType, CoreType = core
        }).ToList();
        var result = core == ECoreType.Xray
            ? new CoreConfigV2rayService(context).GenerateClientSpeedtestConfig(selected)
            : new CoreConfigSingboxService(context).GenerateClientSpeedtestConfig(selected);
        Assert.True(result.Success);
        Assert.All(selected, item => Assert.True(item.AllowTest));
        Assert.NotEqual(selected[0].Port, selected[1].Port);
        if (core == ECoreType.Xray)
        {
            var generated = JsonUtils.Deserialize<V2rayConfig>(result.Data.ToString())!;
            Assert.Equal(2, generated.routing.rules.Count);
            foreach (var item in selected)
                Assert.Contains(generated.routing.rules, rule => rule.inboundTag.Contains("mixed" + item.Port)
                    && rule.outboundTag == Global.ProxyTag + item.Port);
        }
        else
        {
            var generated = JsonUtils.Deserialize<SingboxConfig>(result.Data.ToString())!;
            Assert.Equal(2, generated.route.rules.Count);
            foreach (var item in selected)
                Assert.Contains(generated.route.rules, rule => rule.inbound!.Contains("mixed" + item.Port)
                    && rule.outbound == Global.ProxyTag + item.Port);
        }
    }
}
