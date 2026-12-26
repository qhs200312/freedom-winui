namespace ServiceLib.Services.CoreConfig;

public partial class CoreConfigV2rayService
{
    public string GenerateRoutingBridgeConfig(IEnumerable<XrayRoutingBridge> bridges)
    {
        // A helper has no dashboard API, system routing, custom rules, or direct fallback.
        _coreConfig = new V2rayConfig
        {
            log = new() { loglevel = "warning" },
            inbounds = [],
            outbounds = [],
            routing = new() { domainStrategy = Global.AsIs, rules = [] }
        };
        foreach (var bridge in bridges)
        {
            var tag = $"{Global.ProxyTag}-routing-{_coreConfig.inbounds.Count}";
            _coreConfig.inbounds.Add(new()
            {
                tag = tag, listen = Global.Loopback, port = bridge.SocksNode.Port, protocol = "socks",
                settings = new()
                {
                    auth = "password", udp = true, ip = Global.Loopback,
                    accounts = [new() { user = bridge.SocksNode.Username, pass = bridge.SocksNode.Password }]
                }
            });
            var native = context with { Node = bridge.Node, RunCoreType = ECoreType.Xray };
            _coreConfig.outbounds.AddRange(new CoreConfigV2rayService(native).BuildAllProxyOutbounds(tag));
            _coreConfig.routing.rules.Add(new() { type = "field", inboundTag = [tag], outboundTag = tag });
        }
        if (_coreConfig.inbounds.Count == 0)
            throw new InvalidOperationException("No Xray routing exits were provided.");
        if (_config.CoreBasicItem.EnableFragment) ApplyOutboundFragment();
        if (_config.CoreBasicItem.EnableFinalFragment) ApplyFinalFragment();
        ApplyOutboundBindInterface();
        ApplyOutboundSendThrough();
        return JsonUtils.Serialize(_coreConfig);
    }
}
