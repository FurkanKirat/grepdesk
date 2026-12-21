using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Grepdesk.Core;
using Grepdesk.UI.Helpers;

namespace Grepdesk.UI.Startup;

/// <summary>
/// "Keep running in the background": a tray icon, and a system-wide shortcut that
/// brings up name search. Off until the user turns it on in Settings.
/// </summary>
internal sealed class BackgroundMode(Action open, Action search, Action exit) : IDisposable
{
    private readonly IGlobalHotkey? _hotkey = PlatformShellFactory.CreateGlobalHotkey();
    private TrayIcon? _tray;
    private bool _wired;

    /// <summary>True where the setting can be offered.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows();

    public static bool IsEnabled => IsSupported && AppSettings.Current.KeepInBackground;

    /// <summary>False when another program already holds the chosen shortcut.</summary>
    public bool HotkeyWorks { get; private set; } = true;

    /// <summary>Applies the current settings and language; call again whenever either changes.</summary>
    public void Apply()
    {
        if (!IsEnabled)
        {
            _hotkey?.Unregister();
            HotkeyWorks = true;
            _tray?.Dispose();
            _tray = null;
            return;
        }

        if (!_wired && _hotkey is not null)
        {
            _hotkey.Pressed += () => Dispatcher.UIThread.Post(search);
            _wired = true;
        }
        var gesture = HotkeyGesture.Parse(AppSettings.Current.SearchHotkey);
        HotkeyWorks = _hotkey?.Register(gesture) ?? false;
        SessionTrail.Note($"background mode: on, hotkey {(HotkeyWorks ? "registered" : "taken")}");

        if (_tray is null)
        {
            _tray = new TrayIcon { Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Grepdesk.UI/Assets/icon.ico"))) };
            _tray.Clicked += (_, _) => open();
        }
        _tray.ToolTipText = HotkeyWorks ? $"Grepdesk ({gesture})" : "Grepdesk";
        _tray.Menu = new NativeMenu
        {
            Item("TrayOpen", open),
            Item("TraySearch", search),
            new NativeMenuItemSeparator(),
            Item("TrayExit", exit),
        };
        _tray.IsVisible = true;
    }

    private static NativeMenuItem Item(string key, Action action)
    {
        var item = new NativeMenuItem(LocalizationService.Instance[key]);
        item.Click += (_, _) => action();
        return item;
    }

    public void Dispose()
    {
        _hotkey?.Dispose();
        _tray?.Dispose();
        _tray = null;
    }
}
