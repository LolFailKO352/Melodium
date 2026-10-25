using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Melodium.Services;

namespace Melodium;

public static class Program
{
    private const string MutexName = @"Local\Melodium_SingleInstance_Mutex_592b238a";
    private const string WakeEventName = @"Local\Melodium_SingleInstance_WakeEvent_592b238a";
    private const int ASFW_ANY = -1;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    private static Mutex? _mutex;
    private static EventWaitHandle? _wakeEvent;
    private static RegisteredWaitHandle? _registeredWait;

    [STAThread]
    public static void Main(string[] args)
    {
        // 1. Ověření, zda již neběží jiná instance Melodia (včetně běhu na pozadí / v oznamovací oblasti)
        bool isFirstInstance;
        try
        {
            _mutex = new Mutex(true, MutexName, out isFirstInstance);
        }
        catch (AbandonedMutexException)
        {
            isFirstInstance = true;
        }

        if (!isFirstInstance)
        {
            // Již běží jiná instance Melodia.
            // Povolíme existující instanci přenést okno do popředí (focus)
            AllowSetForegroundWindow(ASFW_ANY);

            // Signalizujeme existující instanci, aby obnovila a zobrazila své okno
            try
            {
                if (EventWaitHandle.TryOpenExisting(WakeEventName, out var existingWakeEvent))
                {
                    existingWakeEvent.Set();
                    existingWakeEvent.Dispose();
                }
            }
            catch { }

            // Okamžitě ukončíme tuto druhou instanci, aby neběžela dvakrát
            return;
        }

        // 2. Toto je primární instance. Vytvoříme wake event pro zachycení dalších spuštění.
        try
        {
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
            _registeredWait = ThreadPool.RegisterWaitForSingleObject(
                _wakeEvent,
                OnWakeEventTriggered,
                null,
                -1,
                false);
        }
        catch (Exception ex)
        {
            CrashLoggerService.LogCrash(ex, "Program.CreateWakeEvent");
        }

        // 3. Spuštění WinUI 3 aplikace
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start((p) =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });

        // 4. Úklid prostředků po ukončení aplikace
        try
        {
            _registeredWait?.Unregister(null);
            _wakeEvent?.Dispose();
            _mutex?.ReleaseMutex();
            _mutex?.Dispose();
        }
        catch { }
    }

    private static void OnWakeEventTriggered(object? state, bool timedOut)
    {
        if (timedOut) return;

        App.BringToForeground();
    }
}

