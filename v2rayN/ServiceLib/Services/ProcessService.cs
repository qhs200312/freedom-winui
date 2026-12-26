namespace ServiceLib.Services;

public class ProcessService : IDisposable
{
    private readonly Process _process;
    private readonly Func<bool, string, Task>? _updateFunc;
    private readonly bool _optimizeForThroughput;
    private readonly Action<string>? _logWriter;
    private bool _isDisposed;
    internal string? TemporaryConfigPath { get; set; }

    public int Id => _process.Id;
    public IntPtr Handle => _process.Handle;
    public bool HasExited => _process.HasExited;
    public long WorkingSet64
    {
        get
        {
            try
            {
                if (_process.HasExited)
                {
                    return 0;
                }
                _process.Refresh();
                return _process.WorkingSet64;
            }
            catch
            {
                return 0;
            }
        }
    }

    public ProcessService(
        string fileName,
        string arguments,
        string workingDirectory,
        bool displayLog,
        bool redirectInput,
        Dictionary<string, string>? environmentVars,
        Func<bool, string, Task>? updateFunc,
        bool optimizeForThroughput = false,
        Action<string>? logWriter = null)
    {
        _updateFunc = updateFunc;
        _optimizeForThroughput = optimizeForThroughput;
        _logWriter = logWriter;

        _process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardInput = redirectInput,
                RedirectStandardOutput = displayLog,
                RedirectStandardError = displayLog,
                CreateNoWindow = true,
                StandardOutputEncoding = displayLog ? Encoding.UTF8 : null,
                StandardErrorEncoding = displayLog ? Encoding.UTF8 : null,
            },
            EnableRaisingEvents = true
        };

        if (environmentVars != null)
        {
            foreach (var kv in environmentVars)
            {
                _process.StartInfo.Environment[kv.Key] = kv.Value;
            }
        }

        if (displayLog)
        {
            RegisterEventHandlers();
        }
    }

    public async Task StartAsync(string pwd = null)
    {
        _process.Start();

        if (_optimizeForThroughput && Utils.IsWindows())
        {
            try
            {
                var processorCount = Environment.ProcessorCount;
                var affinityBits = IntPtr.Size * 8;
                if (processorCount > 0 && processorCount <= affinityBits)
                {
                    var affinity = processorCount == 64 ? -1L : (long)((1UL << processorCount) - 1);
                    _process.ProcessorAffinity = (nint)affinity;
                }
                _process.PriorityClass = ProcessPriorityClass.AboveNormal;
            }
            catch (Exception ex)
            {
                Logging.SaveLog("Unable to apply core process performance settings", ex);
            }
        }

        if (_process.StartInfo.RedirectStandardOutput)
        {
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        if (_process.StartInfo.RedirectStandardInput)
        {
            await Task.Delay(10);
            await _process.StandardInput.WriteLineAsync(pwd);
        }
    }

    public async Task StopAsync()
    {
        if (_process.HasExited)
        {
            return;
        }

        try
        {
            if (_process.StartInfo.RedirectStandardOutput)
            {
                try
                {
                    _process.CancelOutputRead();
                }
                catch { }
                try
                {
                    _process.CancelErrorRead();
                }
                catch { }
            }

            try
            {
                _process.Kill(true);
            }
            catch
            {
                try
                {
                    _process.Kill();
                }
                catch { }
            }

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                Logging.SaveLog($"Timed out waiting for process {_process.Id} to exit.");
            }
        }
        catch (Exception ex)
        {
            await _updateFunc?.Invoke(true, ex.Message);
        }
    }

    private void RegisterEventHandlers()
    {
        void dataHandler(object sender, DataReceivedEventArgs e)
        {
            if (e.Data.IsNotEmpty())
            {
                try { _logWriter?.Invoke(e.Data); }
                catch (Exception ex) { Logging.SaveLog("Core log file", ex); }
                _ = _updateFunc?.Invoke(false, e.Data + Environment.NewLine);
            }
        }

        _process.OutputDataReceived += dataHandler;
        _process.ErrorDataReceived += dataHandler;

        // Exited can fire before redirected streams have drained. Keep their
        // handlers until the Process is disposed so startup failures are visible.
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            try
            {
                if (!_process.HasExited)
                {
                    try { _process.CancelOutputRead(); } catch { }
                    try { _process.CancelErrorRead(); } catch { }

                    _process.Kill(true);
                }
            }
            catch (InvalidOperationException) { } // Start failed before a process was associated.
            finally { _process.Dispose(); }
        }
        catch (Exception ex)
        {
            _updateFunc?.Invoke(true, ex.Message);
        }

        _isDisposed = true;
        if (TemporaryConfigPath is { } path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logging.SaveLog("Temporary core config", ex); }
        }
        GC.SuppressFinalize(this);
    }
}
