using AwesomeAssertions;
using ServiceLib.Services.Privacy;
using Xunit;

namespace ServiceLib.Tests.Services;

public sealed class UdpFallbackProtectionTests
{
    [Fact]
    public void SessionFailure_ShouldNeverReportThatUdpIsBlocked()
    {
        using var protection = new UdpFallbackProtection(
            () => throw new UnauthorizedAccessException("denied"), _ => new(["browser.exe"], []));
        protection.Enable("chrome.exe");
        protection.ProtectedPathCount.Should().Be(0);
        protection.Description.Should().Contain("失败").And.NotContain("已阻止");
    }

    [Fact]
    public void MissingApplications_ShouldRemainExplicitlyPendingAndBeAddedWhenDiscovered()
    {
        var session = new FakeSession();
        var discovered = false;
        using var protection = new UdpFallbackProtection(() => session,
            _ => discovered ? new(["browser.exe"], []) : new([], ["chrome.exe"]));
        protection.Enable("chrome.exe");
        protection.Description.Should().Contain("尚未阻断");
        discovered = true;
        protection.Refresh();
        protection.ProtectedPathCount.Should().Be(1);
        protection.Description.Should().Contain("已阻止").And.Contain("IPv4/IPv6");
        protection.Dispose();
        session.Disposed.Should().BeTrue();
        protection.Enabled.Should().BeFalse();
        protection.ProtectedPathCount.Should().Be(0);
    }

    [Fact]
    public void ChangingApplications_ShouldInstallNewSessionBeforeReleasingOldProtection()
    {
        var order = new List<string>();
        var sessions = new Queue<FakeSession>([
            new("old", order), new("new", order)
        ]);
        using var protection = new UdpFallbackProtection(() => sessions.Dequeue(),
            names => new(names.ToArray(), []));
        protection.Enable("chrome.exe");
        protection.Enable("firefox.exe");
        order.Should().Equal("old:add", "new:add", "old:dispose");
        protection.ProtectedPathCount.Should().Be(1);
    }

    [Fact]
    public void PartialReplacementFailure_ShouldKeepExistingProtectionAndReportError()
    {
        var old = new FakeSession();
        var failed = new FakeSession { FailAdd = true };
        var sessions = new Queue<FakeSession>([old, failed]);
        using var protection = new UdpFallbackProtection(() => sessions.Dequeue(), names => new(names.ToArray(), []));
        protection.Enable("chrome.exe");
        protection.Enable("firefox.exe");
        old.Disposed.Should().BeFalse();
        failed.Disposed.Should().BeTrue();
        protection.Description.Should().Contain("失败").And.NotContain("已阻止");
    }

    [Theory]
    [InlineData("xray.exe")]
    [InlineData("sing-box.exe")]
    [InlineData("freedom.exe")]
    [InlineData("C:\\chrome.exe")]
    [InlineData("*")]
    public void RecursiveOrWildcardTargets_ShouldBeRejectedBeforeCreatingFilters(string applications)
    {
        var created = false;
        using var protection = new UdpFallbackProtection(
            () => { created = true; return new FakeSession(); }, _ => new([], []));
        var action = () => protection.Enable(applications);
        action.Should().Throw<ArgumentException>();
        created.Should().BeFalse();
    }

    [Fact]
    public async Task BlockOnlyMode_ShouldPreserveAcrossReloadAndReleaseOnExplicitStop()
    {
        var session = new FakeSession();
        var fallback = new UdpFallbackProtection(() => session, _ => new(["browser.exe"], []));
        var service = new UdpInterceptionService(fallback);
        var config = new Config
        {
            GuiItem = new()
            {
                EnableUdpInterception = false, BlockUdpWhenInterceptionFails = true,
                UdpInterceptionApplications = "chrome.exe"
            },
            TunModeItem = new()
        };
        try
        {
            await service.StartAsync(config, 10815, false, () => false, (_, _) => Task.CompletedTask);
            service.Status.Should().Contain("仅阻断").And.Contain("已阻止");
            await service.StopAsync(preserveProtection: true);
            session.Disposed.Should().BeFalse();
            service.Status.Should().Contain("已阻止");
            await service.StopAsync();
            session.Disposed.Should().BeTrue();
            service.Status.Should().NotContain("已阻止");
        }
        finally { await service.StopAsync(); }
    }

    [Fact]
    public async Task CoreNotRunning_ShouldKeepProtectionAndDisablingShouldReleaseIt()
    {
        var session = new FakeSession();
        var fallback = new UdpFallbackProtection(() => session, _ => new(["browser.exe"], []));
        var service = new UdpInterceptionService(fallback);
        var config = new Config
        {
            GuiItem = new() { BlockUdpWhenInterceptionFails = true }, TunModeItem = new()
        };
        try
        {
            await service.StartAsync(config, 10815, true, () => false, (_, _) => Task.CompletedTask);
            service.Status.Should().Contain("等待内核").And.Contain("已阻止");
            config.GuiItem.BlockUdpWhenInterceptionFails = false;
            await service.StartAsync(config, 10815, true, () => false, (_, _) => Task.CompletedTask);
            session.Disposed.Should().BeTrue();
            service.Status.Should().NotContain("已阻止");
        }
        finally { await service.StopAsync(); }
    }

