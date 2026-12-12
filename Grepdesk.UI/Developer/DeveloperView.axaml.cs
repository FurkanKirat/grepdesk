using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Grepdesk.Core;
using Grepdesk.Core.Archive;
using Grepdesk.Core.Developer;
using Grepdesk.Core.Editor;
using Grepdesk.Core.Jobs;
using Grepdesk.UI.Helpers;
using Grepdesk.UI.Jobs;

namespace Grepdesk.UI.Developer;

public partial class DeveloperView : UserControl
{
    private static LocalizationService Loc => LocalizationService.Instance;
    private static AppSettings Settings => AppSettings.Current;

    private readonly ObservableCollection<RepoRow> _visibleRepos = [];
    private readonly List<RepoRow> _allRepos = [];
    private readonly ObservableCollection<LocalProjectRow> _visibleLocal = [];
    private readonly List<LocalProjectRow> _allLocal = [];
    private readonly ObservableCollection<PortRow> _visiblePorts = [];
    private readonly List<PortRow> _allPorts = [];
    private readonly ObservableCollection<LockRow> _lockRows = [];
    private readonly IDevSystemInspector _inspector = PlatformShellFactory.CreateDevSystemInspector();
    private CancellationTokenSource _scanCts = new();
    private CancellationTokenSource _enrichCts = new();
    private CancellationTokenSource _localScanCts = new();
    private CancellationTokenSource _localEnrichCts = new();
    private CancellationTokenSource _portsCts = new();
    private CancellationTokenSource _locksCts = new();

    private List<string>? _roots;
    private List<string>? _localRoots;
    private bool _hasScanned;
    private bool _isScanning;
    private bool _localHasScanned;
    private bool _localIsScanning;
    private bool _portsLoaded;
    private bool _updatingControls;
    private string? _gitExePath;
    private Func<string>? _statusMessage;

    public IPlatformShell? Shell { get; set; }
    public IReadOnlyList<AvailableEditor> Editors { get; set; } = [];
    public Func<string?>? CurrentBrowseFolderProvider { get; set; }
    public TextBlock StatusLine => StatusText;

    public event Action<string>? OpenInFilesRequested;

    public DeveloperView()
    {
        InitializeComponent();

        ReposList.ItemsSource = _visibleRepos;
        ReposList.AddHandler(Button.ClickEvent, OnRepoActionButtonClick, RoutingStrategies.Bubble);
        ReposList.DoubleTapped += OnReposDoubleTapped;
        ReposList.PointerReleased += OnReposRightClick;

        UseCurrentFolderButton.Click += async (_, _) => await UseCurrentFolderAsync();
        ChooseFolderButton.Click += async (_, _) => await ChooseFoldersAsync();
        ScanAllButton.Click += async (_, _) => await ScanEntirePcAsync();
        RefreshButton.Click += async (_, _) => await ScanAsync();
        FetchAllButton.Click += async (_, _) => await FetchAllAsync();
        CleanAllArtifactsButton.Click += async (_, _) => await CleanAllArtifactsAsync();

        RepoSearchBox.TextChanged += (_, _) => ApplyFilterAndSort();
        RepoFilterChips.SelectionChanged += (_, _) => { if (!_updatingControls) ApplyFilterAndSort(); };
        RepoSortBox.SelectionChanged += (_, _) => { if (!_updatingControls) ApplyFilterAndSort(); };

        RepositoriesTabButton.Click += (_, _) => ShowRepositoriesTab();
        LocalProjectsTabButton.Click += (_, _) => _ = ShowLocalProjectsTabAsync();
        PortsLocksTabButton.Click += (_, _) => _ = ShowPortsLocksTabAsync();

        LocalProjectsList.ItemsSource = _visibleLocal;
        LocalProjectsList.AddHandler(Button.ClickEvent, OnLocalActionButtonClick, RoutingStrategies.Bubble);
        LocalProjectsList.DoubleTapped += OnLocalDoubleTapped;
        LocalProjectsList.PointerReleased += OnLocalRightClick;
        LocalUseCurrentFolderButton.Click += async (_, _) => await LocalUseCurrentFolderAsync();
        LocalChooseFolderButton.Click += async (_, _) => await LocalChooseFoldersAsync();
        LocalScanAllButton.Click += async (_, _) => await LocalScanEntirePcAsync();
        LocalRefreshButton.Click += async (_, _) => await ScanLocalProjectsAsync();
        LocalCleanAllArtifactsButton.Click += async (_, _) => await CleanAllLocalArtifactsAsync();
        LocalSearchBox.TextChanged += (_, _) => ApplyLocalFilterAndSort();
        LocalFilterChips.SelectionChanged += (_, _) => { if (!_updatingControls) ApplyLocalFilterAndSort(); };
        LocalSortBox.SelectionChanged += (_, _) => { if (!_updatingControls) ApplyLocalFilterAndSort(); };

        PortsList.ItemsSource = _visiblePorts;
        PortsList.AddHandler(Button.ClickEvent, OnPortActionButtonClick, RoutingStrategies.Bubble);
        PortSearchBox.TextChanged += (_, _) => ApplyPortFilter();
        PortProtocolBox.SelectionChanged += (_, _) => { if (!_updatingControls) ApplyPortFilter(); };
        RefreshPortsButton.Click += async (_, _) => await LoadPortsAsync();

        LocksList.ItemsSource = _lockRows;
        LocksList.AddHandler(Button.ClickEvent, OnLockActionButtonClick, RoutingStrategies.Bubble);
        ChooseLockFileButton.Click += async (_, _) => await ChooseLockFileAsync();
        ChooseLockFolderButton.Click += async (_, _) => await ChooseLockFolderAsync();
        CheckLocksButton.Click += async (_, _) => await CheckLocksAsync();
        LockPathBox.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await CheckLocksAsync(); };

        if (Settings.DeveloperRepoRoots.Count > 0)
            _roots = Settings.DeveloperRepoRoots.Where(Directory.Exists).ToList();
        if (Settings.DeveloperLocalProjectRoots.Count > 0)
            _localRoots = Settings.DeveloperLocalProjectRoots.Where(Directory.Exists).ToList();

