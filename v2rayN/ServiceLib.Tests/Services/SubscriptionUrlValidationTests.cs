using AwesomeAssertions;
using ServiceLib.Tests.CoreConfig;
using Xunit;

namespace ServiceLib.Tests.Services;

[Collection("UDP interception config")]
public sealed class SubscriptionUrlValidationTests
{
    [Theory]
    [InlineData("https://192.0.2.10:29522:2096/synthetic-token")]
    [InlineData("HTTPS://example.test:1234:5678/sub?token=synthetic-token")]
    public async Task DuplicatePorts_ShouldProduceSpecificErrorWithoutImportOrTokenDisclosure(string url)
    {
        ClipboardSubscriptionImport.IsSubscriptionUrl(url).Should().BeFalse();
        var error = ClipboardSubscriptionImport.GetValidationError(url);
        error.Should().Contain("多个端口").And.NotContain("synthetic-token").And.NotContain(url);
        var notifications = new List<string>();
        using var subscription = AppEvents.SendSnackMsgRequested.AsObservable().Subscribe(notifications.Add);
        var config = CoreConfigTestFactory.CreateConfig();
        (await ConfigHandler.AddBatchServers(config, url, "", false)).Should().Be(-1);
        (await ConfigHandler.AddSubItem(config, url)).Should().Be(-1);
        notifications.Should().HaveCount(2).And.OnlyContain(text => text.Contains("多个端口"));
    }

    [Theory]
    [InlineData("https://example.test:29522/sub")]
    [InlineData("https://192.0.2.10:2096/sub?example=a:b")]
    [InlineData("https://[2001:db8::1]:2096/sub")]
    [InlineData("https://example.test/sub")]
    [InlineData("http://localhost:8080/sub")]
    public void SinglePortAndBracketedIPv6_ShouldRemainValid(string url)
    {
        ClipboardSubscriptionImport.IsSubscriptionUrl(url).Should().BeTrue();
        ClipboardSubscriptionImport.GetValidationError(url).Should().BeNull();
    }

    [Theory]
    [InlineData("https://example.test:65536/sub")]
    [InlineData("https://example.test:0/sub")]
    [InlineData("https://example.test:abc/sub")]
    [InlineData("https://[2001:db8::1/sub")]
    public void InvalidAuthority_ShouldReportUrlErrorWithoutGuessing(string url)
    {
        ClipboardSubscriptionImport.GetValidationError(url).Should().Contain("格式不正确");
    }

    [Fact]
    public void NodeAndMixedClipboard_ShouldOnlyValidateHttpSubscriptionLines()
    {
        ClipboardSubscriptionImport.GetValidationError("vless://synthetic-node").Should().BeNull();
        ClipboardSubscriptionImport.GetValidationError(
            "vless://synthetic-node\r\nhttps://example.test:123:456/sub").Should().Contain("多个端口");
    }
}
