namespace LuMemo.App.Services;

/// <summary>
/// Lightweight single-instance guard backed by per-user Win32 named Mutex + EventWaitHandle
/// (0% idle CPU, zero external dependencies). Launching a second LuMemo.exe wakes up and
/// activates the existing instance instead of creating duplicate tray icons or hotkey conflicts.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\LuMemo_SingleInstance_v1";
    private const string WakeupEventName = @"Local\LuMemo_WakeupEvent_v1";

    private Mutex? _mutex;
    private EventWaitHandle? _wakeupEvent;
    private ManualResetEventSlim? _stopEvent;
    private Thread? _listenerThread;
    private bool _ownsMutex;
    private bool _disposed;

    public bool TryAcquire(Action onSecondInstanceLaunched)
    {
        var mutex = new Mutex(initiallyOwned: true, name: MutexName, out bool createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            SignalExistingInstance();
            return false;
        }

        _mutex = mutex;
        _ownsMutex = true;
        _wakeupEvent = new EventWaitHandle(initialState: false, mode: EventResetMode.AutoReset, name: WakeupEventName);
        _stopEvent = new ManualResetEventSlim(false);

        _listenerThread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _wakeupEvent, _stopEvent.WaitHandle };
            while (!_disposed)
            {
                try
                {
                    int idx = WaitHandle.WaitAny(handles);
                    if (idx == 0 && !_disposed)
                    {
                        try { onSecondInstanceLaunched(); } catch { }
                    }
                    else
                    {
                        break;
                    }
                }
                catch
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "LuMemo.SingleInstanceWakeup"
        };
        _listenerThread.Start();
        return true;
    }

    public static void SignalExistingInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(WakeupEventName, out var existing))
            {
                using (existing)
                    existing.Set();
            }
        }
        catch { }
    }

    public void ReleaseForRestart() => Dispose();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { _stopEvent?.Set(); } catch { }
        try { _listenerThread?.Join(150); } catch { }

        try { _wakeupEvent?.Dispose(); } catch { }
        try { _stopEvent?.Dispose(); } catch { }

        if (_mutex != null)
        {
            if (_ownsMutex)
            {
                try { _mutex.ReleaseMutex(); } catch { }
                _ownsMutex = false;
            }
            try { _mutex.Dispose(); } catch { }
            _mutex = null;
        }
    }
}
