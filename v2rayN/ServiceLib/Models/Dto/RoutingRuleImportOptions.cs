namespace ServiceLib.Models.Dto;

public sealed class RoutingRuleImportOptions
{
    public required RoutingRuleImportResult Result { get; init; }
    public int ExistingCount { get; init; }
    public string OutboundTag { get; set; } = Global.ProxyTag;
    public bool Replace { get; set; }
}

public sealed class RoutingRuleImportSource
{
    public string Url { get; set; } = string.Empty;
}
