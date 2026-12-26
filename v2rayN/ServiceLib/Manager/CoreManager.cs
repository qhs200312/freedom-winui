namespace ServiceLib.Manager;

/// <summary>
/// Core process processing class
/// </summary>
public class CoreManager
{
    private static readonly Lazy<CoreManager> _instance = new(() => new());
    public static CoreManager Instance => _instance.Value;
    private Config _config;

    [SupportedOSPlatform("windows")]
    private WindowsJobService? _processJob;

    private ProcessService? _processService;
    private ProcessService? _processPreService;
    private CancellationTokenSource? _coreUpdateRouteLifetime;
    private CoreUpdateRoute? _coreUpdateRoute;
    private CancellationTokenSource? _outboundIpRouteLifetime;
    private OutboundIpRoute? _outboundIpRoute;
    private sealed record OutboundIpRoute(string ProfileId, int Port, CancellationToken Stopping);
    private readonly NowhereBridgeService _nowhereBridges = new();
    private readonly XrayRoutingBridgeService _xrayRoutingBridges = new();
    private bool _linuxSudo = false;
    private Func<bool, string, Task>? _updateFunc;
    private const string _tag = "CoreHandler";
    private readonly ServiceLib.Services.Privacy.UdpInterceptionService _udpInterception = new();
    public string UdpInterceptionStatus => _udpInterception.Status;

    public long MainWorkingSet64 => _processService?.WorkingSet64 ?? 0;

    public long AuxiliaryWorkingSet64 => (_processPreService?.WorkingSet64 ?? 0)
        + _nowhereBridges.WorkingSet64 + _xrayRoutingBridges.WorkingSet64;

    public long WorkingSet64 => MainWorkingSet64 + AuxiliaryWorkingSet64;

    public async Task Init(Config config, Func<bool, string, Task> updateFunc)
    {
        _config = config;
        _updateFunc = updateFunc;

        //Copy the bin folder to the storage location (for init)
        if (Environment.GetEnvironmentVariable(Global.LocalAppData) == "1")
        {
            var fromPath = Utils.GetBaseDirectory("bin");
            var toPath = Utils.GetBinPath("");
            if (fromPath != toPath)
            {
                FileUtils.CopyDirectory(fromPath, toPath, true, false);
            }
        }

        if (Utils.IsNonWindows())
        {
            var coreInfo = CoreInfoManager.Instance.GetCoreInfo();
            foreach (var it in coreInfo)
            {
                if (it.CoreType == ECoreType.v2rayN)
                {
                    if (Utils.UpgradeAppExists(out var upgradeFileName))
                    {
                        await Utils.SetLinuxChmod(upgradeFileName);
                    }
                    continue;
                }

                foreach (var name in it.CoreExes)
                {
                    var exe = Utils.GetBinPath(Utils.GetExeName(name), it.CoreType.ToString());
                    if (File.Exists(exe))
                    {
                        await Utils.SetLinuxChmod(exe);
                    }
                }
            }
        }
    }

    /// <param name="mainContext">Resolved main context (with pre-socks ports already merged if applicable).</param>
    /// <param name="preContext">Optional pre-socks context passed to <see cref="CoreStartPreService"/>.</param>
    public async Task LoadCore(CoreConfigContext? mainContext, CoreConfigContext? preContext)
    {
        try
        {
            await LoadCoreInternal(mainContext, preContext);
        }
        catch (Exception ex) when (mainContext?.NowhereBridges.Count > 0 || preContext?.NowhereBridges.Count > 0
            || mainContext?.XrayRoutingBridges.Count > 0 || preContext?.XrayRoutingBridges.Count > 0)
        {
            await CoreStop(preserveLocationProtection: true);
            await UpdateFunc(true, "本地分流桥接启动失败: " + ex.Message);
        }
        finally
        {
        }
    }

