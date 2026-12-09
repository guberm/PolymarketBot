namespace PolymarketDashboard;

/// <summary>One dashboard per Windows session. A second launch does not open a second window:
/// it signals the instance that already owns the slot to come back from the tray and exits.
/// The names are session-scoped (`Local\`), so a second Windows user or an audit run in
/// session 0 is never blocked by the desktop instance.</summary>
internal static class SingleInstance
{
    private const string MutexName = @"Local\PolymarketDashboardWin.SingleInstance";
    private const string ActivateEventName = @"Local\PolymarketDashboardWin.Activate";

    private static Mutex? _mutex;
    private static EventWaitHandle? _activate;

    /// <summary>Take the session-wide slot. False when another dashboard already holds it.</summary>
    public static bool TryAcquire() => TryAcquire(MutexName, ActivateEventName);

    /// <summary>Testable core: names are parameters so a self-test can use a throwaway pair.</summary>
    public static bool TryAcquire(string mutexName, string activateEventName)
    {
        try
        {
            var mutex = new Mutex(true, mutexName, out var created);
            if (!created)
            {
                mutex.Dispose();
                return false;
            }
            _mutex = mutex;
            _activate = new EventWaitHandle(false, EventResetMode.AutoReset, activateEventName);
            return true;
        }
        catch (Exception)
        {
            // A broken IPC layer must never block startup: run as if we were the only instance.
            return true;
        }
    }

    /// <summary>Wake the instance that already owns the slot. No-op when it has since exited.</summary>
    public static void SignalExisting()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ActivateEventName, out var handle))
            {
                using (handle) handle.Set();
            }
        }
        catch
        {
            // best effort: the owner can exit between the mutex check and this signal
        }
    }

    /// <summary>Run <paramref name="onActivate"/> on a background thread whenever another launch
    /// asks this instance to show itself. The callback must marshal to the UI thread itself.</summary>
    public static void Listen(Action onActivate)
    {
        var handle = _activate;
        if (handle is null) return;
        var thread = new Thread(() =>
        {
            while (true)
            {
                try { handle.WaitOne(); }
                catch { return; }
                try { onActivate(); }
                catch { /* a failed activate must not kill the listener */ }
            }
        })
        { IsBackground = true, Name = "pmb-single-instance" };
        thread.Start();
    }

    public static void Release()
    {
        try { _activate?.Dispose(); } catch { /* shutting down */ }
        try { _mutex?.ReleaseMutex(); } catch { /* not owned */ }
        try { _mutex?.Dispose(); } catch { /* shutting down */ }
        _activate = null;
        _mutex = null;
    }
}