        ApplyLanguage();
    }

    public async Task OnShownAsync()
    {
        _gitExePath ??= await Task.Run(() => Shell?.FindExecutableOnPath("git"));
        if (!_hasScanned && !_isScanning)
        {
            if (_roots is null or { Count: 0 })
            {
                if (CurrentBrowseFolderProvider?.Invoke() is { } cur && Directory.Exists(cur))
                    _roots = [cur];
                else
                {
                    var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (Directory.Exists(profile))
                        _roots = [profile];
                }
                UpdateScopeText();
            }

            if (_roots is { Count: > 0 })
                await ScanAsync();
        }
    }

    public void FocusSearch()
    {
        if (LocalProjectsPanel.IsVisible)
        {
            LocalSearchBox.Focus();
            LocalSearchBox.SelectAll();
            return;
        }
        if (PortsLocksPanel.IsVisible)
        {
            PortSearchBox.Focus();
            PortSearchBox.SelectAll();
            return;
        }
        RepoSearchBox.Focus();
        RepoSearchBox.SelectAll();
    }

    public async Task ReloadAsync()
    {
        if (LocalProjectsPanel.IsVisible)
        {
            await ScanLocalProjectsAsync();
            return;
        }
        if (PortsLocksPanel.IsVisible)
        {
            await LoadPortsAsync();
            if (!string.IsNullOrWhiteSpace(LockPathBox.Text))
                await CheckLocksAsync();
            return;
        }
        await ScanAsync();
    }

    public async Task InspectFileLocksAsync(string path)
    {
        await ShowPortsLocksTabAsync();
        LockPathBox.Text = path;
        await CheckLocksAsync();
    }

    public void ApplyLanguage()
    {
        _updatingControls = true;
        try
        {
            TitleText.Text = Loc.Get("DevTab");
            SubtitleText.Text = Loc.Get("DevSubtitle");
            RepositoriesTabButton.Content = Loc.Get("DevRepositoriesTab");
            LocalProjectsTabButton.Content = Loc.Get("DevLocalProjectsTab");
            PortsLocksTabButton.Content = Loc.Get("DevPortsLocksTab");
            ScopeLabel.Text = Loc.Get("ScopeLabel");
            UseCurrentFolderButton.Content = Loc.Get("UseCurrentFolder");
            ChooseFolderButton.Content = Loc.Get("ChooseFolder");
            ScanAllButton.Content = Loc.Get("ScanAllPc");
            RefreshButton.Content = Loc.Get("DevRefresh");
            FetchAllButton.Content = Loc.Get("DevFetchAll");
            RepoSearchBox.Watermark = Loc.Get("DevRepoSearchWatermark");
            SortLabel.Text = Loc.Get("SortLabel");

            var chipIndex = Math.Max(0, RepoFilterChips.SelectedIndex);
            RepoFilterChips.ItemsSource = new[]
            {
                Loc.Get("DevFilterAll"),
                Loc.Get("DevFilterDirty"),
                Loc.Get("DevFilterArtifacts"),
            };
            RepoFilterChips.SelectedIndex = chipIndex;

            var sortIndex = Math.Max(0, RepoSortBox.SelectedIndex);
            RepoSortBox.ItemsSource = new[]
            {
                Loc.Get("DevSortActivity"),
                Loc.Get("DevSortName"),
                Loc.Get("DevSortArtifacts"),
                Loc.Get("DevSortSize"),
            };
            RepoSortBox.SelectedIndex = sortIndex;

            UpdateScopeText();
            UpdateCleanAllButton();

            foreach (var row in _allRepos)
                row.RefreshLabels();

            // Local Projects tab
            LocalProjectsNoticeText.Text = Loc.Get("DevLocalProjectsNotice");
            LocalScopeLabel.Text = Loc.Get("ScopeLabel");
            LocalUseCurrentFolderButton.Content = Loc.Get("UseCurrentFolder");
            LocalChooseFolderButton.Content = Loc.Get("ChooseFolder");
            LocalScanAllButton.Content = Loc.Get("ScanAllPc");
            LocalRefreshButton.Content = Loc.Get("DevRefresh");
            LocalSearchBox.Watermark = Loc.Get("DevLocalSearchWatermark");
            LocalSortLabel.Text = Loc.Get("SortLabel");

            var localChipIdx = Math.Max(0, LocalFilterChips.SelectedIndex);
            LocalFilterChips.ItemsSource = new[]
            {
                Loc.Get("DevFilterAll"),
                Loc.Get("DevFilterArtifacts"),
            };
            LocalFilterChips.SelectedIndex = localChipIdx;

            var localSortIdx = Math.Max(0, LocalSortBox.SelectedIndex);
            LocalSortBox.ItemsSource = new[]
            {
                Loc.Get("DevSortOldest"),
                Loc.Get("DevSortActivity"),
                Loc.Get("DevSortName"),
                Loc.Get("DevSortArtifacts"),
                Loc.Get("DevSortSize"),
            };
            LocalSortBox.SelectedIndex = localSortIdx;

            UpdateLocalScopeText();
            UpdateLocalCleanAllButton();
            foreach (var row in _allLocal)
                row.RefreshLabels();

            PortsSectionTitle.Text = Loc.Get("DevPortsSectionTitle");
            LocksSectionTitle.Text = Loc.Get("DevLocksSectionTitle");
            PortSearchBox.Watermark = Loc.Get("DevPortSearchWatermark");
            RefreshPortsButton.Content = Loc.Get("DevRefresh");
            LockPathBox.Watermark = Loc.Get("DevLockPathWatermark");
            ChooseLockFileButton.Content = Loc.Get("DevChooseFile");
            ChooseLockFolderButton.Content = Loc.Get("ChooseFolder");
            CheckLocksButton.Content = Loc.Get("DevCheckLocks");
            LocksHintText.Text = _inspector.SupportsFileLocks
                ? Loc.Get("DevLocksHint")
                : Loc.Get("DevLocksUnsupported");

            var protoIndex = Math.Max(0, PortProtocolBox.SelectedIndex);
            PortProtocolBox.ItemsSource = new[]
            {
                Loc.Get("DevFilterAll"),
                "TCP",
                "UDP",
            };
            PortProtocolBox.SelectedIndex = protoIndex;

            foreach (var row in _allPorts)
                row.RefreshLabels();
            foreach (var row in _lockRows)
                row.RefreshLabels();

            if (_statusMessage is not null)
                StatusText.Text = _statusMessage();
        }
        finally
        {
            _updatingControls = false;
        }
    }

    private void ShowRepositoriesTab()
    {
        RepositoriesPanel.IsVisible = true;
        LocalProjectsPanel.IsVisible = false;
        PortsLocksPanel.IsVisible = false;
        RepositoriesTabButton.Classes.Set("active", true);
        LocalProjectsTabButton.Classes.Set("active", false);
        PortsLocksTabButton.Classes.Set("active", false);
    }

    private async Task ShowLocalProjectsTabAsync()
    {
        RepositoriesPanel.IsVisible = false;
        LocalProjectsPanel.IsVisible = true;
        PortsLocksPanel.IsVisible = false;
        RepositoriesTabButton.Classes.Set("active", false);
        LocalProjectsTabButton.Classes.Set("active", true);
        PortsLocksTabButton.Classes.Set("active", false);

        if (!_localHasScanned && !_localIsScanning)
        {
            if (_localRoots is null or { Count: 0 })
            {
                if (_roots is { Count: > 0 })
                    _localRoots = _roots.ToList();
                else if (CurrentBrowseFolderProvider?.Invoke() is { } cur && Directory.Exists(cur))
                    _localRoots = [cur];
                else
                {
                    var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (Directory.Exists(profile))
                        _localRoots = [profile];
                }
                UpdateLocalScopeText();
            }

            if (_localRoots is { Count: > 0 })
                await ScanLocalProjectsAsync();
        }
    }

    private async Task ShowPortsLocksTabAsync()
    {
        RepositoriesPanel.IsVisible = false;
        LocalProjectsPanel.IsVisible = false;
        PortsLocksPanel.IsVisible = true;
        RepositoriesTabButton.Classes.Set("active", false);
        LocalProjectsTabButton.Classes.Set("active", false);
        PortsLocksTabButton.Classes.Set("active", true);

        if (!_portsLoaded)
            await LoadPortsAsync();
    }

    private void SetStatus(Func<string> message)
    {
        _statusMessage = message;
        StatusText.Text = message();
    }

    private void UpdateScopeText()
    {
        ScopeText.Text = _roots is null
            ? Loc.Get("ScopeEntirePc")
            : _roots.Count == 0
                ? Loc.Get("NotSelected")
                : string.Join(";  ", _roots);
    }

    private async Task UseCurrentFolderAsync()
    {
        if (CurrentBrowseFolderProvider?.Invoke() is not { } folder || !Directory.Exists(folder))
            return;

        _roots = [folder];
        Settings.DeveloperRepoRoots = _roots.ToList();
        Settings.Save();
        UpdateScopeText();
        await ScanAsync();
    }

    private async Task ChooseFoldersAsync()
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;

        var paths = await FolderPickerHelper.PickFoldersAsync(
            provider,
            Loc.Get("ChooseFolderDialogTitle"),
            allowMultiple: true,
            preferredStart: _roots?.FirstOrDefault(),
            currentBrowseFolder: CurrentBrowseFolderProvider?.Invoke());

        if (paths.Count == 0) return;

        _roots = paths;
        Settings.DeveloperRepoRoots = _roots.ToList();
        Settings.Save();
        UpdateScopeText();
        await ScanAsync();
    }

    private async Task ScanEntirePcAsync()
    {
        _roots = null;
        Settings.DeveloperRepoRoots = [];
        Settings.Save();
        UpdateScopeText();
        await ScanAsync();
    }

    private async Task ScanAsync()
    {
        _scanCts.Cancel();
        _enrichCts.Cancel();
        _scanCts = new CancellationTokenSource();
        _enrichCts = new CancellationTokenSource();

        var scanToken = _scanCts.Token;
        var enrichToken = _enrichCts.Token;

        _isScanning = true;
        _hasScanned = true;
        RefreshButton.IsEnabled = false;
        FetchAllButton.IsEnabled = false;
        _allRepos.Clear();
        _visibleRepos.Clear();
        UpdateCleanAllButton();

        SetStatus(() => Loc.Get("DevScanningRepos"));

        try
        {
            _gitExePath ??= await Task.Run(() => Shell?.FindExecutableOnPath("git"), scanToken);

            var scanRoots = _roots ?? DriveInfo.GetDrives()
                .Where(d => d.IsReady)
                .Select(d => d.RootDirectory.FullName)
                .ToList();

            var found = await Task.Run(() =>
            {
                long lastTick = 0;
                return GitRepoScanner.Scan(scanRoots, dir =>
                {
                    var now = Environment.TickCount64;
                    if (now - Volatile.Read(ref lastTick) < 120) return;
                    Volatile.Write(ref lastTick, now);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!scanToken.IsCancellationRequested)
                            SetStatus(() => Loc.Get("DevScanningPath", dir));
                    });
                }, scanToken);
            }, scanToken);

            if (scanToken.IsCancellationRequested) return;

            var preferredEditor = Editors.FirstOrDefault(e => e.TargetKind == EditorTargetKind.Directory);
            foreach (var repo in found)
                _allRepos.Add(new RepoRow(repo, preferredEditor));

            ApplyFilterAndSort();
            SetStatus(() => Loc.Get("DevReposFound", _allRepos.Count));

            _ = EnrichRepositoriesAsync(_allRepos.ToList(), enrichToken);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another scan
        }
        finally
        {
            _isScanning = false;
            RefreshButton.IsEnabled = true;
            FetchAllButton.IsEnabled = _allRepos.Count > 0 && _gitExePath is not null;
        }
    }

    private async Task EnrichRepositoriesAsync(List<RepoRow> rows, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount, 2, 6));
        var tasks = rows.Select(async row =>
        {
            await gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var statusTask = GitStatusProbe.ReadStatusAsync(row.Info.RootPath, _gitExePath, ct);
                var sizeTask = Task.Run(() => GitRepoScanner.MeasureRepositorySizes(row.Info.RootPath, row.Info.ProjectKinds, ct), ct);
                await Task.WhenAll(statusTask, sizeTask);

                if (ct.IsCancellationRequested) return;

                var status = statusTask.Result;
                var (totalBytes, artifacts) = sizeTask.Result;
                var artifactBytes = artifacts.Sum(a => a.SizeBytes);

                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    row.UpdateEnrichment(status, totalBytes, artifactBytes, artifacts);
                    UpdateCleanAllButton();
                    if (RepoFilterChips.SelectedIndex > 0 || RepoSortBox.SelectedIndex >= 2)
                        ApplyFilterAndSort();
                });
            }
            catch (OperationCanceledException) { }
            catch { /* keep partial info */ }
            finally
            {
                gate.Release();
            }
        });

        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) { }
    }

    private void ApplyFilterAndSort()
    {
        var query = RepoSearchBox.Text?.Trim() ?? "";
        var filterMode = RepoFilterChips.SelectedIndex; // 0=All, 1=Dirty, 2=Has Artifacts
        var sortMode = RepoSortBox.SelectedIndex;     // 0=Activity, 1=Name, 2=Artifacts, 3=Size

        IEnumerable<RepoRow> items = _allRepos;

        if (!string.IsNullOrEmpty(query))
        {
            items = items.Where(r =>
                r.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.RootPath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.Branch.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.KindsText.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        if (filterMode == 1)
            items = items.Where(r => r.Info.Status?.IsDirty == true);
        else if (filterMode == 2)
            items = items.Where(r => r.HasArtifacts);

        items = sortMode switch
        {
            1 => items.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            2 => items.OrderByDescending(r => r.Info.ArtifactSizeBytes).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            3 => items.OrderByDescending(r => r.Info.TotalSizeBytes).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            _ => items.OrderByDescending(r => r.Info.LastActivityUtc).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
        };

        _visibleRepos.Clear();
        foreach (var item in items)
            _visibleRepos.Add(item);
    }

    private void UpdateCleanAllButton()
    {
        var totalArtifacts = _allRepos.Sum(r => r.Info.ArtifactSizeBytes);
        CleanAllArtifactsButton.IsVisible = totalArtifacts > 0;
        if (totalArtifacts > 0)
            CleanAllArtifactsButton.Content = Loc.Get("DevCleanAllArtifacts", Format.Size(totalArtifacts));
    }

    private async void OnRepoActionButtonClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { Tag: string action } btn) return;
        if (btn.DataContext is not RepoRow row) return;
        e.Handled = true;

        await ExecuteRepoActionAsync(row, action);
    }

    private void OnReposDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        if (ReposList.SelectedItem is RepoRow row)
            OpenInFilesRequested?.Invoke(row.RootPath);
    }

    private void OnReposRightClick(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right) return;
        var row = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as RepoRow
                  ?? (e.Source as Control)?.DataContext as RepoRow;
        if (row is null) return;

        ReposList.SelectedItem = row;
        var items = new List<Control>();

        var filesItem = new MenuItem { Header = Loc.Get("DevActionFiles") };
        filesItem.Click += (_, _) => OpenInFilesRequested?.Invoke(row.RootPath);
        items.Add(filesItem);

        var terminalItem = new MenuItem { Header = Loc.Get("ContextMenuOpenInTerminal") };
        terminalItem.Click += (_, _) => _ = ExecuteRepoActionAsync(row, "terminal");
        items.Add(terminalItem);

        if (row.HasEditor)
        {
            var editorItem = new MenuItem { Header = row.Editor!.Header };
            editorItem.Click += (_, _) => _ = ExecuteRepoActionAsync(row, "editor");
            items.Add(editorItem);
        }

        if (row.HasWebUrl)
        {
            var webItem = new MenuItem { Header = Loc.Get("DevActionOpenRemote") };
            webItem.Click += (_, _) => _ = ExecuteRepoActionAsync(row, "web");
            items.Add(webItem);
        }

        items.Add(new Separator());

        if (_gitExePath is not null)
        {
            var fetchItem = new MenuItem { Header = Loc.Get("DevActionFetch") };
            fetchItem.Click += async (_, _) => await FetchSingleAsync(row);
            items.Add(fetchItem);
        }

        var cleanZipItem = new MenuItem { Header = Loc.Get("DevActionCleanZip") };
        cleanZipItem.Click += (_, _) => _ = ExecuteRepoActionAsync(row, "cleanzip");
        items.Add(cleanZipItem);

        if (row.HasArtifacts)
        {
            var cleanItem = new MenuItem { Header = Loc.Get("DevActionCleanArtifacts") };
            cleanItem.Click += (_, _) => _ = ExecuteRepoActionAsync(row, "clean");
            items.Add(cleanItem);
        }

        items.Add(new Separator());
        var copyPathItem = new MenuItem { Header = Loc.Get("ContextMenuCopyPath") };
        copyPathItem.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
            {
                await cb.SetTextAsync(row.RootPath);
                SetStatus(() => Loc.Get("PathCopied"));
            }
        };
        items.Add(copyPathItem);

        new ContextMenu { ItemsSource = items }.Open(ReposList);
    }

    private async Task ExecuteRepoActionAsync(RepoRow row, string action)
    {
        switch (action)
        {
            case "files":
                OpenInFilesRequested?.Invoke(row.RootPath);
                break;
            case "terminal":
                ReportShell(Shell?.OpenInTerminal(row.RootPath), "TerminalOpenFailed");
                break;
            case "editor":
                if (row.Editor is not null)
                    ReportShell(Shell?.OpenInEditor(row.Editor, row.RootPath), "EditorOpenFailed", row.Editor.Header);
                break;
            case "web":
                if (row.Info.WebUrl is not null)
                    ReportShell(Shell?.OpenPath(row.Info.WebUrl), "FileOpenFailed");
                break;
            case "clean":
                await CleanSingleRepoArtifactsAsync(row);
                break;
            case "cleanzip":
                await CreateCleanZipAsync(row);
                break;
        }
    }

    private async Task FetchSingleAsync(RepoRow row)
    {
        if (_gitExePath is null) return;
        SetStatus(() => Loc.Get("DevFetchingRepo", row.Name));
        var (ok, output) = await GitStatusProbe.FetchAsync(row.RootPath, _gitExePath);
        var status = await GitStatusProbe.ReadStatusAsync(row.RootPath, _gitExePath);
        row.UpdateStatus(status);
        SetStatus(() => ok
            ? Loc.Get("DevFetchDone", row.Name)
            : Loc.Get("DevFetchFailed", row.Name, output));
    }

    private async Task FetchAllAsync()
    {
        if (_gitExePath is null || _allRepos.Count == 0) return;
        FetchAllButton.IsEnabled = false;
        try
        {
            var done = 0;
            var total = _allRepos.Count;
            foreach (var row in _allRepos.ToList())
            {
                SetStatus(() => Loc.Get("DevFetchingProgress", done, total, row.Name));
                await GitStatusProbe.FetchAsync(row.RootPath, _gitExePath);
                var status = await GitStatusProbe.ReadStatusAsync(row.RootPath, _gitExePath);
                row.UpdateStatus(status);
                done++;
            }
            SetStatus(() => Loc.Get("DevFetchAllDone", total));
        }
        finally
        {
            FetchAllButton.IsEnabled = _allRepos.Count > 0 && _gitExePath is not null;
        }
    }

    private async Task CleanSingleRepoArtifactsAsync(RepoRow row)
    {
        if (row.Info.Artifacts is not { Count: > 0 } artifacts) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var detail = string.Join(", ", artifacts.Select(a => $"{a.Name} ({Format.Size(a.SizeBytes)})"));
        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            Loc.Get("DevCleanConfirmTitle"),
            Loc.Get("DevCleanConfirmMessage", row.Name, Format.Size(row.Info.ArtifactSizeBytes)),
            detail,
            Loc.Get("DevCleanConfirmButton"),
            Loc.Get("JobCancel"));

        if (!confirmed) return;

        var (freed, skipped) = await Task.Run(() =>
        {
            var bytes = GitRepoScanner.CleanArtifacts(artifacts, CancellationToken.None, out var s);
            return (bytes, s);
        });

        var (newTotal, newArtifacts) = await Task.Run(() =>
            GitRepoScanner.MeasureRepositorySizes(row.RootPath, row.Info.ProjectKinds));
        row.UpdateSizes(newTotal, newArtifacts.Sum(a => a.SizeBytes), newArtifacts);
        UpdateCleanAllButton();
        ApplyFilterAndSort();

        SetStatus(() => skipped > 0
            ? Loc.Get("DevCleanResultWithSkipped", Format.Size(freed), skipped)
            : Loc.Get("DevCleanResult", Format.Size(freed)));
    }

    private async Task CleanAllArtifactsAsync()
    {
        var targets = _allRepos.Where(r => r.HasArtifacts && r.Info.Artifacts is { Count: > 0 }).ToList();
        if (targets.Count == 0) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var totalBytes = targets.Sum(r => r.Info.ArtifactSizeBytes);
        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            Loc.Get("DevCleanAllConfirmTitle"),
            Loc.Get("DevCleanAllConfirmMessage", targets.Count, Format.Size(totalBytes)),
            string.Join(", ", targets.Take(6).Select(r => r.Name)) + (targets.Count > 6 ? "…" : ""),
            Loc.Get("DevCleanConfirmButton"),
            Loc.Get("JobCancel"));

        if (!confirmed) return;

        long totalFreed = 0;
        var totalSkipped = 0;
        foreach (var row in targets)
        {
            var artifacts = row.Info.Artifacts!;
            var (freed, skipped) = await Task.Run(() =>
            {
                var b = GitRepoScanner.CleanArtifacts(artifacts, CancellationToken.None, out var s);
                return (b, s);
            });
            totalFreed += freed;
            totalSkipped += skipped;

            var (newTotal, newArtifacts) = await Task.Run(() =>
                GitRepoScanner.MeasureRepositorySizes(row.RootPath, row.Info.ProjectKinds));
            row.UpdateSizes(newTotal, newArtifacts.Sum(a => a.SizeBytes), newArtifacts);
        }

        UpdateCleanAllButton();
        ApplyFilterAndSort();

        SetStatus(() => totalSkipped > 0
            ? Loc.Get("DevCleanResultWithSkipped", Format.Size(totalFreed), totalSkipped)
            : Loc.Get("DevCleanResult", Format.Size(totalFreed)));
    }

    private async Task CreateCleanZipAsync(RepoRow row)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(row.RootPath)) ?? row.RootPath;
        var baseZip = Path.Combine(parent, $"{row.Name}-clean.zip");
        var archivePath = File.Exists(baseZip) || Directory.Exists(baseZip)
            ? ConflictPolicy.NextFreePath(baseZip)
            : baseZip;

        SetStatus(() => Loc.Get("DevCleanZipRunning", row.Name));

        try
        {
            var ctx = new JobContext(new SkipConflicts(), CancellationToken.None);
            var driveKind = PlatformShellFactory.CreateDriveKindProvider().GetKind(archivePath);
            var workers = WorkerPolicy.Compression(driveKind);

            await Task.Run(() => ZipCompressor.CompressAsync(
                [row.RootPath],
                archivePath,
                CompressionLevel.Optimal,
                ctx,
                workers,
                GitRepoScanner.ShouldExcludeFromCleanZip));

            var size = File.Exists(archivePath) ? new FileInfo(archivePath).Length : 0;
            SetStatus(() => Loc.Get("DevCleanZipDone", Path.GetFileName(archivePath), Format.Size(size)));
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "DeveloperView.CreateCleanZipAsync");
            SetStatus(() => Loc.Get("DevCleanZipFailed", ex.Message));
        }
    }

    // =====================================================================
    // Local Projects (Non-Git Heuristic)
    // =====================================================================

    private void UpdateLocalScopeText()
    {
        LocalScopeText.Text = _localRoots is null
            ? Loc.Get("ScopeEntirePc")
            : _localRoots.Count == 0
                ? Loc.Get("NotSelected")
                : string.Join(";  ", _localRoots);
    }

    private async Task LocalUseCurrentFolderAsync()
    {
        if (CurrentBrowseFolderProvider?.Invoke() is not { } folder || !Directory.Exists(folder))
            return;

        _localRoots = [folder];
        Settings.DeveloperLocalProjectRoots = _localRoots.ToList();
        Settings.Save();
        UpdateLocalScopeText();
        await ScanLocalProjectsAsync();
    }

    private async Task LocalChooseFoldersAsync()
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;

        var paths = await FolderPickerHelper.PickFoldersAsync(
            provider,
            Loc.Get("ChooseFolderDialogTitle"),
            allowMultiple: true,
            preferredStart: _localRoots?.FirstOrDefault(),
            currentBrowseFolder: CurrentBrowseFolderProvider?.Invoke());

        if (paths.Count == 0) return;

        _localRoots = paths;
        Settings.DeveloperLocalProjectRoots = _localRoots.ToList();
        Settings.Save();
        UpdateLocalScopeText();
        await ScanLocalProjectsAsync();
    }

    private async Task LocalScanEntirePcAsync()
    {
        _localRoots = null;
        Settings.DeveloperLocalProjectRoots = [];
        Settings.Save();
        UpdateLocalScopeText();
        await ScanLocalProjectsAsync();
    }

    private async Task ScanLocalProjectsAsync()
    {
        _localScanCts.Cancel();
        _localEnrichCts.Cancel();
        _localScanCts = new CancellationTokenSource();
        _localEnrichCts = new CancellationTokenSource();

        var scanToken = _localScanCts.Token;
        var enrichToken = _localEnrichCts.Token;

        _localIsScanning = true;
        _localHasScanned = true;
        LocalRefreshButton.IsEnabled = false;
        _allLocal.Clear();
        _visibleLocal.Clear();
        UpdateLocalCleanAllButton();

        SetStatus(() => Loc.Get("DevScanningLocalProjects"));

        try
        {
            var scanRoots = _localRoots ?? DriveInfo.GetDrives()
                .Where(d => d.IsReady)
                .Select(d => d.RootDirectory.FullName)
                .ToList();

            var found = await Task.Run(() =>
            {
                long lastTick = 0;
                return LocalProjectScanner.Scan(scanRoots, dir =>
                {
                    var now = Environment.TickCount64;
                    if (now - Volatile.Read(ref lastTick) < 120) return;
                    Volatile.Write(ref lastTick, now);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!scanToken.IsCancellationRequested)
                            SetStatus(() => Loc.Get("DevScanningPath", dir));
                    });
                }, scanToken);
            }, scanToken);

            if (scanToken.IsCancellationRequested) return;

            var preferredEditor = Editors.FirstOrDefault(e => e.TargetKind == EditorTargetKind.Directory);
            foreach (var project in found)
                _allLocal.Add(new LocalProjectRow(project, preferredEditor));

            ApplyLocalFilterAndSort();
            SetStatus(() => Loc.Get("DevLocalProjectsFound", _allLocal.Count));

            _ = EnrichLocalProjectsAsync(_allLocal.ToList(), enrichToken);
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        finally
        {
            _localIsScanning = false;
            LocalRefreshButton.IsEnabled = true;
        }
    }

    private async Task EnrichLocalProjectsAsync(List<LocalProjectRow> rows, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount, 2, 6));
        var tasks = rows.Select(async row =>
        {
            await gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var (totalBytes, artifacts) = await Task.Run(
                    () => GitRepoScanner.MeasureRepositorySizes(row.Info.RootPath, row.Info.ProjectKinds, ct),
                    ct);
                if (ct.IsCancellationRequested) return;

                var artifactBytes = artifacts.Sum(a => a.SizeBytes);
                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    row.UpdateSizes(totalBytes, artifactBytes, artifacts);
                    UpdateLocalCleanAllButton();
                    if (LocalFilterChips.SelectedIndex > 0 || LocalSortBox.SelectedIndex >= 3)
                        ApplyLocalFilterAndSort();
                });
            }
            catch (OperationCanceledException) { }
            catch { /* keep partial info */ }
            finally
            {
                gate.Release();
            }
        });

        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) { }
    }

    private void ApplyLocalFilterAndSort()
    {
        var query = LocalSearchBox.Text?.Trim() ?? "";
        var filterMode = LocalFilterChips.SelectedIndex; // 0=All, 1=Has Artifacts
        var sortMode = LocalSortBox.SelectedIndex;     // 0=Oldest, 1=Activity, 2=Name, 3=Artifacts, 4=Size

        IEnumerable<LocalProjectRow> items = _allLocal;

        if (!string.IsNullOrEmpty(query))
        {
            items = items.Where(r =>
                r.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.RootPath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.KindsText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.MarkerSummary.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        if (filterMode == 1)
            items = items.Where(r => r.HasArtifacts);

        items = sortMode switch
        {
            1 => items.OrderByDescending(r => r.Info.LastActivityUtc).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            2 => items.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            3 => items.OrderByDescending(r => r.Info.ArtifactSizeBytes).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            4 => items.OrderByDescending(r => r.Info.TotalSizeBytes).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            _ => items.OrderBy(r => r.Info.LastActivityUtc).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
        };

        _visibleLocal.Clear();
        foreach (var item in items)
            _visibleLocal.Add(item);
    }

    private void UpdateLocalCleanAllButton()
    {
        var totalArtifacts = _allLocal.Sum(r => r.Info.ArtifactSizeBytes);
        LocalCleanAllArtifactsButton.IsVisible = totalArtifacts > 0;
        if (totalArtifacts > 0)
            LocalCleanAllArtifactsButton.Content = Loc.Get("DevCleanAllArtifacts", Format.Size(totalArtifacts));
    }

    private async void OnLocalActionButtonClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { Tag: string action } btn) return;
        if (btn.DataContext is not LocalProjectRow row) return;
        e.Handled = true;

        switch (action)
        {
            case "files":
                OpenInFilesRequested?.Invoke(row.RootPath);
                break;
            case "terminal":
                ReportShell(Shell?.OpenInTerminal(row.RootPath), "TerminalOpenFailed");
                break;
            case "editor":
                if (row.Editor is not null)
                    ReportShell(Shell?.OpenInEditor(row.Editor, row.RootPath), "EditorOpenFailed", row.Editor.Header);
                break;
            case "clean":
                await CleanSingleLocalArtifactsAsync(row);
                break;
            case "cleanzip":
                await CreateCleanZipForPathAsync(row.RootPath, row.Name);
                break;
        }
    }

    private void OnLocalDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        if (LocalProjectsList.SelectedItem is LocalProjectRow row)
            OpenInFilesRequested?.Invoke(row.RootPath);
    }

    private void OnLocalRightClick(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right) return;
        var row = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as LocalProjectRow
                  ?? (e.Source as Control)?.DataContext as LocalProjectRow;
        if (row is null) return;

        LocalProjectsList.SelectedItem = row;
        var items = new List<Control>();

        var filesItem = new MenuItem { Header = Loc.Get("DevActionFiles") };
        filesItem.Click += (_, _) => OpenInFilesRequested?.Invoke(row.RootPath);
        items.Add(filesItem);

        var terminalItem = new MenuItem { Header = Loc.Get("ContextMenuOpenInTerminal") };
        terminalItem.Click += (_, _) => ReportShell(Shell?.OpenInTerminal(row.RootPath), "TerminalOpenFailed");
        items.Add(terminalItem);

        if (row.HasEditor)
        {
            var editorItem = new MenuItem { Header = row.Editor!.Header };
            editorItem.Click += (_, _) => ReportShell(Shell?.OpenInEditor(row.Editor, row.RootPath), "EditorOpenFailed", row.Editor.Header);
            items.Add(editorItem);
        }

        items.Add(new Separator());

        var cleanZipItem = new MenuItem { Header = Loc.Get("DevActionCleanZip") };
        cleanZipItem.Click += async (_, _) => await CreateCleanZipForPathAsync(row.RootPath, row.Name);
        items.Add(cleanZipItem);

        if (row.HasArtifacts)
        {
            var cleanItem = new MenuItem { Header = Loc.Get("DevActionCleanArtifacts") };
            cleanItem.Click += async (_, _) => await CleanSingleLocalArtifactsAsync(row);
            items.Add(cleanItem);
        }

        items.Add(new Separator());
        var copyPathItem = new MenuItem { Header = Loc.Get("ContextMenuCopyPath") };
        copyPathItem.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
            {
                await cb.SetTextAsync(row.RootPath);
                SetStatus(() => Loc.Get("PathCopied"));
            }
        };
        items.Add(copyPathItem);

        new ContextMenu { ItemsSource = items }.Open(LocalProjectsList);
    }

    private async Task CleanSingleLocalArtifactsAsync(LocalProjectRow row)
    {
        if (row.Info.Artifacts is not { Count: > 0 } artifacts) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var detail = string.Join(", ", artifacts.Select(a => $"{a.Name} ({Format.Size(a.SizeBytes)})"));
        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            Loc.Get("DevCleanConfirmTitle"),
            Loc.Get("DevCleanConfirmMessage", row.Name, Format.Size(row.Info.ArtifactSizeBytes)),
            detail,
            Loc.Get("DevCleanConfirmButton"),
            Loc.Get("JobCancel"));

        if (!confirmed) return;

        var (freed, skipped) = await Task.Run(() =>
        {
            var bytes = GitRepoScanner.CleanArtifacts(artifacts, CancellationToken.None, out var s);
            return (bytes, s);
        });

        var (newTotal, newArtifacts) = await Task.Run(() =>
            GitRepoScanner.MeasureRepositorySizes(row.RootPath, row.Info.ProjectKinds));
        row.UpdateSizes(newTotal, newArtifacts.Sum(a => a.SizeBytes), newArtifacts);
        UpdateLocalCleanAllButton();
        ApplyLocalFilterAndSort();

        SetStatus(() => skipped > 0
            ? Loc.Get("DevCleanResultWithSkipped", Format.Size(freed), skipped)
            : Loc.Get("DevCleanResult", Format.Size(freed)));
    }

    private async Task CleanAllLocalArtifactsAsync()
    {
        var targets = _allLocal.Where(r => r.HasArtifacts && r.Info.Artifacts is { Count: > 0 }).ToList();
        if (targets.Count == 0) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var totalBytes = targets.Sum(r => r.Info.ArtifactSizeBytes);
        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            Loc.Get("DevCleanAllConfirmTitle"),
            Loc.Get("DevCleanAllConfirmMessage", targets.Count, Format.Size(totalBytes)),
            string.Join(", ", targets.Take(6).Select(r => r.Name)) + (targets.Count > 6 ? "…" : ""),
            Loc.Get("DevCleanConfirmButton"),
            Loc.Get("JobCancel"));

        if (!confirmed) return;

        long totalFreed = 0;
        var totalSkipped = 0;
        foreach (var row in targets)
        {
            var artifacts = row.Info.Artifacts!;
            var (freed, skipped) = await Task.Run(() =>
            {
                var b = GitRepoScanner.CleanArtifacts(artifacts, CancellationToken.None, out var s);
                return (b, s);
            });
            totalFreed += freed;
            totalSkipped += skipped;

            var (newTotal, newArtifacts) = await Task.Run(() =>
                GitRepoScanner.MeasureRepositorySizes(row.RootPath, row.Info.ProjectKinds));
            row.UpdateSizes(newTotal, newArtifacts.Sum(a => a.SizeBytes), newArtifacts);
        }

        UpdateLocalCleanAllButton();
        ApplyLocalFilterAndSort();

        SetStatus(() => totalSkipped > 0
            ? Loc.Get("DevCleanResultWithSkipped", Format.Size(totalFreed), totalSkipped)
            : Loc.Get("DevCleanResult", Format.Size(totalFreed)));
    }

    private async Task CreateCleanZipForPathAsync(string rootPath, string name)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(rootPath)) ?? rootPath;
        var baseZip = Path.Combine(parent, $"{name}-clean.zip");
        var archivePath = File.Exists(baseZip) || Directory.Exists(baseZip)
            ? ConflictPolicy.NextFreePath(baseZip)
            : baseZip;

        SetStatus(() => Loc.Get("DevCleanZipRunning", name));

        try
        {
            var ctx = new JobContext(new SkipConflicts(), CancellationToken.None);
            var driveKind = PlatformShellFactory.CreateDriveKindProvider().GetKind(archivePath);
            var workers = WorkerPolicy.Compression(driveKind);

            await Task.Run(() => ZipCompressor.CompressAsync(
                [rootPath],
                archivePath,
                CompressionLevel.Optimal,
                ctx,
                workers,
                GitRepoScanner.ShouldExcludeFromCleanZip));

            var size = File.Exists(archivePath) ? new FileInfo(archivePath).Length : 0;
            SetStatus(() => Loc.Get("DevCleanZipDone", Path.GetFileName(archivePath), Format.Size(size)));
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "DeveloperView.CreateCleanZipForPathAsync");
            SetStatus(() => Loc.Get("DevCleanZipFailed", ex.Message));
        }
    }

    // =====================================================================
    // Ports & File Locks
    // =====================================================================

    private async Task LoadPortsAsync()
    {
        if (!_inspector.SupportsListeningPorts)
        {
            SetStatus(() => Loc.Get("DevPortsUnsupported"));
            return;
        }

        _portsCts.Cancel();
        _portsCts = new CancellationTokenSource();
        var ct = _portsCts.Token;

        RefreshPortsButton.IsEnabled = false;
        SetStatus(() => Loc.Get("DevPortsLoading"));

        try
        {
            var ports = await Task.Run(() => _inspector.GetListeningPorts(ct), ct);
            if (ct.IsCancellationRequested) return;

            _portsLoaded = true;
            _allPorts.Clear();
            foreach (var p in ports)
                _allPorts.Add(new PortRow(p));

            ApplyPortFilter();
            SetStatus(() => Loc.Get("DevPortsCount", _allPorts.Count));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "DeveloperView.LoadPortsAsync");
            SetStatus(() => Loc.Get("DevPortsFailed", ex.Message));
        }
        finally
        {
            RefreshPortsButton.IsEnabled = true;
        }
    }

    private void ApplyPortFilter()
    {
        var query = PortSearchBox.Text?.Trim() ?? "";
        var protoFilter = PortProtocolBox.SelectedIndex; // 0=All, 1=TCP, 2=UDP

        IEnumerable<PortRow> items = _allPorts;
        if (protoFilter == 1)
            items = items.Where(p => p.Protocol == "TCP");
        else if (protoFilter == 2)
            items = items.Where(p => p.Protocol == "UDP");

        if (!string.IsNullOrEmpty(query))
        {
            items = items.Where(p =>
                p.PortText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.PidText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.DetailText.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        _visiblePorts.Clear();
        foreach (var item in items)
            _visiblePorts.Add(item);
    }

    private async void OnPortActionButtonClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { Tag: string action } btn) return;
        if (btn.DataContext is not PortRow row) return;
        e.Handled = true;

        switch (action)
        {
            case "openurl":
                ReportShell(Shell?.OpenPath($"http://localhost:{row.Info.Port}"), "FileOpenFailed");
                break;
            case "reveal" when row.Info.ExecutablePath is not null:
                ReportShell(Shell?.ShowInFileManager(row.Info.ExecutablePath), "ShowInFolderFailed");
                break;
            case "kill":
                if (await ConfirmAndKillProcessAsync(row.Info.Pid, row.ProcessName))
                    await LoadPortsAsync();
                break;
        }
    }

    private async Task ChooseLockFileAsync()
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;

        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Get("DevChooseFileDialogTitle"),
            AllowMultiple = false
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;

        LockPathBox.Text = path;
        await CheckLocksAsync();
    }

    private async Task ChooseLockFolderAsync()
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;

        var folders = await FolderPickerHelper.PickFoldersAsync(
            provider,
            Loc.Get("ChooseFolderDialogTitle"),
            allowMultiple: false,
            preferredStart: LockPathBox.Text,
            currentBrowseFolder: CurrentBrowseFolderProvider?.Invoke());
        if (folders.Count == 0) return;

        LockPathBox.Text = folders[0];
        await CheckLocksAsync();
    }

    private async Task CheckLocksAsync()
    {
        var path = LockPathBox.Text?.Trim();
        if (string.IsNullOrEmpty(path))
            return;

        if (!_inspector.SupportsFileLocks)
        {
            SetStatus(() => Loc.Get("DevLocksUnsupported"));
            return;
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            _lockRows.Clear();
            SetStatus(() => Loc.Get("DevLocksPathMissing"));
            return;
        }

        _locksCts.Cancel();
        _locksCts = new CancellationTokenSource();
        var ct = _locksCts.Token;

        CheckLocksButton.IsEnabled = false;
        _lockRows.Clear();
        SetStatus(() => Loc.Get("DevLocksChecking"));

        try
        {
            var procs = await Task.Run(() => _inspector.FindLockingProcesses(path, ct), ct);
            if (ct.IsCancellationRequested) return;

            foreach (var proc in procs)
                _lockRows.Add(new LockRow(proc));

            SetStatus(() => _lockRows.Count == 0
                ? Loc.Get("DevLocksNone")
                : Loc.Get("DevLocksFound", _lockRows.Count));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "DeveloperView.CheckLocksAsync");
            SetStatus(() => Loc.Get("DevLocksFailed", ex.Message));
        }
        finally
        {
            CheckLocksButton.IsEnabled = true;
        }
    }

    private async void OnLockActionButtonClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { Tag: string action } btn) return;
        if (btn.DataContext is not LockRow row) return;
        e.Handled = true;

        switch (action)
        {
            case "reveal" when row.Info.ExecutablePath is not null:
                ReportShell(Shell?.ShowInFileManager(row.Info.ExecutablePath), "ShowInFolderFailed");
                break;
            case "kill":
                if (await ConfirmAndKillProcessAsync(row.Info.Pid, row.ProcessName))
                    await CheckLocksAsync();
                break;
        }
    }

    private async Task<bool> ConfirmAndKillProcessAsync(int pid, string processName)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return false;

        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            Loc.Get("DevKillConfirmTitle"),
            Loc.Get("DevKillConfirmMessage", processName, pid),
            Loc.Get("DevKillConfirmDetail"),
            Loc.Get("DevKillConfirmButton"),
            Loc.Get("JobCancel"));
        if (!confirmed) return false;

        var res = _inspector.KillProcess(pid);
        if (!res.IsSuccess)
        {
            ReportShell(res, "DevKillFailed", processName);
            return false;
        }

        SetStatus(() => Loc.Get("DevKillDone", processName, pid));
        return true;
    }

    private void ReportShell(ShellActionResult? result, string key, params object[] args)
    {
        if (result is not { IsSuccess: false } failed) return;
        var prefix = args.Length == 0 ? Loc.Get(key) : Loc.Get(key, args);
        SetStatus(() => failed.Exception is not null ? $"{prefix}: {failed.Exception.Message}" : prefix);
    }

    private sealed class SkipConflicts : IConflictResolver
    {
        public Task<ConflictChoice> ResolveAsync(ConflictInfo conflict, CancellationToken ct) =>
            Task.FromResult(ConflictChoice.Skip);
    }
}

