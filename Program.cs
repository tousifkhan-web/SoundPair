using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;

namespace SoundPair;

/// <summary>
/// Application entry point and runtime configuration.
/// </summary>
internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\{SoundPair-Tri-Audio-Unique-Lock}";
    private const string WakeupEventName = @"Local\{SoundPair-Tri-Audio-Wakeup}";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [STAThread]
    public static void Main(string[] args)
    {
        using var singleInstanceMutex = AcquireSingleInstanceMutex(out bool ownsMutex);

        if (!ownsMutex)
        {
            // Another instance is already running: signal it to restore/focus before exiting cleanly.
            // Crucially, do this BEFORE starting Avalonia so we never call desktop.Shutdown() pre-MainLoop.
            bool signaledExisting = false;
            try
            {
                if (EventWaitHandle.TryOpenExisting(WakeupEventName, out var wakeupEvent))
                {
                    using (wakeupEvent)
                    {
                        signaledExisting = wakeupEvent.Set();
                    }
                }
            }
            catch { }

            if (!signaledExisting)
            {
                try
                {
                    MessageBoxW(
                        IntPtr.Zero,
                        "Sound Pair is already running in the background!\n\nPlease check your Windows taskbar or system tray.",
                        "App Already Running",
                        0x00000040 /* MB_ICONINFORMATION */ | 0x00000000 /* MB_OK */);
                }
                catch { }
            }

            return;
        }

        try
        {
            RunPrimaryInstance(args);
        }
        finally
        {
            if (singleInstanceMutex != null)
            {
                try { singleInstanceMutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static Mutex? AcquireSingleInstanceMutex(out bool ownsMutex)
    {
        try
        {
            return new Mutex(true, SingleInstanceMutexName, out ownsMutex);
        }
        catch (AbandonedMutexException ex)
        {
            // Mutex was abandoned by a previous crashed instance; we now own it safely
            ownsMutex = true;
            return ex.Mutex;
        }
    }

    private static EventWaitHandle? TryCreateWakeupEvent(out RegisteredWaitHandle? registeredWait)
    {
        registeredWait = null;
        EventWaitHandle? ev = null;
        try
        {
            ev = new EventWaitHandle(false, EventResetMode.AutoReset, WakeupEventName);
            registeredWait = ThreadPool.RegisterWaitForSingleObject(
                ev,
                static (_, timedOut) =>
                {
                    if (!timedOut)
                    {
                        App.RaiseWakeup();
                    }
                },
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
            var owned = ev;
            ev = null;
            return owned;
        }
        catch (Exception ex)
        {
            AppLogger.LogError("WakeupEvent registration", ex);
            return null;
        }
        finally
        {
            ev?.Dispose();
        }
    }

    private static void RunPrimaryInstance(string[] args)
    {
        RegisteredWaitHandle? registeredWait = null;
        using var primaryWakeupEvent = TryCreateWakeupEvent(out registeredWait);
        try
        {
            AppLogger.Initialize();

            // 1. Trap unhandled AppDomain exceptions (e.g. unexpected COM audio driver errors)
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                try
                {
                    var ex = e.ExceptionObject as Exception;
                    AppLogger.LogError($"CRITICAL UNHANDLED EXCEPTION (Terminating={e.IsTerminating})", ex);
                    System.Diagnostics.Debug.WriteLine($"[CRITICAL UNHANDLED EXCEPTION] {ex?.Message}\n{ex?.StackTrace}");
                }
                catch { }
            };

            // 2. Prevent unobserved background task exceptions from terminating the process
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                try
                {
                    AppLogger.LogError("UNOBSERVED TASK EXCEPTION", e.Exception);
                    System.Diagnostics.Debug.WriteLine($"[UNOBSERVED TASK EXCEPTION] {e.Exception?.Message}");
                    e.SetObserved();
                }
                catch { }
            };

            // 3. Start Avalonia Desktop application lifetime
            try
            {
                BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            }
            catch (Exception ex)
            {
                AppLogger.LogError("FATAL MAIN LOOP EXCEPTION", ex);
                throw;
            }
        }
        finally
        {
            if (registeredWait != null)
            {
                try
                {
                    using var waitDone = new ManualResetEvent(false);
                    if (registeredWait.Unregister(waitDone))
                    {
                        waitDone.WaitOne(500);
                    }
                }
                catch { }
            }
            AppLogger.Shutdown();
        }
    }

    /// <summary>
    /// Avalonia configuration with Skia GPU acceleration and Inter font rendering.
    /// </summary>
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new SkiaOptions
            {
                // Allocate 256MB GPU memory cache for fluid 60/120Hz ball drop & ripple canvas rendering
                MaxGpuResourceSizeBytes = 256 * 1024 * 1024
            })
            .WithInterFont()
            .LogToTrace();
}