    private async Task LoadCoreInternal(CoreConfigContext? mainContext, CoreConfigContext? preContext)
    {
        if (mainContext == null)
        {
            await UpdateFunc(false, ResUI.CheckServerSettings);
            return;
        }

        var node = mainContext.Node;
        var displayNode = mainContext.NowhereBridges.GetValueOrDefault(node.IndexId)?.Node ?? node;
        var fileName = Utils.GetBinConfigPath(Global.CoreConfigFileName);
        if (mainContext.AppConfig.GuiItem.ProxyStunTraffic
            && mainContext.RunCoreType == ECoreType.Xray
            && node.ConfigType != EConfigType.Custom
            && mainContext.FullConfigTemplate is not { Enabled: true })
        {
            var stun = await ServiceLib.Services.CoreConfig.WebRtcRoutingPolicy.ResolveAddressesAsync();
            mainContext = mainContext with { StunServerAddresses = stun.Addresses };
            if (stun.FailedDomains.Count > 0)
            {
                await UpdateFunc(stun.Addresses.Count == 0,
                    $"STUN 服务器地址未能全部解析：{string.Join(", ", stun.FailedDomains)}。Xray 仅能代理成功解析的端点或匹配到的域名。");
            }
        }
        await CoreStop(preserveLocationProtection: true);

        if (!AppManager.Instance.EnsureLocalPortsAvailable(
            ServiceLib.Services.Privacy.UdpInterceptionConfig.ShouldCreateInbound(mainContext) && preContext is null))
        {
            await UpdateFunc(true, "无法找到可用的本地代理端口，请修改本地监听端口后重试。");
            return;
        }

        if (CoreUpdateRoute.Supports(mainContext.RunCoreType)
            && node.ConfigType != EConfigType.Custom && mainContext.FullConfigTemplate is not { Enabled: true })
        {
            var port = AppManager.Instance.GetLocalPort(EInboundProtocol.outboundIp);
            if (port is > 0 and < Global.MaxPort && Utils.IsTcpPortAvailable(port, IPAddress.Loopback))
                mainContext = mainContext with { OutboundIpPort = port };
        }

        // The legacy TUN protection context points at the local SOCKS port.
        // Keep it aligned when the configured port was changed automatically.
        if (preContext?.Node is { ConfigType: EConfigType.SOCKS, Address: var address }
            && address == Global.Loopback)
        {
            preContext.Node.Port = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        }

        var result = await CoreConfigHandler.GenerateClientConfig(mainContext, fileName);
        if (result.Success != true)
        {
            await UpdateFunc(true, result.Msg);
            return;
        }

        await UpdateFunc(false, $"{displayNode.GetSummary()}");
        await UpdateFunc(false, $"{Utils.GetRuntimeInfo()}");
        await UpdateFunc(false, string.Format(ResUI.StartService, DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));

        if (Utils.IsWindows() && _config.TunModeItem.EnableTun)
        {
            await WindowsUtils.RemoveTunDevice();
        }

        var bridges = mainContext.NowhereBridges.Values.Concat(preContext?.NowhereBridges.Values.AsEnumerable() ?? [])
            .Distinct().ToArray();
        if (bridges.Length > 0)
        {
            var executable = CoreInfoManager.Instance.GetCoreExecFile(
                CoreInfoManager.Instance.GetCoreInfo(ECoreType.nowhere), out var error);
            if (executable.IsNullOrEmpty()) throw new FileNotFoundException(error);
            await _nowhereBridges.StartAsync(bridges, executable, _updateFunc, AddProcessJob);
        }
        var xrayContexts = new[] { mainContext, preContext }.OfType<CoreConfigContext>()
            .Where(context => context.XrayRoutingBridges.Count > 0).ToArray();
        if (xrayContexts.Length > 0)
        {
            var executable = CoreInfoManager.Instance.GetCoreExecFile(
                CoreInfoManager.Instance.GetCoreInfo(ECoreType.Xray), out var error);
            if (executable.IsNullOrEmpty()) throw new FileNotFoundException(error);
            await _xrayRoutingBridges.StartAsync(xrayContexts, executable, _updateFunc, AddProcessJob);
            await UpdateFunc(false, $"网站分流已启动 Xray 辅助内核，出口数: {xrayContexts.Sum(context => context.XrayRoutingBridges.Count)}");
        }
        await CoreStart(mainContext);
        if ((bridges.Length > 0 || xrayContexts.Length > 0) && _processService is null)
            throw new IOException("The main core failed to start after its routing helpers.");
        await WaitForProxyPort(preContext);
        await CoreStartPreService(preContext);
        if (xrayContexts.Length > 0 && preContext != null && _processPreService is null)
            throw new IOException("The pre-socks core failed to start after its routing helpers.");

        var monitoredCore = _processService;
        bool CoreAlive()
        {
            try { return monitoredCore is not null && ReferenceEquals(_processService, monitoredCore) && !monitoredCore.HasExited; }
            catch (InvalidOperationException) { return false; }
        }
        if (mainContext.OutboundIpPort is int outboundIpPort && CoreAlive()
            && (preContext is null || IsAlive(_processPreService)))
        {
            var lifetime = new CancellationTokenSource();
            _outboundIpRouteLifetime = lifetime;
            Volatile.Write(ref _outboundIpRoute, new(displayNode.IndexId, outboundIpPort, lifetime.Token));
        }
        AppManager.Instance.RunningCoreType = preContext?.RunCoreType ?? mainContext.RunCoreType;
        await _udpInterception.StartAsync(_config, AppManager.Instance.GetLocalPort(EInboundProtocol.udpInterception),
            ServiceLib.Services.Privacy.UdpInterceptionConfig.ShouldCreateInbound(mainContext) && preContext is null,
            CoreAlive, UpdateFunc);
        if (_config.GuiItem.ProxyStunTraffic && !_config.TunModeItem.EnableTun && !_config.GuiItem.EnableUdpInterception)
        {
            await UpdateFunc(false, "STUN 分流已配置；浏览器 UDP 需要 TUN 或额外的 UDP 接管组件。");
        }
        if (_config.GuiItem.ProxyStunTraffic
            && (node.ConfigType == EConfigType.Custom || mainContext.FullConfigTemplate is { Enabled: true }))
        {
            await UpdateFunc(true, "自定义配置/完整模板可能覆盖 STUN 分流，请检查最终路由规则。");
        }

        if (_processService != null)
        {
            await UpdateFunc(true, $"{displayNode.GetSummary()}");
            if (CoreAlive() && (preContext is null || IsAlive(_processPreService))
                && CoreUpdateRoute.Supports(AppManager.Instance.RunningCoreType))
            {
                var proxy = ConnectionHandler.GetLocalWebProxy();
                var lifetime = new CancellationTokenSource();
                _coreUpdateRouteLifetime = lifetime;
                Volatile.Write(ref _coreUpdateRoute, new(proxy, proxy.Address!.Port, lifetime.Token));
                AppEvents.CoreUpdateRouteStarted.Publish();
            }
        }
    }

