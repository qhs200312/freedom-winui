using NLog;
using NLog.Config;
using NLog.Targets;
using NLog.Targets.Wrappers;

namespace ServiceLib.Common;

public class Logging
{
    private static readonly Logger _logger1 = LogManager.GetLogger("Log1");
    private static readonly Logger _logger2 = LogManager.GetLogger("Log2");
    private static readonly Logger _coreLogger = LogManager.GetLogger("CoreRuntime");
    private static bool _applicationLoggingEnabled = true;

    public static void Setup()
    {
        LoggingConfiguration config = new();
        var coreFile = new FileTarget("core-runtime-file")
        {
            Layout = "${message}",
            FileName = Utils.GetLogPath("core_${shortdate}.txt"),
            ArchiveAboveSize = 10 * 1024 * 1024,
            MaxArchiveFiles = 7
        };
        var coreAsync = new AsyncTargetWrapper(coreFile, 4096, AsyncTargetWrapperOverflowAction.Discard)
        {
            Name = "core-runtime"
        };
        config.AddTarget(coreAsync);
        config.LoggingRules.Add(new LoggingRule("CoreRuntime", LogLevel.Info, coreAsync) { Final = true });
        FileTarget fileTarget = new();
        config.AddTarget("file", fileTarget);
        fileTarget.Layout = "${longdate}-${level:uppercase=true} ${message}";
        fileTarget.FileName = Utils.GetLogPath("${shortdate}.txt");
        config.LoggingRules.Add(new LoggingRule("*", LogLevel.Debug, fileTarget));
        LogManager.Configuration = config;
    }

    public static void SaveCoreLog(string message) => _coreLogger.Info(message.TrimEnd('\r', '\n'));

    public static void Flush() => LogManager.Flush(TimeSpan.FromSeconds(3));

    public static void LoggingEnabled(bool enable)
    {
        // Application diagnostics and the optional core log copy are separate settings.
        _applicationLoggingEnabled = enable;
    }

    public static void SaveLog(string strContent)
    {
        if (!_applicationLoggingEnabled || !LogManager.IsLoggingEnabled())
        {
            return;
        }

        _logger1.Info(strContent);
    }

    public static void SaveLog(string strTitle, Exception ex)
    {
        if (!_applicationLoggingEnabled || !LogManager.IsLoggingEnabled())
        {
            return;
        }

        _logger2.Debug($"{strTitle},{ex.Message}");
        _logger2.Debug(ex.StackTrace);
        if (ex?.InnerException != null)
        {
            _logger2.Error(ex.InnerException);
        }
    }
}
