using AwesomeAssertions;
using ReactiveUI.Builder;
using ServiceLib.Tests.CoreConfig;
using ServiceLib.ViewModels;
using Xunit;

namespace ServiceLib.Tests.Services;

[Collection("UDP interception config")]
public sealed class RuntimeLogTests : IDisposable
{
    private readonly Config _original = AppManager.Instance.Config;
    private readonly bool _originalVisibility = AppManager.Instance.ShowInTaskbar;

    [Fact]
    public void Defaults_ShouldEnableConnectionLogsAndRefreshOnce()
    {
        var config = JsonUtils.Deserialize<Config>(
            """{"CoreBasicItem":{"LogEnabled":false,"Loglevel":"warning"},"MsgUIItem":{"AutoRefresh":false}}""")!;
        ConfigHandler.ApplyRuntimeLogDefaults(config);
        config.CoreBasicItem.LogEnabled.Should().BeTrue();
        config.CoreBasicItem.Loglevel.Should().Be("info");
        config.MsgUIItem.AutoRefresh.Should().BeTrue();

        config.CoreBasicItem.LogEnabled = false;
        config.CoreBasicItem.Loglevel = "error";
        config.MsgUIItem.AutoRefresh = false;
        config.MsgUIItem.MainMsgFilter = "chosen-filter";
        var reloaded = JsonUtils.Deserialize<Config>(JsonUtils.Serialize(config))!;
        ConfigHandler.ApplyRuntimeLogDefaults(reloaded);
        reloaded.CoreBasicItem.LogEnabled.Should().BeFalse();
        reloaded.CoreBasicItem.Loglevel.Should().Be("error");
        reloaded.MsgUIItem.AutoRefresh.Should().BeFalse();
        reloaded.MsgUIItem.MainMsgFilter.Should().Be("chosen-filter");
    }