public sealed class RepoRow : INotifyPropertyChanged
{
    private static readonly IBrush CleanBg = Brush.Parse("#1d332a");
    private static readonly IBrush CleanBorder = Brush.Parse("#a6e3a1");
    private static readonly IBrush CleanFg = Brush.Parse("#a6e3a1");
    private static readonly IBrush DirtyBg = Brush.Parse("#362b1f");
    private static readonly IBrush DirtyBorder = Brush.Parse("#f9e2af");
    private static readonly IBrush DirtyFg = Brush.Parse("#f9e2af");

    private GitRepositoryInfo _info;

    public AvailableEditor? Editor { get; }

    public RepoRow(GitRepositoryInfo info, AvailableEditor? editor)
    {
        _info = info;
        Editor = editor;
    }

    public GitRepositoryInfo Info => _info;
    public string Name => _info.Name;
    public string RootPath => _info.RootPath;
    public string Branch => _info.Branch;
    public string BranchBadge => _info.IsDetachedHead ? $"HEAD@{_info.Branch}" : _info.Branch;
    public bool HasWebUrl => _info.WebUrl is not null;
    public bool HasEditor => Editor is not null;
    public bool HasKinds => _info.ProjectKinds.Count > 0 && !(_info.ProjectKinds.Count == 1 && _info.ProjectKinds[0] == ProjectKind.Unknown);
    public string KindsText => string.Join(" · ", _info.ProjectKinds.Where(k => k != ProjectKind.Unknown).Select(FormatKind));
    public string ActivityText => _info.LastActivityUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public bool HasSizeText => _info.TotalSizeBytes >= 0;
    public string SizeText => _info.TotalSizeBytes >= 0 ? Format.Size(_info.TotalSizeBytes) : "";
    public bool HasArtifacts => _info.ArtifactSizeBytes > 0;
    public string ArtifactText => HasArtifacts
        ? LocalizationService.Instance.Get("DevArtifactsLabel", Format.Size(_info.ArtifactSizeBytes))
        : "";

