namespace ServiceLib.Models.Dto;

public class CheckUpdateModel : ReactiveObject
{
    public bool? IsSelected { get; set; }
    public ECoreType? CoreType { get; set; }
    [Reactive] public string? Remarks { get; set; }
    /// <summary>状态轨/标签的语义类别：idle / available / busy / up / failed。</summary>
    [Reactive] public string StatusKind { get; set; } = "idle";
    public string? FileName { get; set; }
    public bool? IsFinished { get; set; }
    public bool IsGeoFile { get; set; }
    public string CoreTypeForStorage => IsGeoFile ? "GeoFiles" : (CoreType?.ToString() ?? "");
    public string DisplayName => CoreType == ECoreType.v2rayN && !IsGeoFile ? Global.AppName
        : CoreType == ECoreType.sing_box ? "sing-box" : CoreTypeForStorage;
}
