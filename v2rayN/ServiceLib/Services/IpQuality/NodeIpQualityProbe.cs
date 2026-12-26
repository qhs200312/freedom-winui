using ServiceLib.Services.Diagnostics;

namespace ServiceLib.Services.IpQuality;

/// <summary>Lives inside the temporary core's lifetime; both discovery and enrichment use its own SOCKS port.</summary>
public sealed class NodeIpQualityProbe(
    IpQualityService? service = null, Func<int, HttpClient>? clientFactory = null)
{
    public static string Fingerprint(ProfileItem profile) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonUtils.Serialize(profile, false))));

    public async Task<(DetailedIpInfoResult? Details, IpQualityResult Quality)> DetectAsync(
        int port, CancellationToken cancellationToken)
    {
        await IpQualityService.BatchConcurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var client = clientFactory?.Invoke(port)
                ?? IpQualityService.CreateProxyClient(new WebProxy($"socks5://{Global.Loopback}:{port}"));
            try
            {
                var details = await new DetailedIpLookupService(client).DetectAsync(
                    "https://api.ipify.org?format=json", cancellationToken).ConfigureAwait(false);
                var quality = await (service ?? IpQualityService.Shared).QueryAsync(details.Ip, client, cancellationToken).ConfigureAwait(false);
                return (details, quality);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or FormatException)
            {
                return (null, IpQualityResult.Unknown("") with
                {
                    Failures = [new("egress", "failed", ex.Message)]
                });
            }
        }
        finally { IpQualityService.BatchConcurrency.Release(); }
    }
}