    public string FilesLabel => LocalizationService.Instance.Get("DevActionFiles");
    public string TerminalLabel => LocalizationService.Instance.Get("DevActionTerminal");
    public string EditorLabel => Editor is not null ? LocalizationService.Instance.Get("DevActionEditor") : "";
    public string WebLabel => LocalizationService.Instance.Get("DevActionWeb");
    public string CleanLabel => LocalizationService.Instance.Get("DevActionClean");
    public string CleanZipLabel => LocalizationService.Instance.Get("DevActionCleanZipShort");

    public bool HasStatusText => _info.Status is { IsAvailable: true };
    public string StatusText
    {
        get
        {
            if (_info.Status is not { IsAvailable: true } s) return "";
            var parts = new List<string>();
            if (s.IsDirty)
                parts.Add(LocalizationService.Instance.Get("DevStatusChanges", s.ModifiedCount + s.UntrackedCount));
            else
                parts.Add(LocalizationService.Instance.Get("DevStatusClean"));

            if (s.AheadCount > 0) parts.Add($"↑{s.AheadCount}");
            if (s.BehindCount > 0) parts.Add($"↓{s.BehindCount}");
            return string.Join(" ", parts);
        }
    }

    public IBrush StatusBackground => _info.Status?.IsDirty == true ? DirtyBg : CleanBg;
    public IBrush StatusBorder => _info.Status?.IsDirty == true ? DirtyBorder : CleanBorder;
    public IBrush StatusForeground => _info.Status?.IsDirty == true ? DirtyFg : CleanFg;

