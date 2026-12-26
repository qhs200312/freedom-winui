namespace ServiceLib.ViewModels;

public class MsgViewModel : MyReactiveObject, IDisposable
{
    private readonly Queue<string> _queueMsg = new();
    private readonly object _queueLock = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly CompositeDisposable _subscriptions = new();
    private readonly Config _logConfig;
    private volatile bool _lastMsgFilterNotAvailable;
    private int _queuedChars;
    private int _scheduled;
    private volatile bool _disposed;
    private const int MaxQueuedChars = 200_000;
    public int NumMaxMsg { get; } = 500;

    [Reactive]
    public string MsgFilter { get; set; }

    [Reactive]
    public bool AutoRefresh { get; set; }

    public MsgViewModel(Func<EViewAction, object?, Task<bool>>? updateView)
    {
        _logConfig = AppManager.Instance.Config;
        _updateView = updateView;
        MsgFilter = _logConfig.MsgUIItem.MainMsgFilter ?? string.Empty;
        AutoRefresh = _logConfig.MsgUIItem.AutoRefresh ?? true;

        _subscriptions.Add(this.WhenAnyValue(x => x.MsgFilter).Subscribe(_ =>
        {
            _logConfig.MsgUIItem.MainMsgFilter = MsgFilter;
            _lastMsgFilterNotAvailable = false;
        }));
        _subscriptions.Add(this.WhenAnyValue(x => x.AutoRefresh).Subscribe(enabled =>
        {
            _logConfig.MsgUIItem.AutoRefresh = enabled;
            if (enabled) ScheduleFlush();
        }));
        _subscriptions.Add(AppEvents.SendMsgViewRequested.AsObservable().Subscribe(AppendQueueMsg));
    }

    private void AppendQueueMsg(string msg)
    {
        if (_disposed || string.IsNullOrEmpty(msg)) return;
        if (MsgFilter.IsNotEmpty() && !_lastMsgFilterNotAvailable)
        {
            try
            {
                if (!Regex.IsMatch(msg, MsgFilter, RegexOptions.None, TimeSpan.FromMilliseconds(100))) return;
            }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
            {
                _lastMsgFilterNotAvailable = true;
                Enqueue($"日志筛选已暂停：{ex.Message}");
            }
        }
        // Pause rendering without discarding messages needed by manual refresh or resume.
        Enqueue(msg);
        ScheduleFlush();
    }

    private void Enqueue(string message)
    {
        if (message.Length > MaxQueuedChars - Environment.NewLine.Length)
            message = message[^(MaxQueuedChars - Environment.NewLine.Length)..];
        if (!message.EndsWith(Environment.NewLine)) message += Environment.NewLine;
        lock (_queueLock)
        {
            _queueMsg.Enqueue(message);
            _queuedChars += message.Length;
            while (_queueMsg.Count > NumMaxMsg || _queuedChars > MaxQueuedChars)
                _queuedChars -= _queueMsg.Dequeue().Length;
        }
    }

    private void ScheduleFlush()
    {
        if (_disposed || !AutoRefresh || !AppManager.Instance.ShowInTaskbar
            || Interlocked.CompareExchange(ref _scheduled, 1, 0) != 0) return;
        _ = FlushAfterDelayAsync();
    }

    private async Task FlushAfterDelayAsync()
    {
        try
        {
            await Task.Delay(500).ConfigureAwait(false);
            await FlushAsync(false).ConfigureAwait(false);
        }
        catch (Exception ex) { Logging.SaveLog("Log display refresh", ex); }
        finally
        {
            Interlocked.Exchange(ref _scheduled, 0);
            bool pending;
            lock (_queueLock) pending = _queueMsg.Count > 0;
            if (pending) ScheduleFlush();
        }
    }

    public Task RefreshAsync() => FlushAsync(true);

    private async Task FlushAsync(bool manual)
    {
        await _flushGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || (!manual && (!AutoRefresh || !AppManager.Instance.ShowInTaskbar))) return;
            string text;
            lock (_queueLock)
            {
                text = string.Concat(_queueMsg);
                _queueMsg.Clear();
                _queuedChars = 0;
            }
            if (text.Length > 0 && _updateView is not null)
                await _updateView(EViewAction.DispatcherShowMsg, text).ConfigureAwait(false);
        }
        finally { _flushGate.Release(); }
    }

    public void ClearPending()
    {
        lock (_queueLock)
        {
            _queueMsg.Clear();
            _queuedChars = 0;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _subscriptions.Dispose();
        ClearPending();
    }
}
