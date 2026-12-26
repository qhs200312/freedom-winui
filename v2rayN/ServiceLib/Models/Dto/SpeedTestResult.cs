namespace ServiceLib.Models.Dto;

[Serializable]
public class SpeedTestResult
{
    public string? IndexId { get; set; }

    public string? Delay { get; set; }

    public string? Speed { get; set; }

    public string? IpInfo { get; set; }
    public Services.IpQuality.IpQualityResult? IpQuality { get; set; }
    public string? ConfigurationFingerprint { get; set; }
    public bool ClearIpQuality { get; set; }
}