    public void UpdateEnrichment(GitStatusSummary status, long totalBytes, long artifactBytes, IReadOnlyList<ArtifactFolder> artifacts)
    {
        _info = _info with
        {
            Status = status,
            TotalSizeBytes = totalBytes,
            ArtifactSizeBytes = artifactBytes,
            Artifacts = artifacts
        };
        OnAllChanged();
    }

    public void UpdateStatus(GitStatusSummary status)
    {
        _info = _info with { Status = status };
        OnPropertyChanged(nameof(HasStatusText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBackground));
        OnPropertyChanged(nameof(StatusBorder));
        OnPropertyChanged(nameof(StatusForeground));
    }

    public void UpdateSizes(long totalBytes, long artifactBytes, IReadOnlyList<ArtifactFolder> artifacts)
    {
        _info = _info with
        {
            TotalSizeBytes = totalBytes,
            ArtifactSizeBytes = artifactBytes,
            Artifacts = artifacts
        };
        OnPropertyChanged(nameof(HasSizeText));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(HasArtifacts));
        OnPropertyChanged(nameof(ArtifactText));
    }

    public void RefreshLabels() => OnAllChanged();

    private void OnAllChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    internal static string FormatKind(ProjectKind kind) => kind switch
    {
        ProjectKind.DotNet => ".NET",
        ProjectKind.Cpp => "C++",
        _ => kind.ToString(),
    };
}

