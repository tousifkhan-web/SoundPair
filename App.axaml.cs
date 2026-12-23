using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace SoundPair;

public partial class App : Application
{
    private static event Action? s_wakeupRequested;
    private static int s_pendingWakeup;
    private static long s_lastUiErrorLogTs;
    private static string? s_lastUiErrorType;
    private static int s_suppressedUiErrors;

    internal static event Action? WakeupRequested
    {
        add
        {
            s_wakeupRequested += value;
            if (value != null && System.Threading.Interlocked.Exchange(ref s_pendingWakeup, 0) == 1)
            {
                try
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        try { value.Invoke(); } catch (Exception ex) { AppLogger.LogError("WakeupRequested", ex); }
                    });
                }
                catch { }
            }
        }
        remove => s_wakeupRequested -= value;
    }

    internal static void RaiseWakeup()
    {
        try
        {
            var handler = s_wakeupRequested;
            if (handler == null)
            {
                System.Threading.Interlocked.Exchange(ref s_pendingWakeup, 1);
                return;
            }
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    var current = s_wakeupRequested;
                    if (current == null)
                    {
                        System.Threading.Interlocked.Exchange(ref s_pendingWakeup, 1);
                    }
                    else
                    {
                        current.Invoke();
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.LogError("WakeupRequested", ex);
                }
            });
        }
        catch { }
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>
    /// Configures application lifetime. Single-instance enforcement is handled in Program.Main
    /// prior to Avalonia initialization to guarantee clean startup and shutdown.
    /// </summary>
    public override void OnFrameworkInitializationCompleted()
    {
        if (Avalonia.Controls.Design.IsDesignMode)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Dispatcher.UIThread.UnhandledException += (s, e) =>
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                string errType = e.Exception?.GetType().FullName ?? "Unknown";
                long elapsedMs = s_lastUiErrorLogTs > 0
                    ? (now - s_lastUiErrorLogTs) * 1000L / System.Diagnostics.Stopwatch.Frequency
                    : long.MaxValue;

                if (elapsedMs >= 1000 || !string.Equals(errType, s_lastUiErrorType, StringComparison.Ordinal))
                {
                    if (s_suppressedUiErrors > 0)
                    {
                        AppLogger.Log($"[Warning] Suppressed {s_suppressedUiErrors} repeated UI thread exceptions.");
                        s_suppressedUiErrors = 0;
                    }
                    s_lastUiErrorLogTs = now;
                    s_lastUiErrorType = errType;
                    AppLogger.LogError("UI THREAD UNHANDLED EXCEPTION (Recovered)", e.Exception);
                }
                else
                {
                    s_suppressedUiErrors++;
                }
                e.Handled = true;
            };

            desktop.MainWindow = new MainWindow();
            desktop.Exit += OnAppExit;
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Clean shutdown hook to restore Windows system default audio device.
    /// </summary>
    private void OnAppExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.MainWindow is MainWindow mw)
        {
            mw.RestoreOriginalDefaultDevice();
        }
    }
}
