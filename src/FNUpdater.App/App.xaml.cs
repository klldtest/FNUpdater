using System.Threading;
using System.Windows;

namespace FNUpdater;

public partial class App : Application
{
    private const string MutexName = @"Local\FNUpdater_SingleInstance_Mutex";
    private const string WakeEventName = @"Local\FNUpdater_SingleInstance_Wake";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var existingWake = EventWaitHandle.OpenExisting(WakeEventName);
                existingWake.Set();
            }
            catch { }
            Shutdown(0);
            return;
        }

        string? blockReason = NetworkGuard.GetBlockReason();
        if (blockReason != null)
        {
            EpicDialog.ShowInfo(null, "Network Blocked", blockReason, "Close");
            Shutdown(1);
            return;
        }

        StartWakeListener();
        SessionEnding += (_, _) =>
        {
            if (MainWindow is MainWindow mw)
                mw.ExitApplication();
        };

        base.OnStartup(e);
    }

    private void StartWakeListener()
    {
        try
        {
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
            _wakeCts = new CancellationTokenSource();
            var token = _wakeCts.Token;
            var handles = new WaitHandle[] { _wakeEvent, token.WaitHandle };
            var t = new Thread(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    int idx = WaitHandle.WaitAny(handles);
                    if (idx == 0)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (MainWindow is MainWindow mw)
                                mw.RestoreFromTray();
                        });
                    }
                    else
                    {
                        break;
                    }
                }
            })
            {
                IsBackground = true,
                Name = "FNUpdater.WakeListener",
            };
            t.Start();
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _wakeCts?.Cancel(); } catch { }
        try { _wakeEvent?.Dispose(); } catch { }
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }
}
