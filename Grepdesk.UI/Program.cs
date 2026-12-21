using Avalonia;
using Grepdesk.Core;
using Grepdesk.UI.Helpers;
using Grepdesk.UI.Startup;

namespace Grepdesk.UI;

class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        CrashHandling.InstallProcessHandlers();

        // Run by the uninstaller: take every Explorer entry and file association
        // off before the exe is deleted, so nothing is left pointing at it.
        if (args is ["--unregister"])
        {
            StopRunningInstance();
            if (PlatformShellFactory.CreateShellIntegration() is { } shell)
                foreach (var feature in Enum.GetValues<ShellFeature>())
                    shell.Disable(feature);
            return;
        }

        var command = AppCommand.Parse(args);

        var host = SingleInstanceHost.TryAcquire();
        if (host is null)
        {
            // Another Grepdesk is already running: hand our command over and
            // exit before paying for Avalonia's startup.
            if (SingleInstanceHost.TrySend(command))
                return;

            // The primary didn't answer (it may have just exited); try once
            // more to claim the primary role ourselves.
            host = SingleInstanceHost.TryAcquire();
        }
        host?.StartListening();

        SessionTrail.Start();
        SessionTrail.Note($"command: {command.Kind}, {command.Paths.Count} path(s)");
        App.StartupCommand = command;
        App.Host = host;
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            host?.Dispose();
        }
    }

    /// <summary>
    /// Asks a running Grepdesk to quit, and waits a little. It may be in the tray,
    /// where the user can't see that it still holds the files being removed.
    /// </summary>
    private static void StopRunningInstance()
    {
        using (var free = SingleInstanceHost.TryAcquire())
            if (free is not null) return;

        SingleInstanceHost.TrySend(new AppCommand(CommandKind.Exit, []));
        for (var i = 0; i < 20; i++)
        {
            Thread.Sleep(250);
            using var host = SingleInstanceHost.TryAcquire();
            if (host is not null) return;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
