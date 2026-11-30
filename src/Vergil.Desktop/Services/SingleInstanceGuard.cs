using System.Security.Principal;

namespace Vergil.Desktop.Services;

/// <summary>
/// Per-user single-instance guard using a local named Mutex and EventWaitHandle.
/// Prevents duplicate Vergil.Desktop instances and signals the active instance to restore/focus.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly string _mutexName;
    private readonly string _activateEventName;

    private Mutex? _mutex;
    private EventWaitHandle? _activateEvent;
    private ManualResetEventSlim? _stopSignal;
    private Thread? _listenerThread;
    private bool _ownsMutex;
    private bool _disposed;

    public SingleInstanceGuard(string? instanceKey = null)
    {
        string suffix = string.IsNullOrWhiteSpace(instanceKey)
            ? BuildPerUserSuffix()
            : instanceKey.Trim();
        _mutexName = $@"Local\VERGIL-Desktop-SingleInstance-{suffix}";
        _activateEventName = $@"Local\VERGIL-Desktop-Activate-{suffix}";
    }

    public event EventHandler? ActivationRequested;

    public bool TryAcquirePrimaryInstance()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _mutex = new Mutex(initiallyOwned: true, _mutexName, out bool createdNew);
        if (!createdNew)
        {
            _mutex.Dispose();
            _mutex = null;
            SignalRunningInstance();
            return false;
        }

        _ownsMutex = true;
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _activateEventName);
        _stopSignal = new ManualResetEventSlim(false);
        _listenerThread = new Thread(ListenForActivation)
        {
            Name = "VERGIL-SingleInstance-Listener",
            IsBackground = true
        };
        _listenerThread.Start();
        return true;
    }

    private void SignalRunningInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(_activateEventName, out EventWaitHandle? existing))
            {
                using (existing)
                {
                    existing.Set();
                }
            }
        }
        catch
        {
            // Non-fatal if primary instance is shutting down concurrently.
        }
    }

    private void ListenForActivation()
    {
        WaitHandle[] handles = [_activateEvent!, _stopSignal!.WaitHandle];
        while (true)
        {
            int index;
            try
            {
                index = WaitHandle.WaitAny(handles);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (index == 1)
            {
                return;
            }

            if (index == 0)
            {
                try
                {
                    ActivationRequested?.Invoke(this, EventArgs.Empty);
                }
                catch
                {
                    // Isolate UI handler errors.
                }
            }
        }
    }

    private static string BuildPerUserSuffix()
    {
        try
        {
            string? sid = WindowsIdentity.GetCurrent().User?.Value;
            if (!string.IsNullOrWhiteSpace(sid))
            {
                return sid.Replace('-', '_');
            }
        }
        catch
        {
            // Fallback to username if SID query fails.
        }

        return Environment.UserName.Replace(' ', '_');
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try { _stopSignal?.Set(); } catch { }
        try { _listenerThread?.Join(TimeSpan.FromMilliseconds(500)); } catch { }
        try { _activateEvent?.Dispose(); } catch { }
        try { _stopSignal?.Dispose(); } catch { }
        if (_ownsMutex && _mutex is not null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        try { _mutex?.Dispose(); } catch { }

        _activateEvent = null;
        _stopSignal = null;
        _mutex = null;
        _ownsMutex = false;
    }
}
