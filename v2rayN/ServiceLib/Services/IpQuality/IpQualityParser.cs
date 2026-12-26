namespace ServiceLib.Services.IpQuality;

public static class IpQualityParser
{
    public static readonly string[] Sources = ["ident.me", "ip-api", "ipquery", "iplocate", "ipapi.is", "proxycheck"];

    public static string NormalizeIp(string ip) => IPAddress.TryParse(ip, out var value)
        ? (value.IsIPv4MappedToIPv6 ? value.MapToIPv4() : value).ToString()
        : throw new FormatException("无效的出口 IP");

    public static IpQualityResult Parse(string source, string json, string expectedIp, DateTimeOffset checkedAt)
    {
        expectedIp = NormalizeIp(expectedIp);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() == 0)
            throw new FormatException("空响应或无网络资料");
        if (B(root, "success") == false || S(root, "status") is "fail" or "error"
            || root.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.False))
            throw new FormatException("来源返回错误响应");
        if (source == "ip-api" && S(root, "status") != "success")
            throw new FormatException("ip-api 状态非 success");
        if (source == "proxycheck")
        {
            if (S(root, "status") != "ok") throw new FormatException("proxycheck 状态非 ok");
            if (!root.TryGetProperty(expectedIp, out var record))
            {
                // IPv6 keys may use an equivalent, non-canonical spelling.
                record = root.EnumerateObject().Where(p => IPAddress.TryParse(p.Name, out _)
                    && NormalizeIp(p.Name) == expectedIp).Select(p => p.Value).FirstOrDefault();
            }
            root = record;
        }
        var returnedIp = S(root, "ip") ?? S(root, "query");
        if (source == "ident.me" && returnedIp == null)
            throw new FormatException("ident.me 缺少请求出口 IP");
        if (returnedIp != null && NormalizeIp(returnedIp) != expectedIp)
            throw new FormatException("返回 IP 与检测出口不一致");

        var risk = O(root, source == "iplocate" ? "privacy" : source == "proxycheck" ? "detections" : "risk");
        var company = O(root, "company");
        var asn = O(root, "asn");
        var network = O(root, "network");
        var isp = O(root, "isp");
        string? organization;
        string? asNumber;
        string?[] declared;
        bool hosting;
        bool mobile;
        switch (source)
        {
            case "ident.me":
                organization = S(root, "aso"); asNumber = S(root, "asn");
                declared = [S(root, "type")]; hosting = mobile = false;
                break;
            case "ip-api":
                organization = S(root, "org") ?? S(root, "isp"); asNumber = S(root, "as");
                declared = []; hosting = B(root, "hosting") == true; mobile = B(root, "mobile") == true;
                break;
            case "ipquery":
                organization = S(isp, "org") ?? S(isp, "isp"); asNumber = S(isp, "asn");
                declared = []; hosting = B(risk, "is_datacenter") == true;
                mobile = B(risk, "is_mobile") == true || B(root, "is_mobile") == true;
                break;
            case "iplocate":
            case "ipapi.is":
                organization = S(company, "name") ?? S(asn, "org") ?? S(asn, "name");
                asNumber = S(asn, "asn");
                declared = [S(company, "type"), S(asn, "type")];
                hosting = B(root, "is_datacenter") == true || B(risk, "is_hosting") == true;
                mobile = B(root, "is_mobile") == true || B(risk, "is_mobile") == true;
                break;
            case "proxycheck":
                organization = S(network, "organisation"); asNumber = S(network, "asn");
                declared = [S(network, "type")]; hosting = B(risk, "hosting") == true;
                mobile = B(risk, "mobile") == true;
                break;
            default: throw new ArgumentException("未知来源", nameof(source));
        }
        var mapped = declared.Select(MapType).ToList();
        // Signals outrank declarations; a hosting declaration outranks a mobile signal.
        var type = hosting || mapped.Contains(IpNetworkType.Hosting) ? IpNetworkType.Hosting
            : mobile ? IpNetworkType.Mobile
            : mapped.FirstOrDefault(t => t != IpNetworkType.Unknown);
        bool Flag(string name) => B(root, "is_" + name) == true || B(risk, "is_" + name) == true
            || B(risk, name) == true || source == "ip-api" && B(root, name) == true;
        var hasNetworkInfo = type != IpNetworkType.Unknown || !string.IsNullOrWhiteSpace(organization)
            || !string.IsNullOrWhiteSpace(asNumber);
        var tor = Flag("tor");
        var abuser = Flag("abuser");
        if (!hasNetworkInfo && !tor && !abuser)
            throw new FormatException("无有效网络资料");
        var inferred = type == IpNetworkType.Unknown && hasNetworkInfo;
        return new()
        {
            Ip = expectedIp, Source = source,
            Type = inferred ? IpNetworkType.Residential : type,
            Organization = organization, Asn = NormalizeAsn(asNumber),
            IsProxy = Flag("proxy"), IsVpn = Flag("vpn"), IsTor = tor, IsAbuser = abuser,
            Inferred = inferred, TypeNeedsConfirmation = source == "ident.me" && type == IpNetworkType.Business,
            CheckedAt = checkedAt
        };
    }

    public static IpNetworkType MapType(string? type) => type?.Trim().ToLowerInvariant() switch
    {
        "isp" or "residential" => IpNetworkType.Residential,
        "hosting" => IpNetworkType.Hosting,
        "wireless" => IpNetworkType.Mobile,
        "business" or "education" or "government" or "banking" => IpNetworkType.Business,
        _ => IpNetworkType.Unknown
    };

    public static IpQualityResult? SelectBest(IEnumerable<IpQualityResult> results)
    {
        var all = results.ToList();
        var best = all.OrderBy(r => r.Type == IpNetworkType.Unknown ? 3 : r.TypeNeedsConfirmation ? 1 : r.Inferred ? 2 : 0)
            .ThenBy(r => r.Type == IpNetworkType.Hosting ? 0 : r.Type == IpNetworkType.Mobile ? 1 : 2).FirstOrDefault();
        return best == null ? null : best with
        {
            IsProxy = all.Any(r => r.IsProxy), IsVpn = all.Any(r => r.IsVpn),
            IsTor = all.Any(r => r.IsTor), IsAbuser = all.Any(r => r.IsAbuser)
        };
    }

    private static string? NormalizeAsn(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = Regex.Match(value.Trim(), @"^(?:AS)?(\d+)", RegexOptions.IgnoreCase);
        return match.Success ? "AS" + match.Groups[1].Value : value.Trim();
    }
    private static JsonElement O(JsonElement parent, string name) => parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(name, out var child) && child.ValueKind == JsonValueKind.Object ? child : default;
    private static string? S(JsonElement parent, string name) => parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(name, out var child) && child.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? string.IsNullOrWhiteSpace(child.ToString()) ? null : child.ToString() : null;
    private static bool? B(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var child)) return null;
        if (child.ValueKind is JsonValueKind.True or JsonValueKind.False) return child.GetBoolean();
        return child.ValueKind == JsonValueKind.String ? child.GetString()?.ToLowerInvariant() switch
        {
            "yes" or "true" => true, "no" or "false" => false, _ => null
        } : null;
    }
}
