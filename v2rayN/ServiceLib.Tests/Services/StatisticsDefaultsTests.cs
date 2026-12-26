using AwesomeAssertions;
using Xunit;

namespace ServiceLib.Tests.Services;

public class StatisticsDefaultsTests
{
    [Fact]
    public void NewSettings_ShouldEnableStatistics()
    {
        var settings = new GUIItem();
        settings.EnableStatistics.Should().BeTrue();
    }

    [Fact]
    public void OldSettings_ShouldEnableStatisticsOnce()
    {
        var config = JsonUtils.Deserialize<Config>(
            """{"GuiItem":{"EnableStatistics":false}}""")!;
        ConfigHandler.ApplyStatisticsDefaults(config);
        config.StatisticsDefaultsVersion.Should().Be(1);
        config.GuiItem.EnableStatistics.Should().BeTrue();

        config.GuiItem.EnableStatistics = false;
        var reloaded = JsonUtils.Deserialize<Config>(JsonUtils.Serialize(config))!;
        ConfigHandler.ApplyStatisticsDefaults(reloaded);
        reloaded.GuiItem.EnableStatistics.Should().BeFalse();
    }

    [Fact]
    public void MissingSettings_ShouldGetEnabledDefaults()
    {
        var config = new Config();
        ConfigHandler.ApplyStatisticsDefaults(config);
        config.GuiItem.EnableStatistics.Should().BeTrue();
    }
}