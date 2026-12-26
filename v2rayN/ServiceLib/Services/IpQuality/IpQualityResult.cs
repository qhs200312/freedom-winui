namespace ServiceLib.Services.IpQuality;

public enum IpNetworkType { Unknown, Residential, Hosting, Mobile, Business }
public enum IpQualityGrade { Unknown, Excellent, Normal, Risk }

public sealed record IpQualityFailure(string Source, string Code, string Reason);

/// <summary>Classification of an observed egress, not a promise of acceptance by other websites.</summary>
public sealed record IpQualityResult
{
    public string Ip { get; init; } = "";
    public string Source { get; init; } = "";
    public IpNetworkType Type { get; init; }
    public string? Organization { get; init; }
    public string? Asn { get; init; }
    public bool IsProxy { get; init; }
    public bool IsVpn { get; init; }
    public bool IsTor { get; init; }
    public bool IsAbuser { get; init; }
    public bool Inferred { get; init; }
    public bool TypeNeedsConfirmation { get; init; }
    public DateTimeOffset CheckedAt { get; init; }
    public IReadOnlyList<IpQualityFailure> Failures { get; init; } = [];

    [JsonIgnore]
    public bool IsReliable => Type != IpNetworkType.Unknown && !Inferred && !TypeNeedsConfirmation;
    [JsonIgnore]
    public IpQualityGrade Grade => IsTor || IsAbuser ? IpQualityGrade.Risk
        : TypeNeedsConfirmation ? IpQualityGrade.Unknown
        : Type switch
        {
            IpNetworkType.Residential or IpNetworkType.Mobile or IpNetworkType.Business => IpQualityGrade.Excellent,
            IpNetworkType.Hosting => IpQualityGrade.Normal,
            _ => IpQualityGrade.Unknown
        };
    [JsonIgnore]
    public string TypeText => Type switch
    {
        IpNetworkType.Residential => "家宽",
        IpNetworkType.Hosting => "机房",
        IpNetworkType.Mobile => "移动网络",
        IpNetworkType.Business => "商业",
        _ => "类型未知"
    };
    [JsonIgnore]
    public string Label => (Grade switch
    {
        IpQualityGrade.Excellent => "优",
        IpQualityGrade.Normal => "普通",
        IpQualityGrade.Risk => "风险",
        _ => "质量未知"
    }) + (Type == IpNetworkType.Unknown ? "" : $" · {TypeText}")
        + (TypeNeedsConfirmation ? "（待核实）" : Inferred ? "（推断）" : "");

    public static IpQualityResult Unknown(string ip) => new() { Ip = ip, CheckedAt = DateTimeOffset.UtcNow };
}
