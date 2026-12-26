using ServiceLib.Handler.SysProxy;
using Xunit;

namespace ServiceLib.Tests.Services;

public sealed class SystemProxySettingsTests
{
    [Theory]
    [InlineData("socks={ip}:{socks_port}")]
    [InlineData("https=http://{ip}:{http_port}")]
    public void LegacyProtocolSettingsUseTheDefaultHttpEndpoint(string legacyProtocol)
    {
        var config = JsonUtils.Deserialize<Config>($$"""
            {
              "SystemProxyItem": {
                "SystemProxyAdvancedProtocol": "{{legacyProtocol}}",
                "SystemProxyExceptions": "localhost;127.*",
                "NotProxyLocalAddress": true
              }
            }
            """)!;
        var arguments = new object?[] { config, 18108, null, null };
        var formatter = typeof(SysProxyHandler).GetMethod("GetWindowsProxyString", BindingFlags.Static | BindingFlags.NonPublic)!;
        formatter.Invoke(null, arguments);

        Assert.Equal("127.0.0.1:18108", arguments[2]);
        Assert.Equal("<local>;localhost;127.*", arguments[3]);
        Assert.DoesNotContain("SystemProxyAdvancedProtocol", JsonUtils.Serialize(config));
    }
}
