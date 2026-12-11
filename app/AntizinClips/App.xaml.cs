using System;
using System.Threading;
using System.Windows;

namespace AntizinClips;

public partial class App : System.Windows.Application
{
    private const string MutexName = "AntizinClips_SingleInstance_Mutex";
    public const string RestoreEventName = "AntizinClips_RestoreWindow_Event";

    private Mutex? _instanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(true, MutexName, out bool isNewInstance);
        if (!isNewInstance)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(RestoreEventName);
                evt.Set();
            }
            catch { }

            Shutdown();
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
        }
        catch { }
        base.OnExit(e);
    }
}
