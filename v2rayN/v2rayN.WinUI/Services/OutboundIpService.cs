using ServiceLib;
using ServiceLib.Enums;
using ServiceLib.Helper;
using ServiceLib.Manager;
using ServiceLib.Models.Dto;
using ServiceLib.Services;
using ServiceLib.Services.Diagnostics;
using ServiceLib.Services.IpQuality;

namespace v2rayN.WinUI.Services;

internal sealed class OutboundIpService
{
    public async Task<OutboundIpSession> OpenAsync(CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(AppManager.Instance.RunningCoreType))
            throw new InvalidOperationException("请先启动内核，再检测当前代理出口。");
        cancellationToken.ThrowIfCancellationRequested();
        var profileId = AppManager.Instance.Config.IndexId;
        if (CoreManager.Instance.GetOutboundIpRoute(profileId) is { } activeRoute)
            return new(CreateClient(activeRoute.Port), "当前代理节点 · 主内核专用入口", stopping: activeRoute.Stopping);

        var profile = await AppManager.Instance.GetProfileItem(profileId)
            ?? throw new InvalidOperationException("未选择代理节点。");
        cancellationToken.ThrowIfCancellationRequested();
        var item = new ServerTestItem
        {
            IndexId = profile.IndexId, Profile = profile, Address = profile.Address, Port = profile.Port,
            ConfigType = profile.ConfigType, CoreType = AppManager.Instance.GetCoreType(profile, profile.ConfigType)
        };
        // Configurations without a dedicated inbound use an isolated test route.
        var process = await CoreManager.Instance.LoadCoreConfigSpeedtest(item, cancellationToken)
            ?? throw new InvalidOperationException("当前节点无法建立独立出口检测路由。");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(CreateClient(item.Port), "当前代理节点 · 独立检测路由", process);
        }
        catch
        {
            await process.StopAsync();
            process.Dispose();
            throw;
        }
    }

    private static HttpClient CreateClient(int port) =>
        IpQualityService.CreateProxyClient(new System.Net.WebProxy($"socks5://{Global.Loopback}:{port}"));
}

internal sealed class OutboundIpSession(HttpClient client, string route,
    ProcessService? process = null, CancellationToken stopping = default) : IAsyncDisposable
{
    public async Task<OutboundIpResult> DetectAsync(CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping);
        var info = await new DetailedIpLookupService(client).DetectAsync(
            IpLocationLocalization.LocalizeApiUrl(AppManager.Instance.Config.SpeedTestItem.IPAPIUrl ?? ""), request.Token);
        var location = IpLocationLocalization.Format(new IpInfoResult(
            info.CountryCode ?? "unknown", info.Ip, info.CountryName, info.Region, info.City, info.Organization));
        return new(info.Ip, route, string.IsNullOrWhiteSpace(location) ? "地区未知" : location,
            info, DateTimeOffset.Now);
    }

    public async Task<IpQualityResult> DetectQualityAsync(string ip, CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping);
        return await IpQualityService.Shared.QueryAsync(ip, client, request.Token);
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        if (process is null) return;
        try { await process.StopAsync(); }
        finally { process.Dispose(); }
    }
}

internal sealed record OutboundIpResult(string Ip, string Route, string LocationText,
    DetailedIpInfoResult Details, DateTimeOffset CheckedAt);
