using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace Grepdesk.UI.Startup;

/// <summary>
/// Owns the primary process's command stream and open windows. Accepts both
/// the initial launch command and commands forwarded by subsequent launches
/// over <see cref="SingleInstanceHost"/>, and shuts the application down when
/// the last window closes and no job batches are pending. In background mode
/// (<see cref="BackgroundMode"/>) the last main window is hidden instead, which
/// keeps its index in memory and up to date, and only Exit ends the process.
/// </summary>
internal sealed class CommandDispatcher
{
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly SingleInstanceHost? _host;
    private readonly JobDispatcher _jobs;
    private readonly HashSet<Window> _openWindows = [];
    private readonly List<MainWindow> _mainWindows = [];
    private readonly BackgroundMode _background;
    private bool _reportedPreviousCrashes;
    private bool _exiting;

    public CommandDispatcher(IClassicDesktopStyleApplicationLifetime desktop, SingleInstanceHost? host)
    {
        _desktop = desktop;
        _host = host;
        _jobs = new JobDispatcher(TrackAndShow, HandleCopyPath);
        _background = new BackgroundMode(OpenOrFocus, OpenSearch, Exit);
        desktop.Exit += (_, _) => _background.Dispose();
    }

    private void HandleCopyPath(IReadOnlyList<string> paths)
    {
        if (paths.Count > 0)
        {
            var text = string.Join(Environment.NewLine, paths);
            var ok = Helpers.PlatformShellFactory.CreateFileClipboard()?.SetText(text) ?? false;
            if (!ok && _mainWindows.LastOrDefault()?.Clipboard is { } clipboard)
                _ = clipboard.SetTextAsync(text);
            SessionTrail.Note($"copy-path: {paths.Count} path(s)");
        }
        ShutdownIfIdle();
    }

    public void Start(AppCommand first)
    {
        _background.Apply();
        Dispatch(first, fromIpc: false);

        if (_host is not null)
            _ = PumpAsync(_host);
    }

    private async Task PumpAsync(SingleInstanceHost source)
    {
        await foreach (var command in source.Commands.ReadAllAsync())
            Dispatcher.UIThread.Post(() => Dispatch(command, fromIpc: true));
    }

    private void Dispatch(AppCommand command, bool fromIpc)
    {
        if (fromIpc)
            SessionTrail.Note($"ipc command: {command.Kind}, {command.Paths.Count} path(s)");

        if (command.Kind == CommandKind.Exit)
        {
            Exit();
            return;
        }

        if (command.IsJob)
        {
            _jobs.Enqueue(command);
            return;
        }

        if (command.Kind == CommandKind.OpenFile && command.Paths.FirstOrDefault(File.Exists) is { } file)
        {
            OpenViewer(file);
            return;
        }

        if (command.Kind == CommandKind.OpenFolder && command.Paths.FirstOrDefault(Directory.Exists) is { } folder)
        {
            OpenMainWindow(folder);
            return;
        }

        // Plain start with no path (or a path that no longer exists): bring an
        // existing main window to the front, or open one if only jobs/viewers are up.
        if (fromIpc && _mainWindows.LastOrDefault() is { } existing)
        {
            RestoreAndFocus(existing);
            return;
        }

        OpenMainWindow(null);
    }

    /// <summary>
    /// The background settings or the language changed. Returns whether the shortcut could be registered.
    /// </summary>
    public bool ApplyBackgroundMode()
    {
        _background.Apply();
        // Nothing would ever bring a hidden window back once the tray icon is gone.
        if (!BackgroundMode.IsEnabled)
            foreach (var hidden in _mainWindows.Where(w => !w.IsVisible).ToList())
                hidden.Close();
        return _background.HotkeyWorks;
    }

    public bool HotkeyWorks => _background.HotkeyWorks;

    private void OpenOrFocus()
    {
        if (_mainWindows.LastOrDefault() is { } window) RestoreAndFocus(window);
        else OpenMainWindow(null);
    }

    private void OpenSearch()
    {
        OpenOrFocus();
        _mainWindows[^1].ShowNameSearch();
    }

    /// <summary>
    /// Closes every window and quits. A viewer may still ask about unsaved changes, and
    /// running jobs are left to finish; the process ends when the last of them is gone.
    /// </summary>
    private void Exit()
    {
        _exiting = true;
        foreach (var window in _openWindows.Where(w => w is not Jobs.JobWindow).ToList())
            window.Close();
        ShutdownIfIdle();
    }

    private void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (sender is not MainWindow window || _exiting || !BackgroundMode.IsEnabled
            || e.CloseReason != WindowCloseReason.WindowClosing || _mainWindows.Count > 1 || !window.IsVisible)
            return;
        e.Cancel = true;
        window.Hide();
        SessionTrail.Note($"main window hidden to tray");
    }

    private void OpenMainWindow(string? startFolder)
    {
        var window = new MainWindow(startFolder);
        window.Closing += OnMainWindowClosing;
        _mainWindows.Add(window);
        _desktop.MainWindow ??= window;
        ReportPreviousCrashesOnce(window);
        TrackAndShow(window);
    }

    private void OpenViewer(string path)
    {
        var viewer = App.OpenStandaloneViewer(path);
        ReportPreviousCrashesOnce(viewer);
        TrackAndShow(viewer);
    }

    private void TrackAndShow(Window window)
    {
        _openWindows.Add(window);
        window.Closed += (_, _) =>
        {
            _openWindows.Remove(window);
            if (window is MainWindow mw)
            {
                _mainWindows.Remove(mw);
                if (ReferenceEquals(_desktop.MainWindow, mw))
                    _desktop.MainWindow = _mainWindows.LastOrDefault();
            }
            ShutdownIfIdle();
        };
        window.Show();
        window.Activate();
    }

    private void ReportPreviousCrashesOnce(Window window)
    {
        if (_reportedPreviousCrashes)
            return;
        _reportedPreviousCrashes = true;
        window.Opened += (_, _) => _ = CrashHandling.ReportPreviousCrashes();
    }

    private static void RestoreAndFocus(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Show();
        window.Activate();
    }

    private void ShutdownIfIdle()
    {
        if (_openWindows.Count > 0 || _jobs.HasPending || (BackgroundMode.IsEnabled && !_exiting))
            return;

        if (_host is not null)
        {
            // Release the pipe first so a launch arriving now starts a new
            // primary, then pick up anything that slipped in just before.
            _host.StopAccepting();
            var any = false;
            while (_host.Commands.TryRead(out var late))
            {
                Dispatch(late, fromIpc: true);
                any = true;
            }
            if (any)
                return;
        }

        // Low priority: a command the pump already posted runs first and
        // opens its window, and then we are no longer idle.
        Dispatcher.UIThread.Post(() =>
        {
            if (_openWindows.Count == 0 && !_jobs.HasPending)
                _desktop.Shutdown();
        }, DispatcherPriority.Background);
    }
}
