namespace ServiceLib.Services.Privacy;

/// <summary>Resolves selected process names to executable identities and owns their temporary blocks.</summary>
public sealed class UdpFallbackProtection(
    Func<IUdpBlockSession>? createSession = null,
    Func<IEnumerable<string>, UdpProtectionTargets>? resolve = null) : IDisposable
{
    private readonly Func<IUdpBlockSession> _createSession = createSession ?? (() =>
        OperatingSystem.IsWindows() ? new WfpUdpBlockSession() : throw new PlatformNotSupportedException("UDP 阻断仅支持 Windows"));
    private readonly Func<IEnumerable<string>, UdpProtectionTargets> _resolve = resolve ?? UdpProtectionApplications.Resolve;
    private IUdpBlockSession? _session;
    private string[] _names = [];
    private string[] _appliedNames = [];
    public bool Enabled { get; private set; }
    public string? Error { get; private set; }
    public IReadOnlyList<string> PendingNames { get; private set; } = [];
    public int ProtectedPathCount => _session?.Applications.Count ?? 0;
    public string Description => Error is not null
        ? $"UDP 阻断失败：{Error}"
        : ProtectedPathCount == 0
            ? "等待目标应用，尚未阻断 UDP"
            : $"已阻止 UDP 直连（IPv4/IPv6，{ProtectedPathCount} 个程序路径）"
                + (PendingNames.Count > 0 ? $"；未定位：{string.Join(", ", PendingNames)}" : "");

    public void Enable(string applications)
    {
        var names = UdpInterceptionConfig.ParseApplications(applications).ToArray();
        _names = names;
        Enabled = true;
        Refresh();
    }

    public void Refresh(bool replace = false)
    {
        if (!Enabled) return;
        IUdpBlockSession? candidate = null;
        try
        {
            var targets = _resolve(_names);
            PendingNames = targets.UnresolvedNames;
            if (_session is null || replace || !_appliedNames.SequenceEqual(_names, StringComparer.OrdinalIgnoreCase))
            {
                candidate = _createSession();
                candidate.AddApplications(targets.Paths);
                var previous = _session;
                _session = candidate;
                candidate = null;
                previous?.Dispose();
                _appliedNames = _names.ToArray();
            }
            else _session.AddApplications(targets.Paths);
            Error = null;
        }
        catch (Exception ex)
        {
            candidate?.Dispose();
            if (Error != ex.Message) Logging.SaveLog("UDP fallback protection", ex);
            Error = ex.Message;
        }
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
        _names = [];
        _appliedNames = [];
        PendingNames = [];
        Error = null;
        Enabled = false;
    }
}
