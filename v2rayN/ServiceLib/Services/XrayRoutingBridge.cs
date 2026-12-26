namespace ServiceLib.Services;

/// <summary>A native Xray routing exit exposed only through an authenticated loopback listener.</summary>
public sealed record XrayRoutingBridge(ProfileItem Node, ProfileItem SocksNode)
{
    public static bool IsRequired(CoreConfigContext context, ProfileItem node) =>
        context.RunCoreType == ECoreType.sing_box
        && node.ConfigType == EConfigType.VLESS
        && node.StreamSecurity == Global.StreamSecurityReality
        && node.GetProtocolExtra().Flow == "xtls-rprx-vision"
        && (node.CoreType ?? context.AppConfig.CoreTypeItem?.FirstOrDefault(item => item.ConfigType == node.ConfigType)?.CoreType
            ?? ECoreType.Xray) == ECoreType.Xray;

    public static XrayRoutingBridge Create(ProfileItem node, CoreConfigContext context)
    {
        var occupied = context.NowhereBridges.Values.Select(value => value.SocksNode.Port)
            .Concat(context.XrayRoutingBridges.Values.Select(value => value.SocksNode.Port));
        var local = NowhereBridge.Create(node, occupied, context.AppConfig.Inbound.FirstOrDefault()?.LocalPort ?? 10808);
        local.SocksNode.CoreType = context.RunCoreType;
        local.SocksNode.Username = "xray-routing";
        return new(local.Node, local.SocksNode);
    }
}