    [Fact]
    public async Task UnsupportedInterceptionConfiguration_ShouldKeepTheIndependentBlock()
    {
        var session = new FakeSession();
        var fallback = new UdpFallbackProtection(() => session, _ => new(["browser.exe"], []));
        var service = new UdpInterceptionService(fallback);
        var config = new Config
        {
            GuiItem = new() { BlockUdpWhenInterceptionFails = true }, TunModeItem = new()
        };
        try
        {
            await service.StartAsync(config, 10815, false, () => true, (_, _) => Task.CompletedTask);
            service.Status.Should().Contain("未接管").And.Contain("已阻止");
            session.Disposed.Should().BeFalse();
        }
        finally { await service.StopAsync(); }
    }

    [Fact]
    public async Task TunMode_ShouldReleaseFallbackInsteadOfBlockingTheTunTraffic()
    {
        var session = new FakeSession();
        var fallback = new UdpFallbackProtection(() => session, _ => new(["browser.exe"], []));
        var service = new UdpInterceptionService(fallback);
        var config = new Config
        {
            GuiItem = new() { EnableUdpInterception = false, BlockUdpWhenInterceptionFails = true },
            TunModeItem = new()
        };
        try
        {
            await service.StartAsync(config, 10815, false, () => false, (_, _) => Task.CompletedTask);
            config.GuiItem.EnableUdpInterception = true;
            config.TunModeItem.EnableTun = true;
            await service.StartAsync(config, 10815, false, () => true, (_, _) => Task.CompletedTask);
            session.Disposed.Should().BeTrue();
            service.Status.Should().Contain("TUN").And.NotContain("已阻止");
        }
        finally { await service.StopAsync(); }
    }

    [Fact]
    public void ConfigurationRoundTrip_ShouldBeOptInAndPreserveTheExplicitChoice()
    {
        new GUIItem().BlockUdpWhenInterceptionFails.Should().BeFalse();
        var config = new Config { GuiItem = new() { BlockUdpWhenInterceptionFails = true }, PrivacyDefaultsVersion = 0 };
        ConfigHandler.ApplyPrivacyDefaults(config);
        config.GuiItem.BlockUdpWhenInterceptionFails.Should().BeTrue();
        JsonUtils.Deserialize<Config>(JsonUtils.Serialize(config))!.GuiItem.BlockUdpWhenInterceptionFails.Should().BeTrue();
    }

    [Fact]
    public void PathResolver_ShouldNeverTrustRelativePathsOrAFileWithAnotherName()
    {
        var path = Environment.ProcessPath!;
        var name = Path.GetFileName(path);
        UdpProtectionApplications.IsAllowedPath(name, path).Should().BeTrue();
        UdpProtectionApplications.IsAllowedPath(name, name).Should().BeFalse();
        UdpProtectionApplications.IsAllowedPath("chrome.exe", path).Should().BeFalse();
        UdpProtectionApplications.Resolve([Guid.NewGuid() + ".exe"]).UnresolvedNames.Should().ContainSingle();
    }

    [Fact]
    public void WfpInterop_ShouldMatchWindowsSdkX64Layouts()
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8) Assert.Skip("Windows x64 SDK layout.");
        var type = typeof(WfpUdpBlockSession);
        Type Nested(string name) => type.GetNestedType(name, BindingFlags.NonPublic)!;
        Marshal.SizeOf(Nested("Filter")).Should().Be(200);
        Marshal.SizeOf(Nested("Session")).Should().Be(72);
        Marshal.SizeOf(Nested("Condition")).Should().Be(40);
        Marshal.SizeOf(Nested("SubLayer")).Should().Be(72);
        Marshal.OffsetOf(Nested("Filter"), "Conditions").ToInt32().Should().Be(120);
        Marshal.OffsetOf(Nested("Filter"), "Action").ToInt32().Should().Be(128);
        Marshal.OffsetOf(Nested("Filter"), "Context").ToInt32().Should().Be(152);
    }

    private sealed class FakeSession(string name = "", List<string>? order = null) : IUdpBlockSession
    {
        private readonly HashSet<string> _paths = [];
        public bool Disposed { get; private set; }
        public bool FailAdd { get; init; }
        public IReadOnlyCollection<string> Applications => _paths;
        public void AddApplications(IEnumerable<string> paths)
        {
            if (FailAdd) throw new IOException("filter add failed");
            _paths.UnionWith(paths);
            order?.Add(name + ":add");
        }
        public void Dispose()
        {
            Disposed = true;
            _paths.Clear();
            order?.Add(name + ":dispose");
        }
    }
}
