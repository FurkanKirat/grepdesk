using System.Text.Json;
using System.Text.Json.Serialization;

namespace Grepdesk.UI;

/// <summary>
/// User preferences, stored as JSON in the per-user app data folder
/// (%APPDATA%\Grepdesk on Windows, ~/.config/Grepdesk on Linux).
/// A missing or unreadable file just means defaults.
/// </summary>
internal sealed class AppSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Grepdesk", "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Two-letter language code, or null to follow the OS language.</summary>
    public string? Language { get; set; }

    public SortMode Sort { get; set; } = SortMode.NameAsc;

    public bool ShowPreview { get; set; } = true;

    /// <summary>Shows the Developer sidebar page and developer badges/actions in Files.</summary>
    public bool DeveloperMode { get; set; } = true;

    /// <summary>Saved root folders for the Developer → Repositories scanner.</summary>
    public List<string> DeveloperRepoRoots { get; set; } = [];

    /// <summary>Saved root folders for the Developer → Local Projects scanner.</summary>
    public List<string> DeveloperLocalProjectRoots { get; set; } = [];

    /// <summary>The folder browser lists hidden and system files too.</summary>
    public bool ShowHiddenFiles { get; set; }

    /// <summary>Where the folder browser was left, opened again on the next start.</summary>
    public string? LastBrowseFolder { get; set; }

    /// <summary>Last folder picked in any folder selection popup.</summary>
    public string? LastPickedFolder { get; set; }
    public string? LastNameSearchFolder { get; set; }
    public string? LastContentSearchFolder { get; set; }
    public string? LastOrganizeFolder { get; set; }

    /// <summary>Browser tabs and dual-pane layout restored on the next start.</summary>
    public bool DualPaneEnabled { get; set; }
    public int ActivePaneIndex { get; set; }
    public double DualPaneSplitRatio { get; set; } = 0.5;
    public List<string> LeftPaneTabs { get; set; } = [];
    public int LeftActiveTabIndex { get; set; }
    public List<string> RightPaneTabs { get; set; } = [];
    public int RightActiveTabIndex { get; set; }

    /// <summary>Folders pinned to the Favorites section in the folder browser.</summary>
    public List<string> FavoriteFolders { get; set; } = [];

    /// <summary>Recently visited folders in the folder browser, most recent first.</summary>
    public List<string> RecentFolders { get; set; } = [];

    /// <summary>Programs pinned to the Favorites section on the Programs page.</summary>
    public List<string> FavoritePrograms { get; set; } = [];

    /// <summary>Recently launched programs on the Programs page, most recent first.</summary>
    public List<string> RecentPrograms { get; set; } = [];

    /// <summary>User-added custom or portable program paths on the Programs page.</summary>
    public List<string> CustomPrograms { get; set; } = [];

    public Core.Browse.FolderSortColumn BrowseSortColumn { get; set; }
    public bool BrowseSortDescending { get; set; }

    /// <summary>Details or icon view of the folder list: one choice for every folder.</summary>
    public Core.Browse.FolderViewMode BrowseViewMode { get; set; }

    /// <summary>Widths of the folder list's Date modified, Type and Size columns (points).</summary>
    public double BrowseModifiedWidth { get; set; } = 140;
    public double BrowseTypeWidth { get; set; } = 120;
    public double BrowseSizeWidth { get; set; } = 90;

    /// <summary>Extensions "Open with Grepdesk" registers for, or null for the defaults.</summary>
    public List<string>? OpenWithFileTypes { get; set; }

    /// <summary>Closing the last window leaves Grepdesk in the tray, with <see cref="SearchHotkey"/> bringing up search.</summary>
    public bool KeepInBackground { get; set; }

    /// <summary>One of <see cref="Core.HotkeyGesture.Choices"/>, or null for the default.</summary>
    public string? SearchHotkey { get; set; }

    /// <summary>Save the name index, so search works right after a restart.</summary>
    public bool RememberIndex { get; set; } = true;

    /// <summary>The saved index came from "Scan whole PC", not from chosen folders.</summary>
    public bool SavedIndexIsWholePc { get; set; }

    /// <summary>Off until the user turns it on: the check contacts GitHub.</summary>
    public bool CheckForUpdates { get; set; }

    public DateTime? LastUpdateCheck { get; set; }

    /// <summary>The newest release seen, kept so the notice survives restarts between checks.</summary>
    public string? AvailableUpdateVersion { get; set; }
    public string? AvailableUpdateUrl { get; set; }

    public static AppSettings Current { get; } = Load();

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new();
        }
        catch { /* corrupt file: fall back to defaults rather than failing startup */ }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch { /* read-only profile etc.: the setting still applies for this session */ }
    }
}