public sealed class LocalProjectRow : INotifyPropertyChanged
{
    private LocalProjectInfo _info;

    public AvailableEditor? Editor { get; }

    public LocalProjectRow(LocalProjectInfo info, AvailableEditor? editor)
    {
        _info = info;
        Editor = editor;
    }

    public LocalProjectInfo Info => _info;
    public string Name => _info.Name;
    public string RootPath => _info.RootPath;
    public string MarkerSummary => _info.MarkerSummary;
    public bool HasMarker => !string.IsNullOrWhiteSpace(_info.MarkerSummary);
    public bool HasEditor => Editor is not null;
    public bool HasKinds => _info.ProjectKinds.Count > 0 && !(_info.ProjectKinds.Count == 1 && _info.ProjectKinds[0] == ProjectKind.Unknown);
    public string KindsText => string.Join(" · ", _info.ProjectKinds.Where(k => k != ProjectKind.Unknown).Select(RepoRow.FormatKind));
    public string ActivityText => _info.LastActivityUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public bool HasSizeText => _info.TotalSizeBytes >= 0;
    public string SizeText => _info.TotalSizeBytes >= 0 ? Format.Size(_info.TotalSizeBytes) : "";
    public bool HasArtifacts => _info.ArtifactSizeBytes > 0;
    public string ArtifactText => HasArtifacts
        ? LocalizationService.Instance.Get("DevArtifactsLabel", Format.Size(_info.ArtifactSizeBytes))
        : "";
    public string NoGitLabel => LocalizationService.Instance.Get("DevNoGitBadge");

