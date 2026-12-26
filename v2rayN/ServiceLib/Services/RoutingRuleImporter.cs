using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace ServiceLib.Services;

public sealed record RoutingRuleImportResult(List<RulesItem> Rules, bool IsClassical, int EntryCount, int DuplicateCount);

public static class RoutingRuleImporter
{
    public const int MaxCharacters = 16 * 1024 * 1024;
    public const int MaxEntries = 1_000_000;
    public const int EntriesPerRule = 1024;

    public static RoutingRuleImportResult Parse(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("规则文件为空。");
        if (text.Length > MaxCharacters) throw new InvalidDataException("规则文件超过 16M 字符限制。");
        text = text.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (text.StartsWith('['))
        {
            var native = JsonUtils.Deserialize<List<RulesItem>>(text);
            if (native is not { Count: > 0 } || native.Any(rule => rule is null))
                throw new InvalidDataException("无效的 JSON 路由规则。");
            if (native.Count > MaxEntries) throw new InvalidDataException("规则数量超过限制。");
            foreach (var rule in native)
            {
                cancellationToken.ThrowIfCancellationRequested();
                rule.Id = Utils.GetGuid(false);
            }
            return new(native, false, native.Count, 0);
        }

        var parser = new Parser(new StringReader(text));
        var rules = new List<RulesItem>();
        var seen = new HashSet<(bool Domain, string Value)>();
        RulesItem? batch = null;
        var entries = 0;
        var duplicates = 0;
        try
        {
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            parser.Consume<MappingStart>();
            var key = parser.Consume<Scalar>();
            if (key.Value != "payload") throw new InvalidDataException("需要包含 payload 的 classical YAML 规则文件。");
            parser.Consume<SequenceStart>();
            while (!parser.Accept<SequenceEnd>(out _))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var scalar = parser.Consume<Scalar>();
                if (++entries > MaxEntries) throw new InvalidDataException("规则数量超过限制。");
                var (domain, value) = ParseEntry(scalar.Value, scalar.Start.Line);
                if (!seen.Add((domain, value)))
                {
                    duplicates++;
                    continue;
                }
                var values = domain ? batch?.Domain : batch?.Ip;
                if (values == null || values.Count >= EntriesPerRule)
                {
                    batch = new RulesItem
                    {
                        Id = Utils.GetGuid(false), OutboundTag = Global.ProxyTag, Remarks = "Classical",
                        Domain = domain ? [] : null, Ip = domain ? null : []
                    };
                    rules.Add(batch);
                    values = domain ? batch.Domain : batch.Ip;
                }
                values!.Add(value);
            }
            parser.Consume<SequenceEnd>();
            parser.Consume<MappingEnd>();
            parser.Consume<DocumentEnd>();
            parser.Consume<StreamEnd>();
        }
        catch (YamlException ex)
        {
            throw new InvalidDataException($"YAML 第 {ex.Start.Line} 行格式无效；payload 只能包含规则字符串。", ex);
        }
        if (entries == 0) throw new InvalidDataException("payload 没有可导入的规则。");
        return new(rules, true, entries, duplicates);
    }

    private static (bool Domain, string Value) ParseEntry(string entry, long line)
    {
        var comma = entry.IndexOf(',');
        if (comma <= 0) throw new InvalidDataException($"第 {line} 行缺少规则类型或目标。");
        var kind = entry[..comma].Trim().ToUpperInvariant();
        var value = entry[(comma + 1)..].Trim();
        if (value.Length == 0 || value.Length > 4096 || value.Any(char.IsControl))
            throw new InvalidDataException($"第 {line} 行的规则目标无效。");
        if (kind != "DOMAIN-REGEX" && value.Contains(','))
            throw new InvalidDataException($"第 {line} 行含出口或附加参数；请使用不含策略和 no-resolve 的 classical provider 文件。");
        switch (kind)
        {
            case "DOMAIN":
                return (true, "full:" + NormalizeDomain(value, false, line));
            case "DOMAIN-SUFFIX":
                return (true, "domain:" + NormalizeDomain(value, true, line));
            case "DOMAIN-KEYWORD":
                return (true, "keyword:" + value.ToLowerInvariant());
            case "DOMAIN-REGEX":
                return (true, "regexp:" + value.Replace(",", Global.RoutingRuleComma));
            case "IP-CIDR":
            case "IP-CIDR6":
                if (!System.Net.IPNetwork.TryParse(value, out var network)
                    || network.BaseAddress.AddressFamily != (kind == "IP-CIDR"
                        ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6))
                    throw new InvalidDataException($"第 {line} 行的 {kind} 地址无效。");
                return (false, network.ToString());
            default:
                throw new InvalidDataException($"第 {line} 行的 {kind} 暂不支持；没有导入任何规则。");
        }
    }

    private static string NormalizeDomain(string value, bool suffix, long line)
    {
        value = value.TrimEnd('.');
        if (suffix) value = value.StartsWith("*.") ? value[2..] : value.TrimStart('.');
        try
        {
            // Most providers contain ASCII DNS names; avoid IDN conversion for every entry.
            if (value.Any(character => character > 127)) value = new IdnMapping().GetAscii(value);
            if (value.Length == 0 || value.Length > 253) throw new ArgumentException();
            var labelStart = 0;
            for (var index = 0; index <= value.Length; index++)
            {
                if (index == value.Length || value[index] == '.')
                {
                    var length = index - labelStart;
                    if (length is < 1 or > 63 || value[labelStart] == '-' || value[index - 1] == '-')
                        throw new ArgumentException();
                    labelStart = index + 1;
                }
                else if (!char.IsAsciiLetterOrDigit(value[index]) && value[index] is not ('-' or '_'))
                    throw new ArgumentException();
            }
            return value.ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            throw new InvalidDataException($"第 {line} 行的域名无效。");
        }
    }

    public static Uri NormalizeSourceUrl(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http"))
            throw new InvalidDataException("请输入有效的 HTTP 或 HTTPS 规则链接。");
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 5 && parts[2] == "blob")
                return new Uri($"https://raw.githubusercontent.com/{parts[0]}/{parts[1]}/{string.Join('/', parts.Skip(3))}");
        }
        return uri;
    }

    public static async Task<string> ReadTextAsync(TextReader reader, CancellationToken cancellationToken = default)
    {
        var builder = new StringBuilder();
        var buffer = new char[8192];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
        {
            if (builder.Length + count > MaxCharacters)
                throw new InvalidDataException("规则文件超过 16M 字符限制。");
            builder.Append(buffer, 0, count);
        }
        return builder.ToString();
    }
}
