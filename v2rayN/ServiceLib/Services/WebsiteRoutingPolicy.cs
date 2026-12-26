namespace ServiceLib.Services;

/// <summary>Keeps a site's documented companion hosts on the selected exit without overriding explicit user rules.</summary>
public static class WebsiteRoutingPolicy
{
    // DMM's service domains are also listed by v2fly/domain-list-community (data/dmm, data/dmm-porn).
    // FANZA's current entry domain is separate from its DMM login, API and resource domains.
    private static readonly string[][] ServiceDomains =
    [
        ["fanza.jp", "dmm.co.jp", "dmm.com", "dmm-extension.com"]
    ];

    public static List<RulesItem> EffectiveRules(IEnumerable<RulesItem> customRules, IEnumerable<RulesItem> presetRules)
    {
        var custom = JsonUtils.DeepCopy(customRules.ToList());
        List<RulesItem> companions = [];
        foreach (var rule in custom)
        {
            if (!rule.Enabled || !IsWebsiteRule(rule)) continue;
            var associated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var domain in rule.Domain!)
            {
                if (!domain.StartsWith("domain:", StringComparison.OrdinalIgnoreCase)) continue;
                var host = domain[7..].TrimEnd('.');
                foreach (var group in ServiceDomains.Where(group => group.Any(root => IsWithin(host, root))))
                    foreach (var root in group) associated.Add("domain:" + root);
            }
            associated.ExceptWith(rule.Domain!);
            if (associated.Count == 0) continue;
            var companion = JsonUtils.DeepCopy(rule);
            companion.Id = rule.Id + "-companions";
            companion.Domain = associated.Order(StringComparer.Ordinal).ToList();
            companions.Add(companion);
        }
        // Explicit host rules (including direct/block exceptions) win over automatically associated hosts.
        // Put associations before a custom default route and before the base preset's IP/category rules.
        var beforeDefault = custom.FindIndex(RoutingNodeSelection.IsDefaultRule);
        custom.InsertRange(beforeDefault < 0 ? custom.Count : beforeDefault, companions);
        custom.AddRange(JsonUtils.DeepCopy(presetRules.ToList()));
        return custom;
    }

    public static bool IsWebsiteRule(RulesItem rule) =>
        rule.RuleType != ERuleType.DNS && rule.Domain?.Count > 0
        && !(rule.Ip?.Count > 0 || rule.Process?.Count > 0 || rule.Protocol?.Count > 0 || rule.InboundTag?.Count > 0)
        && rule.Port.IsNullOrEmpty()
        && (rule.Network.IsNullOrEmpty() || rule.Network is "tcp,udp" or "udp,tcp");

    public static IEnumerable<RulesItem> InterceptedPinnedRules(CoreConfigContext context) =>
        context.RoutingRules.Where(rule => rule.Enabled && rule.RuleType != ERuleType.DNS
            && RoutingNodeSelection.TryGetIndexId(rule.OutboundTag, out _)
            && (rule.Domain?.Count > 0 || rule.Ip?.Count > 0)
            && !(rule.Process?.Count > 0 || rule.InboundTag?.Count > 0));

    public static string DnsTag(string outboundTag) =>
        "node-dns-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(outboundTag)))[..16].ToLowerInvariant();

    private static bool IsWithin(string host, string root) =>
        host.Equals(root, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + root, StringComparison.OrdinalIgnoreCase);
}