    [Fact]
    public void MissingDefaults_ShouldShowInfoAndPreserveDebugWhileRemovingLegacyFilterOnce()
    {
        var config = new Config();
        ConfigHandler.ApplyRuntimeLogDefaults(config);
        config.CoreBasicItem.Loglevel.Should().Be("info");
        new CoreBasicItem().LogEnabled.Should().BeTrue();
        config.RuntimeLogDefaultsVersion = 0;
        config.CoreBasicItem.Loglevel = "debug";
        config.MsgUIItem.MainMsgFilter = "example";
        ConfigHandler.ApplyRuntimeLogDefaults(config);
        config.CoreBasicItem.Loglevel.Should().Be("debug");
        config.MsgUIItem.MainMsgFilter.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ECoreType.sing_box, true)]
    [InlineData(ECoreType.sing_box, false)]
    [InlineData(ECoreType.Xray, true)]
    [InlineData(ECoreType.Xray, false)]
    public void FileSaving_ShouldNeverRedirectCoreOutputAwayFromLiveView(ECoreType coreType, bool saveFile)
    {
        var config = CoreConfigTestFactory.CreateConfig(coreType);
        config.CoreBasicItem.LogEnabled = saveFile;
        config.CoreBasicItem.Loglevel = "info";
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var context = CoreConfigTestFactory.CreateContext(config, CoreConfigTestFactory.CreateSocksNode(coreType), coreType);
        var result = coreType == ECoreType.sing_box
            ? new CoreConfigSingboxService(context).GenerateClientConfigContent()
            : new CoreConfigV2rayService(context).GenerateClientConfigContent();
        result.Success.Should().BeTrue(result.Msg);
        var log = JsonNode.Parse(result.Data!.ToString()!)!["log"]!;
        if (coreType == ECoreType.sing_box)
        {
            log["level"]!.GetValue<string>().Should().Be("info");
            log["output"].Should().BeNull();
        }
        else
        {
            log["loglevel"]!.GetValue<string>().Should().Be("info");
            log["access"].Should().BeNull();
            log["error"].Should().BeNull();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImmediateProcessExit_ShouldDeliverStdoutAndStderrToViewAndOptionalFile(bool saveFile)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Uses Windows' built-in PowerShell.");
        RxAppBuilder.CreateReactiveUIBuilder().WithCoreServices().BuildApp();
        var config = CoreConfigTestFactory.CreateConfig();
        config.MsgUIItem.AutoRefresh = false;
        CoreConfigTestFactory.BindAppManagerConfig(config);
        AppManager.Instance.ShowInTaskbar = false;
        var rendered = new List<string>();
        using var model = new MsgViewModel((_, text) =>
        {
            rendered.Add((string)text!);
            return Task.FromResult(true);
        });
        var marker = "core-log-" + Guid.NewGuid().ToString("N");
        var output = new ConcurrentQueue<string>();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousLogging = NLog.LogManager.Configuration;
        Logging.Setup();
        Logging.LoggingEnabled(false);
        try
        {
            using var service = new ProcessService(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"WindowsPowerShell\v1.0\powershell.exe"),
                $"-NoLogo -NoProfile -NonInteractive -Command \"[Console]::Out.WriteLine('{marker}-stdout'); [Console]::Error.WriteLine('{marker}-stderr')\"",
                AppContext.BaseDirectory, true, false, null, (_, text) =>
                {
                    NoticeManager.Instance.SendMessage(text);
                    output.Enqueue(text);
                    if (output.Count >= 2) received.TrySetResult();
                    return Task.CompletedTask;
                }, logWriter: saveFile ? Logging.SaveCoreLog : null);
            await service.StartAsync();
            await received.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await model.RefreshAsync();
            string.Concat(rendered).Should().Contain(marker + "-stdout").And.Contain(marker + "-stderr");
            Logging.Flush();
            var logFile = Utils.GetLogPath($"core_{DateTime.Now:yyyy-MM-dd}.txt");
            var disk = "";
            if (File.Exists(logFile))
            {
                using var logReader = new StreamReader(new FileStream(logFile, FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                disk = await logReader.ReadToEndAsync(TestContext.Current.CancellationToken);
            }
            if (saveFile) disk.Should().Contain(marker + "-stdout").And.Contain(marker + "-stderr");
            else disk.Should().NotContain(marker);
        }
        finally
        {
            Logging.LoggingEnabled(true);
            NLog.LogManager.Configuration = previousLogging;
        }
    }

    [Theory]
    [InlineData(ECoreType.sing_box, "SINGBOX_VALIDATION_EXE")]
    [InlineData(ECoreType.Xray, "XRAY_VALIDATION_EXE")]
    public async Task RealCore_ShouldEmitConnectionLogsWhileFileSavingIsEnabled(ECoreType coreType, string variable)
    {
        var executable = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(executable)) Assert.Skip($"Set {variable} to test the real core.");
        var config = CoreConfigTestFactory.CreateConfig(coreType);
        config.CoreBasicItem.LogEnabled = true;
        config.CoreBasicItem.Loglevel = "info";
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var context = CoreConfigTestFactory.CreateContext(config, CoreConfigTestFactory.CreateSocksNode(coreType), coreType);
        var generated = coreType == ECoreType.sing_box
            ? new CoreConfigSingboxService(context).GenerateClientConfigContent()
            : new CoreConfigV2rayService(context).GenerateClientConfigContent();
        generated.Success.Should().BeTrue(generated.Msg);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        var httpPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var proxyPort = Utils.GetFreePort();
        var coreJson = new JsonObject { ["log"] = JsonNode.Parse(generated.Data!.ToString()!)!["log"]!.DeepClone() };
        if (coreType == ECoreType.sing_box)
        {
            coreJson["inbounds"] = JsonSerializer.SerializeToNode(new[]
            {
                new { type = "mixed", tag = "log-test", listen = "127.0.0.1", listen_port = proxyPort }
            });
            coreJson["outbounds"] = JsonNode.Parse("""[{"type":"direct","tag":"direct"}]""");
        }
        else
        {
            coreJson["inbounds"] = JsonSerializer.SerializeToNode(new[]
            {
                new { protocol = "socks", tag = "log-test", listen = "127.0.0.1", port = proxyPort,
                    settings = new { auth = "noauth" } }
            });
            coreJson["outbounds"] = JsonNode.Parse("""[{"protocol":"freedom","tag":"direct"}]""");
        }
        var directory = Path.Combine(Path.GetTempPath(), "runtime-logs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "config.json");
            await File.WriteAllTextAsync(path, coreJson.ToJsonString(), cts.Token);
            var messages = new ConcurrentQueue<string>();
            using var process = new ProcessService(executable!, $"run -c \"{path}\"", directory,
                true, false, null, (_, text) =>
                {
                    messages.Enqueue(text);
                    return Task.CompletedTask;
                });
            await process.StartAsync();
            while (true)
            {
                using var probe = new TcpClient();
                try
                {
                    await probe.ConnectAsync(IPAddress.Loopback, proxyPort, cts.Token);
                    break;
                }
                catch (SocketException) { await Task.Delay(50, cts.Token); }
            }
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync(cts.Token);
                using var reader = new StreamReader(connection.GetStream(), leaveOpen: true);
                while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
                await connection.GetStream().WriteAsync(
                    Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"), cts.Token);
            }, cts.Token);
            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = true,
                Proxy = new WebProxy($"socks5://127.0.0.1:{proxyPort}")
            });
            using var response = await client.GetAsync($"http://127.0.0.1:{httpPort}/", cts.Token);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
            await server;
            while (!messages.Any(line => line.Contains($"127.0.0.1:{httpPort}")))
                await Task.Delay(50, cts.Token);
            string.Concat(messages).Should().Contain($"127.0.0.1:{httpPort}");
        }
        finally
        {
            listener.Stop();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task FileWriteFailure_ShouldNotSuppressLiveMessages()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Uses Windows' built-in PowerShell.");
        var message = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var process = new ProcessService(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoLogo -NoProfile -NonInteractive -Command \"[Console]::Out.WriteLine('file-failure-live-message')\"",
            AppContext.BaseDirectory, true, false, null, (_, text) =>
            {
                message.TrySetResult(text);
                return Task.CompletedTask;
            }, logWriter: _ => throw new IOException("simulated disk failure"));
        await process.StartAsync();
        (await message.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken))
            .Should().Contain("file-failure-live-message");
    }

    public void Dispose()
    {
        CoreConfigTestFactory.BindAppManagerConfig(_original);
        AppManager.Instance.ShowInTaskbar = _originalVisibility;
    }
}
