using Microsoft.Win32;
using System.Xml.Linq;

namespace ServiceLib.Services.Privacy;

public sealed class UdpInterceptionService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ProcessService? _process;
    private WindowsJobService? _job;
    private FileStream? _directoryLock;
    private CancellationTokenSource? _monitorCancellation;
    private readonly UdpFallbackProtection _fallback;
    private Config? _activeConfig;
    private string _status = "关闭";
    public string Status => Volatile.Read(ref _status)
        + (_fallback.Enabled ? $"；{_fallback.Description}" : "");

    public UdpInterceptionService(UdpFallbackProtection? fallback = null)
    {
        _fallback = fallback ?? new();
    }

    public async Task StartAsync(Config config, int socksPort, bool supportedConfiguration,
        Func<bool> coreAlive, Func<bool, string, Task> report)
    {
        await _gate.WaitAsync();
        try
        {
            _activeConfig = config;
            ApplyFallback(config);
            await StopUnderLock();
            _status = "关闭";
            if (!config.GuiItem.EnableUdpInterception)
            {
                if (_fallback.Enabled)
                {
                    _status = "仅阻断模式";
                    StartMonitor(null, config, coreAlive, report);
                    await ReportFallbackAsync(report);
                }
                return;
            }
            if (config.TunModeItem.EnableTun)
            {
                _status = "已暂停（TUN 接管）";
                return;
            }
            if (!coreAlive())
            {
                _status = "等待内核";
                if (_fallback.Enabled) StartMonitor(null, config, coreAlive, report);
                return;
            }
            if (!supportedConfiguration)
            {
                throw new InvalidOperationException("原型仅支持默认 Xray / sing-box 配置，不支持自定义完整模板");
            }

            var directory = Utils.GetBinPath(UdpInterceptionConfig.ComponentDirectory);
            var executable = Path.Combine(directory, "ProxiFyre.exe");
            var marker = Path.Combine(directory, UdpInterceptionConfig.OwnershipMarker);
            var available = File.Exists(executable) && File.Exists(marker)
                && (await File.ReadAllTextAsync(marker)).Trim() == UdpInterceptionConfig.ComponentVersion;
            var driverInstalled = false;
            if (Utils.IsWindows())
            {
                using var driver = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ndisrd");
                driverInstalled = driver is not null && Convert.ToInt32(driver.GetValue("Start", 4)) != 4;
            }
            var error = UdpInterceptionConfig.GetPrerequisiteError(Utils.IsWindows(), Utils.IsAdministrator(),
                available, driverInstalled);
            if (error is not null) throw new InvalidOperationException(error);
            if (!Utils.IsWindows()) return;

            foreach (var existing in Process.GetProcessesByName("ProxiFyre"))
            {
                using (existing)
                {
                    if (!existing.HasExited)
                        throw new InvalidOperationException("已有其他 ProxiFyre 实例运行，请先停止，避免重复接管");
                }
            }

            var applications = UdpInterceptionConfig.ParseApplications(config.GuiItem.UdpInterceptionApplications);
            var json = UdpInterceptionConfig.Build(config.GuiItem.UdpInterceptionApplications, socksPort);
            _directoryLock = new FileStream(Path.Combine(directory, ".freedom-udp.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            _status = "检查本地 UDP 入口";
            if (!await ProbeLocalUdpAsync(socksPort))
                throw new InvalidOperationException("本地 SOCKS5 UDP ASSOCIATE 检查失败");
            _status = "检查 STUN 代理链路";
            if (!await ProbeExternalStunAsync(socksPort))
                throw new InvalidOperationException("当前分流出口未收到有效 STUN UDP 回复，请切换支持 UDP 的节点或检查服务端 UDP 转发");

            await WriteAtomically(Path.Combine(directory, "app-config.json"), json);
            var logDirectory = Path.Combine(directory, "logs");
            Directory.CreateDirectory(logDirectory);
            await WriteAtomically(Path.Combine(directory, "NLog.config"), CreateLoggingConfiguration(logDirectory));
            var readiness = new UdpInterceptionReadiness(applications, socksPort,
                Path.Combine(logDirectory, "freedom-udp.log"));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _status = "启动中";
            var process = new ProcessService(executable, "run", directory, true, false, null,
                (_, message) =>
                {
                    // The pinned engine reports readiness only after the driver starts.
                    // Require every application association too: a live process alone
                    // does not mean any traffic is actually intercepted.
                    if (readiness.Observe(message)) ready.TrySetResult();
                    Logging.SaveLog($"UDP interception: {message.Trim()}");
                    return Task.CompletedTask;
                });
            _process = process;
            _job = new WindowsJobService();
            await process.StartAsync();
            Logging.SaveLog($"UDP interception: started owned ProxiFyre process {process.Id}; waiting for {_status} at 127.0.0.1:{socksPort}.");
            if (!_job.AddProcess(process.Handle))
                throw new InvalidOperationException("无法设置 UDP 转发进程的退出清理");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            try
            {
                while (!ready.Task.IsCompleted)
                {
                    if (process.HasExited) throw new InvalidOperationException("转发进程启动失败，请查看 bin/proxifyre/logs");
                    if (await readiness.ObserveFileAsync(timeout.Token)) ready.TrySetResult();
                    if (!ready.Task.IsCompleted) await Task.Delay(100, timeout.Token);
                }
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("等待 UDP 转发就绪超时；" + readiness.PendingDescription
                    + "。诊断日志：bin/proxifyre/logs（freedom-udp.log、freedom-udp-internal.log）");
            }
            if (process.HasExited) throw new InvalidOperationException("转发进程已退出");
            _fallback.Dispose();
            _status = "运行中（实验性）";
            StartMonitor(process, config, coreAlive, report);
            await report(false, "普通模式 UDP 接管已启动；已配置应用的接管流量通过专用入口优先走代理，不再套用普通直连分流。组件退出及 IPv6 分片仍可能绕过，此功能不是完整防泄漏边界。");
        }
        catch (Exception ex)
        {
            ApplyFallback(config);
            await StopUnderLock();
            var reason = ex is OperationCanceledException
                ? "等待驱动和应用关联就绪超时，请查看转发日志"
                : ex.Message;
            _status = $"未接管：{reason}";
            Logging.SaveLog("UDP interception startup failed.", ex);
            if (_fallback.Enabled)
            {
                StartMonitor(null, config, coreAlive, report);
                await ReportFallbackAsync(report);
            }
            else await report(true, $"{_status}。普通代理仍可使用，但 UDP 可能直连。");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(bool preserveProtection = false)
    {
        await _gate.WaitAsync();
        try
        {
            if (preserveProtection && _activeConfig is { } config) ApplyFallback(config);
            await StopUnderLock();
            if (!preserveProtection) _fallback.Dispose();
            _status = "未启动";
            if (preserveProtection && _fallback.Enabled && _activeConfig is { } active)
                StartMonitor(null, active, () => false, (_, _) => Task.CompletedTask);
        }
        finally { _gate.Release(); }
    }

    private void ApplyFallback(Config config)
    {
        if (config.GuiItem.BlockUdpWhenInterceptionFails && !config.TunModeItem.EnableTun)
            _fallback.Enable(config.GuiItem.UdpInterceptionApplications);
        else _fallback.Dispose();
    }

    private Task ReportFallbackAsync(Func<bool, string, Task> report) =>
        report(true, $"{Status}。TCP 代理可继续使用；阻断不会恢复节点 UDP 能力。"
            + (_fallback.Error is not null || _fallback.ProtectedPathCount == 0
                ? "尚未完成 UDP 阻断，请以管理员身份运行并先启动目标应用。" : ""));

    private void StartMonitor(ProcessService? process, Config config, Func<bool> coreAlive,
        Func<bool, string, Task> report)
    {
        _monitorCancellation = new CancellationTokenSource();
        _ = MonitorAsync(process, config, coreAlive, report, _monitorCancellation.Token);
    }

    private async Task MonitorAsync(ProcessService? process, Config config, Func<bool> coreAlive,
        Func<bool, string, Task> report, CancellationToken token)
    {
        var nextResolution = 0L;
        try
        {
            while (true)
            {
                await Task.Delay(500, token);
                await _gate.WaitAsync(token);
                try
                {
                    if (!ReferenceEquals(_process, process)) return;
                    if (process is null)
                    {
                        if (Stopwatch.GetTimestamp() < nextResolution) continue;
                        nextResolution = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
                        var previous = _fallback.Description;
                        ApplyFallback(config);
                        if (!_fallback.Enabled) return;
                        if (previous != _fallback.Description) await ReportFallbackAsync(report);
                        continue;
                    }
                    if (!process.HasExited && coreAlive()) continue;
                    ApplyFallback(config);
                    await StopUnderLock();
                    _status = "未接管：内核或转发进程退出";
                    if (_fallback.Enabled)
                    {
                        StartMonitor(null, config, coreAlive, report);
                        await ReportFallbackAsync(report);
                    }
                    else await report(true, "UDP 接管已停止，目标应用可能恢复直连。");
                    return;
                }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Logging.SaveLog("UDP protection monitor", ex); }
    }

    private async Task StopUnderLock()
    {
        _monitorCancellation?.Cancel();
        _monitorCancellation?.Dispose();
        _monitorCancellation = null;
        if (_process is not null)
        {
            try { await _process.StopAsync(); }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }
        if (Utils.IsWindows()) _job?.Dispose();
        _job = null;
        _directoryLock?.Dispose();
        _directoryLock = null;
    }

    public static async Task<bool> ProbeLocalUdpAsync(int port)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var channel = new UdpTest.Socks5UdpChannel(Global.Loopback, port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                if (await channel.EstablishUdpAssociationAsync(timeout.Token)) return true;
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            await Task.Delay(150);
        }
        return false;
    }

    public static async Task<bool> ProbeExternalStunAsync(int port,
        Func<string, int, TimeSpan, Task<TimeSpan>>? probe = null)
    {
        probe ??= (target, socksPort, timeout) =>
            UdpTest.UdpTestService.Create("stun").SendUdpRequestAsync(target, socksPort, timeout);
        foreach (var target in new[] { "stun.l.google.com:19302", "stun.cloudflare.com:3478" })
        {
            try
            {
                var elapsed = await probe(target, port, TimeSpan.FromSeconds(4));
                if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromSeconds(4)) return true;
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"UDP interception STUN probe failed for {target}: {ex.Message}");
            }
        }
        return false;
    }

    private static async Task WriteAtomically(string path, string content)
    {
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, content);
        File.Move(temporary, path, true);
    }

    private static string CreateLoggingConfiguration(string logDirectory)
    {
        XNamespace ns = "http://www.nlog-project.org/schemas/NLog.xsd";
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        return new XDocument(new XElement(ns + "nlog", new XAttribute(XNamespace.Xmlns + "xsi", xsi),
            new XAttribute("internalLogLevel", "Warn"),
            new XAttribute("internalLogFile", Path.Combine(logDirectory, "freedom-udp-internal.log")),
            new XElement(ns + "targets",
                new XElement(ns + "target", new XAttribute("name", "console"),
                    new XAttribute(xsi + "type", "Console"), new XAttribute("layout", "${message}")),
                new XElement(ns + "target", new XAttribute("name", "file"),
                    new XAttribute(xsi + "type", "File"),
                    new XAttribute("fileName", "${basedir}/logs/freedom-udp.log"),
                    new XAttribute("archiveAboveSize", "2097152"), new XAttribute("maxArchiveFiles", "2"))),
            new XElement(ns + "rules", new XElement(ns + "logger",
                new XAttribute("name", "*"), new XAttribute("minlevel", "Info"),
                new XAttribute("writeTo", "console,file"))))).ToString();
    }
}