    public CoreUpdateRoute? GetCoreUpdateRoute()
    {
        var route = Volatile.Read(ref _coreUpdateRoute);
        return route is not null && !route.Stopping.IsCancellationRequested && IsAlive(_processService)
            ? route : null;
    }

    public (int Port, CancellationToken Stopping)? GetOutboundIpRoute(string profileId)
    {
        var route = Volatile.Read(ref _outboundIpRoute);
        return route is not null && route.ProfileId == profileId
            && !route.Stopping.IsCancellationRequested && IsAlive(_processService)
            ? (route.Port, route.Stopping) : null;
    }

    private static bool IsAlive(ProcessService? process)
    {
        try
        {
            return process is { HasExited: false };
        }
        catch (InvalidOperationException) { return false; }
    }

    private static readonly SemaphoreSlim _speedtestStartup = new(1);

    public Task<ProcessService?> LoadCoreConfigSpeedtest(List<ServerTestItem> selecteds, CancellationToken cancellationToken = default) =>
        StartTestCoreAsync(() => LoadSpeedtestBatch(selecteds),
            () => selecteds.Where(item => item.AllowTest).Select(item => item.Port).ToArray(), cancellationToken);

    public Task<ProcessService?> LoadCoreConfigSpeedtest(ServerTestItem item, CancellationToken cancellationToken = default) =>
        StartTestCoreAsync(() => LoadSpeedtestNode(item), () => [item.Port], cancellationToken);

