namespace ServiceLib.Models.Dto;

[Serializable]
public class RulesItemModel : RulesItem
{
    public string InboundTags { get; set; }
    public string Ips { get; set; }
    public string Domains { get; set; }
    public string Protocols { get; set; }
    public string RuleTypeName { get; set; }
    public string? OutboundDisplayName { get; set; }
    public string GroupName { get; set; } = "其他";

    public string DisplayTarget => Domains.IsNotEmpty() ? Domains : Remarks;
    public string DisplayName => $"{DisplayTarget}  |  {OutboundDisplayName ?? OutboundTag}";
}
