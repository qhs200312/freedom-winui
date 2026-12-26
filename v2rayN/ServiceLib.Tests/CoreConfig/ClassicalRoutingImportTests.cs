using AwesomeAssertions;
using ReactiveUI.Builder;
using ServiceLib.ViewModels;
using Xunit;

namespace ServiceLib.Tests.CoreConfig;

[Collection("UDP interception config")]
public class ClassicalRoutingImportTests
{
    private const string Sample = """
        # A policy-free Clash classical rule provider.
        payload:
          - DOMAIN,developers.facebook.com
          - 'DOMAIN-SUFFIX,meta.ai'
          - DOMAIN-SUFFIX,*.WhatsApp.COM.
          - DOMAIN-KEYWORD,facebook
          - 'DOMAIN-REGEX,^cdn[0-9]{1,3}\.example\.com$'
          - IP-CIDR,198.51.100.0/24
          - IP-CIDR6,2001:db8::/32
        """;

    static ClassicalRoutingImportTests() =>
        RxAppBuilder.CreateReactiveUIBuilder().WithCoreServices().BuildApp();

    [Fact]
    public void Classical_ShouldPreserveExactSuffixKeywordRegexAndIpSemantics()
    {
        var result = RoutingRuleImporter.Parse(Sample, TestContext.Current.CancellationToken);
        result.IsClassical.Should().BeTrue();
        result.EntryCount.Should().Be(7);
        result.Rules.Should().HaveCount(2);
        result.Rules[0].Domain.Should().Equal("full:developers.facebook.com", "domain:meta.ai",
            "domain:whatsapp.com", "keyword:facebook", @"regexp:^cdn[0-9]{1<COMMA>3}\.example\.com$");
        result.Rules[1].Ip.Should().Equal("198.51.100.0/24", "2001:db8::/32");
        result.Rules.Should().OnlyContain(rule => rule.OutboundTag == Global.ProxyTag && rule.Enabled);
    }

    [Fact]
    public void Classical_ShouldHandleBomCommentsFlowStyleAndDuplicates()
    {
        var result = RoutingRuleImporter.Parse("\uFEFFpayload: ['DOMAIN-SUFFIX,Meta.AI', \"DOMAIN-SUFFIX,meta.ai\", 'DOMAIN,meta.ai'] # comment",
            TestContext.Current.CancellationToken);
        result.EntryCount.Should().Be(3);
        result.DuplicateCount.Should().Be(1);
        result.Rules.Single().Domain.Should().Equal("domain:meta.ai", "full:meta.ai");
    }

