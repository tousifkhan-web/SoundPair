using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace SoundPair;

public partial class App : Application
{
    internal static event Action? WakeupRequested;

    internal static void RaiseWakeup()
    {
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    WakeupRequested?.Invoke();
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
                AppLogger.LogError("UI THREAD UNHANDLED EXCEPTION (Recovered)", e.Exception);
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