    private static async Task<ProcessService?> StartTestCoreAsync(Func<Task<ProcessService?>> start,
        Func<int[]> getPorts, CancellationToken cancellationToken)
    {
        // Hold allocation until listeners are bound. Concurrent temporary cores must not choose the same free port.
        await _speedtestStartup.WaitAsync(cancellationToken);
        ProcessService? process = null;
        var ready = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            process = await start();
            if (process == null) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var ports = getPorts();
            if (ports.Length == 0) return null;
            while (!process.HasExited)
            {
                var allReady = true;
                foreach (var port in ports)
                {
                    using var connection = new TcpClient();
                    try { await connection.ConnectAsync(IPAddress.Loopback, port, deadline.Token); }
                    catch (SocketException) { allReady = false; break; }
                }
                if (allReady)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ready = true;
                    return process;
                }
                await Task.Delay(50, deadline.Token);
            }
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        finally
        {
            try
            {
                if (!ready && process != null)
                {
                    try { await process.StopAsync(); }
                    finally { process.Dispose(); }
                }
            }
            finally { _speedtestStartup.Release(); }
        }
    }

    private async Task<ProcessService?> LoadSpeedtestBatch(List<ServerTestItem> selecteds)
    {
        var coreType = selecteds.FirstOrDefault()?.CoreType == ECoreType.sing_box ? ECoreType.sing_box : ECoreType.Xray;
        var fileName = string.Format(Global.CoreSpeedtestConfigFileName, Utils.GetGuid(false));
        var configPath = Utils.GetBinConfigPath(fileName);
        var result = await CoreConfigHandler.GenerateClientSpeedtestConfig(_config, configPath, selecteds, coreType);
        await UpdateFunc(false, result.Msg);
        if (result.Success != true)
        {
            return null;
        }

        await UpdateFunc(false, string.Format(ResUI.StartService, DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));
        await UpdateFunc(false, configPath);

        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(coreType);
        var process = await RunProcess(coreInfo, fileName, true, false);
        if (process != null) process.TemporaryConfigPath = configPath;
        else File.Delete(configPath);
        return process;
    }

    private async Task<ProcessService?> LoadSpeedtestNode(ServerTestItem testItem)
    {
        var node = await AppManager.Instance.GetProfileItem(testItem.IndexId);
        if (node is null)
        {
            return null;
        }

        var fileName = string.Format(Global.CoreSpeedtestConfigFileName, Utils.GetGuid(false));
        var configPath = Utils.GetBinConfigPath(fileName);
        var (context, _) = await CoreConfigContextBuilder.Build(_config, node, includeRoutingNodes: false);
        var result = await CoreConfigHandler.GenerateClientSpeedtestConfig(_config, context, testItem, configPath);
        if (result.Success != true)
        {
            return null;
        }

        var coreType = context.RunCoreType;
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(coreType);
        var process = await RunProcess(coreInfo, fileName, true, false);
        if (process != null) process.TemporaryConfigPath = configPath;
        else File.Delete(configPath);
        return process;
    }

    public Task CoreStop() => CoreStop(preserveLocationProtection: false);

    private async Task CoreStop(bool preserveLocationProtection)
    {
        Volatile.Write(ref _outboundIpRoute, null);
        Volatile.Write(ref _coreUpdateRoute, null);
        using var outboundIpLifetime = Interlocked.Exchange(ref _outboundIpRouteLifetime, null);
        outboundIpLifetime?.Cancel();
        using var routeLifetime = Interlocked.Exchange(ref _coreUpdateRouteLifetime, null);
        routeLifetime?.Cancel();
        try
        {
            await _udpInterception.StopAsync(preserveProtection: preserveLocationProtection);
            if (_linuxSudo)
            {
                await CoreAdminManager.Instance.KillProcessAsLinuxSudo();
                _linuxSudo = false;
            }

            if (_processService != null)
            {
                await _processService.StopAsync();
                _processService.Dispose();
                _processService = null;
            }

            if (_processPreService != null)
            {
                await _processPreService.StopAsync();
                _processPreService.Dispose();
                _processPreService = null;
            }

            AppManager.Instance.RunningCoreType = (ECoreType)0;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
        finally
        {
            try { await _nowhereBridges.StopAsync(); }
            finally { await _xrayRoutingBridges.StopAsync(); }
            if (!preserveLocationProtection)
            {
            }
        }
    }

    #region Private

    private async Task CoreStart(CoreConfigContext context)
    {
        var node = context.Node;
        var coreType = AppManager.Instance.GetCoreType(node, node.ConfigType);
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(coreType);

        var displayLog = node.ConfigType != EConfigType.Custom || node.DisplayLog;
        var proc = await RunProcess(coreInfo, Global.CoreConfigFileName, displayLog, true);
        if (proc is null)
        {
            return;
        }
        _processService = proc;
    }

    private async Task CoreStartPreService(CoreConfigContext? preContext)
    {
        if (_processService is { HasExited: false } && preContext != null)
        {
            var preCoreType = preContext?.Node?.CoreType ?? ECoreType.sing_box;
            var fileName = Utils.GetBinConfigPath(Global.CorePreConfigFileName);
            var result = await CoreConfigHandler.GenerateClientConfig(preContext, fileName);
            if (result.Success)
            {
                var coreInfo = CoreInfoManager.Instance.GetCoreInfo(preCoreType);
                var proc = await RunProcess(coreInfo, Global.CorePreConfigFileName, true, true);
                if (proc is null)
                {
                    return;
                }
                _processPreService = proc;
            }
        }
    }

    private async Task UpdateFunc(bool notify, string msg)
    {
        await _updateFunc?.Invoke(notify, msg);
    }

    private static async Task WaitForProxyPort(CoreConfigContext? preContext, int timeoutMs = 5000)
    {
        if (preContext is null)
        {
            return;
        }
        if (!preContext.AppConfig.TunModeItem.EnableTun)
        {
            return;
        }

        using var rootCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        var rootToken = rootCts.Token;

        var port = preContext.Node.Port;
        // SOCKS5 client greeting: VER=5, NMETHODS=1, METHOD=0x00 (no auth)
        ReadOnlyMemory<byte> greeting = new byte[] { 0x05, 0x01, 0x00 };
        var buf = new byte[2];

        while (!rootToken.IsCancellationRequested)
        {
            using var tcp = new TcpClient();
            using var attemptCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(rootToken, attemptCts.Token);
            var linkedToken = linkedCts.Token;
            try
            {
                await tcp.ConnectAsync(Global.Loopback, port, linkedToken);
                var stream = tcp.GetStream();

                await stream.WriteAsync(greeting, linkedToken);

                var read = await stream.ReadAsync(buf.AsMemory(0, 2), linkedToken);

                // Server selection: VER=5, METHOD=0x00 — proxy is fully ready
                if (read == 2 && buf[0] == 0x05)
                {
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                if (!rootToken.IsCancellationRequested)
                {
                    continue;
                }
                Logging.SaveLog($"WaitForProxyPort Timeout waiting for proxy port {port} to be ready.");
                return;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                // Connection refused, proxy not ready yet, wait 50ms before retrying
                try
                {
                    await Task.Delay(50, rootToken);
                }
                catch (OperationCanceledException)
                {
                    Logging.SaveLog($"WaitForProxyPort Timeout waiting for proxy port {port} to be ready.");
                    return;
                }
            }
            catch
            {
                // Ignore other exceptions and continue
            }
        }
    }

    #endregion Private

    #region Process

    private async Task<ProcessService?> RunProcess(CoreInfo? coreInfo, string configPath, bool displayLog, bool mayNeedSudo)
    {
        var fileName = CoreInfoManager.Instance.GetCoreExecFile(coreInfo, out var msg);
        if (fileName.IsNullOrEmpty())
        {
            await UpdateFunc(false, msg);
            return null;
        }

        try
        {
            if (mayNeedSudo
                && _config.TunModeItem.EnableTun
                && (coreInfo.CoreType is ECoreType.sing_box or ECoreType.mihomo or ECoreType.Xray)
                && Utils.IsNonWindows())
            {
                _linuxSudo = true;
                await CoreAdminManager.Instance.Init(_config, _updateFunc);
                return await CoreAdminManager.Instance.RunProcessAsLinuxSudo(fileName, coreInfo, configPath);
            }

            return await RunProcessNormal(fileName, coreInfo, configPath, displayLog);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(mayNeedSudo, ex.Message);
            return null;
        }
    }

    private async Task<ProcessService?> RunProcessNormal(string fileName, CoreInfo? coreInfo, string configPath, bool displayLog)
    {
        var environmentVars = new Dictionary<string, string>();
        foreach (var kv in coreInfo.Environment)
        {
            environmentVars[kv.Key] = string.Format(kv.Value, coreInfo.AbsolutePath ? Utils.GetBinConfigPath(configPath).AppendQuotes() : configPath);
        }
        var optimizeForThroughput = Utils.IsWindows() && coreInfo.CoreType is (ECoreType.Xray or ECoreType.sing_box);
        if (optimizeForThroughput)
        {
            environmentVars["GOMAXPROCS"] = Environment.ProcessorCount.ToString();
        }
        if (coreInfo.CoreType == ECoreType.sing_box)
        {
            environmentVars["ENABLE_DEPRECATED_LEGACY_DNS_SERVERS"] = "true";
        }

        var procService = new ProcessService(
            fileName: fileName,
            arguments: string.Format(coreInfo.Arguments, coreInfo.AbsolutePath ? Utils.GetBinConfigPath(configPath).AppendQuotes() : configPath),
            workingDirectory: Utils.GetBinConfigPath(),
            displayLog: displayLog,
            redirectInput: false,
            environmentVars: environmentVars,
            updateFunc: _updateFunc,
            optimizeForThroughput: optimizeForThroughput,
            logWriter: _config.CoreBasicItem.LogEnabled
                && (configPath == Global.CoreConfigFileName || configPath == Global.CorePreConfigFileName)
                    ? Logging.SaveCoreLog : null
        );

        try
        {
            await procService.StartAsync();
            await Task.Delay(100);
            if (procService.HasExited)
                throw new Exception(ResUI.FailedToRunCore);
            AddProcessJob(procService.Handle);

            return procService;
        }
        catch
        {
            procService.Dispose();
            throw;
        }
    }

    private void AddProcessJob(nint processHandle)
    {
        if (Utils.IsWindows())
        {
            _processJob ??= new();
            try
            {
                _processJob?.AddProcess(processHandle);
            }
            catch { }
        }
    }

    #endregion Process
}