    public string FilesLabel => LocalizationService.Instance.Get("DevActionFiles");
    public string TerminalLabel => LocalizationService.Instance.Get("DevActionTerminal");
    public string EditorLabel => Editor is not null ? LocalizationService.Instance.Get("DevActionEditor") : "";
    public string CleanLabel => LocalizationService.Instance.Get("DevActionClean");
    public string CleanZipLabel => LocalizationService.Instance.Get("DevActionCleanZipShort");

    public void UpdateSizes(long totalBytes, long artifactBytes, IReadOnlyList<ArtifactFolder> artifacts)
    {
        _info = _info with
        {
            TotalSizeBytes = totalBytes,
            ArtifactSizeBytes = artifactBytes,
            Artifacts = artifacts
        };
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public void RefreshLabels() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class PortRow : INotifyPropertyChanged
{
    public ListeningPortInfo Info { get; }

    public PortRow(ListeningPortInfo info) => Info = info;

    public string PortText => $":{Info.Port}";
    public string Protocol => Info.Protocol;
    public string ProcessName => Info.ProcessName;
    public string PidText => $"PID {Info.Pid}";
    public string DetailText => Info.ExecutablePath is not null
        ? $"{Info.LocalAddress} · {Info.ExecutablePath}"
        : Info.LocalAddress;
    public bool IsTcp => Info.Protocol == "TCP";
    public bool HasExe => !string.IsNullOrWhiteSpace(Info.ExecutablePath);
    public bool CanKill => Info.Pid > 4 && Info.Pid != Environment.ProcessId;

    public string OpenUrlLabel => LocalizationService.Instance.Get("DevPortOpenUrl");
    public string RevealLabel => LocalizationService.Instance.Get("DevRevealExe");
    public string KillLabel => LocalizationService.Instance.Get("DevKillProcess");

    public void RefreshLabels() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class LockRow : INotifyPropertyChanged
{
    public FileLockProcess Info { get; }

    public LockRow(FileLockProcess info) => Info = info;

    public string ProcessName => Info.ProcessName;
    public string PidText => $"PID {Info.Pid}";
    public string DetailText => Info.ExecutablePath ?? Info.AppDescription ?? "";
    public bool HasExe => !string.IsNullOrWhiteSpace(Info.ExecutablePath);
    public bool CanKill => Info.Pid > 4 && Info.Pid != Environment.ProcessId;

    public string RevealLabel => LocalizationService.Instance.Get("DevRevealExe");
    public string KillLabel => LocalizationService.Instance.Get("DevKillProcess");

    public void RefreshLabels() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    public event PropertyChangedEventHandler? PropertyChanged;
}
