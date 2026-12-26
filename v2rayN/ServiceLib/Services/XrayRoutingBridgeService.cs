namespace ServiceLib.Services;

/// <summary>Owns the Xray helpers and their temporary configuration for the active routing contexts.</summary>
public sealed class XrayRoutingBridgeService
{
    private readonly List<(ProcessService Process, string Directory)> _helpers = [];
    private readonly object _processLock = new();

    public long WorkingSet64
    {
        get { lock (_processLock) return _helpers.Sum(helper => helper.Process.WorkingSet64); }
    }

    public async Task StartAsync(IEnumerable<CoreConfigContext> contexts, string executable,
        Func<bool, string, Task>? update, Action<nint>? attachProcess = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            foreach (var context in contexts.Where(item => item.XrayRoutingBridges.Count > 0).Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = Path.Combine(Path.GetTempPath(), $"freedom-xray-routing-{Guid.NewGuid():N}");
                Directory.CreateDirectory(directory);
                if (!Utils.IsWindows())
                    File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                ProcessService? process = null;
                try
                {
                    var path = Path.Combine(directory, "routing.json");
                    var content = new CoreConfigV2rayService(context).GenerateRoutingBridgeConfig(context.XrayRoutingBridges.Values);
                    await File.WriteAllTextAsync(path, content, cancellationToken);
                    process = new ProcessService(executable, $"run -c {path.AppendQuotes()}",
                        Path.GetDirectoryName(executable)!, true, false, null, update);
                    await process.StartAsync();
                    lock (_processLock) _helpers.Add((process, directory));
                }
                catch
                {
                    if (process != null)
                    {
                        try { await process.StopAsync(); } catch { }
                        process.Dispose();
                    }
                    Directory.Delete(directory, true);
                    throw;
                }
                attachProcess?.Invoke(process.Handle);
                foreach (var bridge in context.XrayRoutingBridges.Values)
                    await NowhereBridgeService.WaitReadyAsync(process, bridge.SocksNode, cancellationToken, "Xray routing");
            }
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    public async Task StopAsync()
    {
        (ProcessService Process, string Directory)[] helpers;
        lock (_processLock)
        {
            helpers = _helpers.ToArray();
            _helpers.Clear();
        }
        foreach (var helper in helpers)
        {
            try { await helper.Process.StopAsync(); }
            catch (Exception ex) { Logging.SaveLog("Xray routing shutdown", ex); }
            finally
            {
                helper.Process.Dispose();
                try { Directory.Delete(helper.Directory, true); }
                catch (Exception ex) { Logging.SaveLog("Xray routing configuration cleanup", ex); }
            }
        }
    }
}
