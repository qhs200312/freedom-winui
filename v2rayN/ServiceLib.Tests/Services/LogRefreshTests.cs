using AwesomeAssertions;
using ReactiveUI.Builder;
using ServiceLib.Tests.CoreConfig;
using ServiceLib.ViewModels;
using Xunit;

namespace ServiceLib.Tests.Services;

[Collection("UDP interception config")]
public sealed class LogRefreshTests : IDisposable
{
    private readonly Config _original = AppManager.Instance.Config;
    private readonly bool _originalVisibility = AppManager.Instance.ShowInTaskbar;
    private readonly Config _config = CoreConfigTestFactory.CreateConfig();

    public LogRefreshTests()
    {
        RxAppBuilder.CreateReactiveUIBuilder().WithCoreServices().BuildApp();
        _config.MsgUIItem.AutoRefresh = false;
        CoreConfigTestFactory.BindAppManagerConfig(_config);
        AppManager.Instance.ShowInTaskbar = false;
    }

    [Fact]
    public async Task PausedLogs_ShouldRemainAvailableForManualRefreshExactlyOnce()
    {
        var rendered = new List<string>();
        using var model = CreateModel(rendered);
        NoticeManager.Instance.SendMessage("before opening log page");
        rendered.Should().BeEmpty();
        await model.RefreshAsync();
        rendered.Should().ContainSingle().Which.Should().Contain("before opening log page");
        await model.RefreshAsync();
        rendered.Should().ContainSingle();
        model.AutoRefresh.Should().BeFalse();
    }

    [Fact]
    public async Task Resume_ShouldDisplayPausedMessagesWithoutNeedingAnotherCoreEvent()
    {
        AppManager.Instance.ShowInTaskbar = true;
        var output = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var model = new MsgViewModel((_, text) =>
        {
            output.TrySetResult((string)text!);
            return Task.FromResult(true);
        });
        NoticeManager.Instance.SendMessage("queued while paused");
        output.Task.IsCompleted.Should().BeFalse();
        model.AutoRefresh = true;
        (await output.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))
            .Should().Contain("queued while paused");
        _config.MsgUIItem.AutoRefresh.Should().BeTrue();
    }

    [Fact]
    public async Task Clear_ShouldRemovePausedBacklog()
    {
        var rendered = new List<string>();
        using var model = CreateModel(rendered);
        NoticeManager.Instance.SendMessage("old");
        model.ClearPending();
        NoticeManager.Instance.SendMessage("new");
        await model.RefreshAsync();
        rendered.Should().ContainSingle().Which.Should().Contain("new").And.NotContain("old");
    }

    [Fact]
    public async Task HiddenWindow_ShouldRetainLogsAndBoundMemoryForLargeBursts()
    {
        var rendered = new List<string>();
        using var model = CreateModel(rendered);
        model.AutoRefresh = true;
        for (var index = 0; index < 600; index++) NoticeManager.Instance.SendMessage($"message-{index:D3}");
        await model.RefreshAsync();
        rendered.Single().Should().Contain("message-599").And.NotContain("message-000");
        rendered.Clear();
        NoticeManager.Instance.SendMessage(new string('x', 500_000) + "end");
        await model.RefreshAsync();
        rendered.Single().Length.Should().BeLessThanOrEqualTo(200_000);
        rendered.Single().Should().EndWith("end" + Environment.NewLine);
    }

    [Fact]
    public async Task Filter_ShouldContinueMatchingAndAnInvalidPatternShouldNotLoseLogs()
    {
        var rendered = new List<string>();
        using var model = CreateModel(rendered);
        model.MsgFilter = "error";
        NoticeManager.Instance.SendMessage("info");
        NoticeManager.Instance.SendMessage("error: test");
        await model.RefreshAsync();
        rendered.Single().Should().Contain("error: test").And.NotContain("info");
        rendered.Clear();
        model.MsgFilter = "[";
        NoticeManager.Instance.SendMessage("unfiltered message");
        await model.RefreshAsync();
        rendered.Single().Should().Contain("日志筛选已暂停").And.Contain("unfiltered message");
    }

    [Fact]
    public async Task ConcurrentManualRefresh_ShouldNotDuplicateMessages()
    {
        var rendered = new List<string>();
        using var model = CreateModel(rendered);
        NoticeManager.Instance.SendMessage("one event");
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => model.RefreshAsync()));
        rendered.Should().ContainSingle();
        model.Dispose();
        NoticeManager.Instance.SendMessage("after disposal");
        await model.RefreshAsync();
        rendered.Should().ContainSingle();
    }

    private static MsgViewModel CreateModel(List<string> rendered) => new((_, text) =>
    {
        rendered.Add((string)text!);
        return Task.FromResult(true);
    });

    public void Dispose()
    {
        CoreConfigTestFactory.BindAppManagerConfig(_original);
        AppManager.Instance.ShowInTaskbar = _originalVisibility;
    }
}