    [Fact]
    public void InternationalDomainAndCancelledImport_ShouldBeHandledExplicitly()
    {
        var imported = RoutingRuleImporter.Parse("payload: ['DOMAIN-SUFFIX,例子.测试']",
            TestContext.Current.CancellationToken);
        imported.Rules.Single().Domain.Should().Equal("domain:xn--fsqu00a.xn--0zwm56d");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var parse = () => RoutingRuleImporter.Parse(Sample, cancelled.Token);
        parse.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public async Task OversizedInput_ShouldFailBeforeParsingOrImporting()
    {
        var text = new string(' ', RoutingRuleImporter.MaxCharacters + 1);
        var parse = () => RoutingRuleImporter.Parse(text, TestContext.Current.CancellationToken);
        parse.Should().Throw<InvalidDataException>();
        using var reader = new StringReader(text);
        var read = () => RoutingRuleImporter.ReadTextAsync(reader, TestContext.Current.CancellationToken);
        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("payload: []")]
    [InlineData("rules: [DOMAIN,example.com]")]
    [InlineData("payload: [42]")]
    [InlineData("payload:\n - DOMAIN,example.com\n - SRC-IP-CIDR,192.168.0.0/16")]
    [InlineData("payload: ['DOMAIN,example.com,DIRECT']")]
    [InlineData("payload: ['IP-CIDR,198.51.100.0/24,no-resolve']")]
    [InlineData("payload: ['DOMAIN,https://example.com']")]
    [InlineData("payload: ['IP-CIDR6,198.51.100.0/24']")]
    [InlineData("payload: ['DOMAIN,example.com']\nextra: true")]
    [InlineData("payload: ['DOMAIN,example.com']\n---\npayload: ['DOMAIN,other.test']")]
    [InlineData("payload: [{DOMAIN: example.com}]")]
    [InlineData("payload: [*missing]")]
    public void InvalidOrUnsupportedInput_ShouldFailWithoutReturningPartialRules(string text)
    {
        var parse = () => RoutingRuleImporter.Parse(text, TestContext.Current.CancellationToken);
        parse.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void NativeJson_ShouldRetainRulesAndPoliciesAndRefreshIdentity()
    {
        var result = RoutingRuleImporter.Parse("""
            [{"Id":"old","Domain":["domain:example.com"],"OutboundTag":"node:secondary","Enabled":false},
             {"Network":"tcp,udp","OutboundTag":"direct"}]
            """, TestContext.Current.CancellationToken);
        result.IsClassical.Should().BeFalse();
        result.Rules[0].Id.Should().NotBe("old");
        result.Rules[0].OutboundTag.Should().Be("node:secondary");
        result.Rules[0].Enabled.Should().BeFalse();
        result.Rules[1].Network.Should().Be("tcp,udp");
        result.Rules[1].OutboundTag.Should().Be("direct");
    }

    [Fact]
    public async Task RegexComma_ShouldSurviveOpeningAndSavingInTheExistingEditor()
    {
        CoreConfigTestFactory.BindAppManagerConfig(CoreConfigTestFactory.CreateConfig());
        var imported = RoutingRuleImporter.Parse(Sample, TestContext.Current.CancellationToken).Rules[0];
        var before = imported.Domain!.ToArray();
        var editor = new RoutingRuleDetailsViewModel(imported, (_, _) => Task.FromResult(true));
        await editor.SaveCmd.Execute();
        imported.Domain.Should().Equal(before);
    }

    [Theory]
    [InlineData("https://github.com/MetaCubeX/meta-rules-dat/blob/meta/geo/geosite/classical/meta.yaml",
        "https://raw.githubusercontent.com/MetaCubeX/meta-rules-dat/meta/geo/geosite/classical/meta.yaml")]
    [InlineData("https://example.com/rules.yaml?version=2", "https://example.com/rules.yaml?version=2")]
    public void SourceUrl_ShouldAcceptRawLinksAndConvertGithubFilePages(string input, string expected) =>
        RoutingRuleImporter.NormalizeSourceUrl(input).AbsoluteUri.Should().Be(expected);

    [Theory]
    [InlineData("file:///C:/rules.yaml")]
    [InlineData("not a url")]
    public void InvalidSourceUrl_ShouldBeRejected(string text)
    {
        var normalize = () => RoutingRuleImporter.NormalizeSourceUrl(text);
        normalize.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task Import_ShouldSelectPinnedNodeAndInsertBeforeDefaultWithoutChangingExistingRules()
    {
        CoreConfigTestFactory.BindAppManagerConfig(CoreConfigTestFactory.CreateConfig());
        var viewModel = CreateEditor((_, value) =>
        {
            var options = (RoutingRuleImportOptions)value!;
            options.OutboundTag = "node:secondary";
            return Task.FromResult(true);
        });
        await viewModel.ImportRulesFromClipboardAsync(Sample);
        viewModel.RulesItems.Select(rule => rule.OutboundTag)
            .Should().Equal(Global.DirectTag, "node:secondary", "node:secondary", Global.ProxyTag);
        viewModel.RulesItems[0].Id.Should().Be("existing");
        viewModel.RulesItems[^1].Id.Should().Be("fallback");
        viewModel.ImportStatus.Should().Contain("7").And.Contain("2");
        viewModel.IsImporting.Should().BeFalse();
    }

    [Fact]
    public async Task CancelAndParseFailure_ShouldPreserveExistingRules()
    {
        CoreConfigTestFactory.BindAppManagerConfig(CoreConfigTestFactory.CreateConfig());
        var confirmations = 0;
        var viewModel = CreateEditor((_, _) => { confirmations++; return Task.FromResult(false); });
        await viewModel.ImportRulesFromClipboardAsync(Sample);
        viewModel.RulesItems.Select(rule => rule.Id).Should().Equal("existing", "fallback");
        viewModel.ImportStatus.Should().Be("已取消导入");
        await viewModel.ImportRulesFromClipboardAsync("payload: [UNSUPPORTED,example.com]");
        confirmations.Should().Be(1);
        viewModel.RulesItems.Select(rule => rule.Id).Should().Equal("existing", "fallback");
        viewModel.ImportStatus.Should().StartWith("导入失败");
    }

    [Fact]
    public async Task EmbeddedEditorImportCommands_ShouldPassTheirOwnerWithoutRequiringAnOpenDialog()
    {
        CoreConfigTestFactory.BindAppManagerConfig(CoreConfigTestFactory.CreateConfig());
        var requests = new List<(EViewAction Action, object? Owner)>();
        var editor = CreateEditor((action, owner) =>
        {
            requests.Add((action, owner));
            return Task.FromResult(true);
        });
        await editor.ImportRulesFromFileCmd.Execute();
        await editor.ImportRulesFromClipboardCmd.Execute();
        requests.Select(request => request.Action)
            .Should().Equal(EViewAction.ImportRulesFromFile, EViewAction.ImportRulesFromClipboard);
        requests.Should().OnlyContain(request => ReferenceEquals(request.Owner, editor));
        editor.RulesItems.Select(rule => rule.Id).Should().Equal("existing", "fallback");
    }

    [Fact]
    public async Task ReplaceAndFileImport_ShouldUseTheSameClassicalConversion()
    {
        CoreConfigTestFactory.BindAppManagerConfig(CoreConfigTestFactory.CreateConfig());
        var viewModel = CreateEditor((_, value) =>
        {
            var options = (RoutingRuleImportOptions)value!;
            options.Replace = true;
            options.OutboundTag = Global.DirectTag;
            return Task.FromResult(true);
        });
        var file = Path.Combine(Path.GetTempPath(), $"classical-{Guid.NewGuid():N}.yaml");
        try
        {
            await File.WriteAllTextAsync(file, Sample, TestContext.Current.CancellationToken);
            await viewModel.ImportRulesFromFileAsync(file);
            viewModel.RulesItems.Should().HaveCount(2).And.OnlyContain(rule => rule.OutboundTag == Global.DirectTag);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(ECoreType.Xray)]
    [InlineData(ECoreType.sing_box)]
    public async Task ImportedRules_ShouldGenerateValidNativeCoreConfiguration(ECoreType core)
    {
        var result = RoutingRuleImporter.Parse(Sample, TestContext.Current.CancellationToken);
        var context = UdpInterceptionRoutingTests.CreateContext(core);
        context.AppConfig.GuiItem.EnableUdpInterception = false;
        context.AppConfig.GuiItem.ProxyStunTraffic = false;
        context.RoutingItem!.RuleSet = JsonUtils.Serialize(result.Rules);
        var json = UdpInterceptionRoutingTests.Generate(context);
        if (core == ECoreType.Xray)
        {
            var rules = JsonUtils.Deserialize<V2rayConfig>(json)!.routing.rules;
            rules.Should().Contain(rule => rule.domain != null && rule.domain.Contains("full:developers.facebook.com")
                && rule.domain.Contains("domain:meta.ai"));
            rules.Should().Contain(rule => rule.ip != null && rule.ip.Contains("2001:db8::/32"));
        }
        else
        {
            var rules = JsonUtils.Deserialize<SingboxConfig>(json)!.route.rules;
            rules.Should().Contain(rule => rule.domain != null && rule.domain.Contains("developers.facebook.com")
                && rule.domain_suffix != null && rule.domain_suffix.Contains("meta.ai"));
            rules.Should().Contain(rule => rule.ip_cidr != null && rule.ip_cidr.Contains("2001:db8::/32"));
        }
        await PrivacyRoutingTests.CheckCoreIfConfigured(json, core == ECoreType.Xray
            ? "XRAY_VALIDATION_EXE" : "SINGBOX_VALIDATION_EXE", core == ECoreType.Xray
            ? ["run", "-test", "-c"] : ["check", "-c"]);
    }

    [Fact]
    public void LargeProvider_ShouldKeepAllTargetsButBoundRuleRowsAndPreviewSize()
    {
        var text = CreateLargeSource(100_000);
        var result = RoutingRuleImporter.Parse(text, TestContext.Current.CancellationToken);
        result.Rules.Should().HaveCount(98);
        result.Rules.Sum(rule => rule.Domain!.Count).Should().Be(100_000);
        result.Rules.Should().OnlyContain(rule => rule.Domain!.Count <= RoutingRuleImporter.EntriesPerRule);
        CoreConfigTestFactory.BindAppManagerConfig(CoreConfigTestFactory.CreateConfig());
        var viewModel = new RoutingRuleSettingViewModel(new RoutingItem
        {
            Id = "large", RuleSet = JsonUtils.Serialize(result.Rules, false)
        }, null);
        viewModel.RulesItems.Should().HaveCount(98);
        viewModel.RulesItems.Should().OnlyContain(rule => rule.Domains.Length < 400);
        JsonUtils.Deserialize<List<RulesItem>>(JsonUtils.Serialize(result.Rules))!
            .Sum(rule => rule.Domain!.Count).Should().Be(100_000);
    }

    [Fact]
    public async Task ActualMetaFixtureAndLargeProviders_ShouldRecordImportPerformance()
    {
        var path = Environment.GetEnvironmentVariable("METACUBE_CLASSICAL_FIXTURE");
        if (string.IsNullOrEmpty(path)) Assert.Skip("Set METACUBE_CLASSICAL_FIXTURE to the downloaded upstream snapshot.");
        var sample = await File.ReadAllTextAsync(path!, TestContext.Current.CancellationToken);
        var parsed = RoutingRuleImporter.Parse(sample, TestContext.Current.CancellationToken);
        parsed.Rules.SelectMany(rule => rule.Domain ?? []).Should().Contain("domain:meta.ai")
            .And.Contain("full:developers.facebook.com");
        var evidence = new List<object>();
        RoutingRuleImporter.Parse(CreateLargeSource(1000), TestContext.Current.CancellationToken);
        foreach (var count in new[] { 0, 10_000, 100_000 })
        {
            var text = count == 0 ? sample : CreateLargeSource(count);
            for (var round = 0; round < 3; round++)
            {
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var clock = Stopwatch.StartNew();
                var result = RoutingRuleImporter.Parse(text, TestContext.Current.CancellationToken);
                var parseMs = clock.Elapsed.TotalMilliseconds;
                var parseBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                var json = JsonUtils.Serialize(result.Rules, false);
                CoreConfigTestFactory.BindAppManagerConfig(CoreConfigTestFactory.CreateConfig());
                clock.Restart();
                var viewModel = new RoutingRuleSettingViewModel(new RoutingItem { Id = "benchmark", RuleSet = json }, null);
                var viewModelMs = clock.Elapsed.TotalMilliseconds;
                viewModel.RulesItems.Count.Should().Be(result.Rules.Count);
                foreach (var core in new[] { ECoreType.Xray, ECoreType.sing_box })
                {
                    var context = UdpInterceptionRoutingTests.CreateContext(core);
                    context.AppConfig.GuiItem.EnableUdpInterception = false;
                    context.AppConfig.GuiItem.ProxyStunTraffic = false;
                    context.RoutingItem!.RuleSet = json;
                    clock.Restart();
                    var native = UdpInterceptionRoutingTests.Generate(context);
                    var generateMs = clock.Elapsed.TotalMilliseconds;
                    await PrivacyRoutingTests.CheckCoreIfConfigured(native, core == ECoreType.Xray
                        ? "XRAY_VALIDATION_EXE" : "SINGBOX_VALIDATION_EXE", core == ECoreType.Xray
                        ? ["run", "-test", "-c"] : ["check", "-c"]);
                    evidence.Add(new { round, source = count == 0 ? "upstream-meta" : "synthetic", core = core.ToString(),
                        result.EntryCount, rows = result.Rules.Count, characters = text.Length,
                        parseMs, parseAllocatedBytes = parseBytes, viewModelMs, generateMs });
                }
            }
        }
        var output = Environment.GetEnvironmentVariable("CLASSICAL_IMPORT_ARTIFACTS");
        if (!string.IsNullOrEmpty(output))
        {
            Directory.CreateDirectory(output);
            await File.WriteAllTextAsync(Path.Combine(output, "performance.json"),
                JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }),
                TestContext.Current.CancellationToken);
        }
    }

    private static string CreateLargeSource(int count)
    {
        var text = new StringBuilder("payload:\n");
        for (var index = 0; index < count; index++)
            text.Append("  - DOMAIN-SUFFIX,domain").Append(index).Append(".example.test\n");
        return text.ToString();
    }

    private static RoutingRuleSettingViewModel CreateEditor(Func<EViewAction, object?, Task<bool>> callback) =>
        new(new RoutingItem
        {
            Id = "test", RuleSet = JsonUtils.Serialize(new List<RulesItem>
            {
                new() { Id = "existing", Domain = ["domain:existing.test"], OutboundTag = Global.DirectTag },
                new() { Id = "fallback", Network = "tcp,udp", OutboundTag = Global.ProxyTag }
            })
        }, callback);
}
