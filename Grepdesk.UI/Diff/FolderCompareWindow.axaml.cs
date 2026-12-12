using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Grepdesk.Core;
using Grepdesk.Core.Diff;
using Grepdesk.UI.Jobs;

namespace Grepdesk.UI.Diff;

public partial class FolderCompareWindow : Window
{
    private static LocalizationService Loc => LocalizationService.Instance;

    private readonly ObservableCollection<FolderDiffRow> _visible = [];
    private readonly string _leftRoot;
    private readonly string _rightRoot;
    private readonly IPlatformShell? _shell;
    private FolderDiffSummary? _summary;
    private CancellationTokenSource _cts = new();
    private bool _updatingControls;

    public FolderCompareWindow() : this("", "", null) { }

    public FolderCompareWindow(string leftRoot, string rightRoot, IPlatformShell? shell)
    {
        _leftRoot = leftRoot;
        _rightRoot = rightRoot;
        _shell = shell;

        InitializeComponent();
        EntriesList.ItemsSource = _visible;
        EntriesList.DoubleTapped += OnDoubleTapped;
        EntriesList.PointerReleased += OnRightClick;

        VerifyHashCheckBox.IsCheckedChanged += async (_, _) => await CompareAsync();
        IgnoreBuildGitCheckBox.IsCheckedChanged += async (_, _) => await CompareAsync();
        HideIdenticalCheckBox.IsCheckedChanged += (_, _) => ApplyFilter();
        FilterChips.SelectionChanged += (_, _) => { if (!_updatingControls) ApplyFilter(); };
        RefreshButton.Click += async (_, _) => await CompareAsync();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => _cts.Cancel();

        ApplyLanguage();
        Opened += async (_, _) => await CompareAsync();
    }

    private void ApplyLanguage()
    {
        _updatingControls = true;
        try
        {
            Title = Loc.Get("DiffFolderWindowTitle");
            VerifyHashCheckBox.Content = Loc.Get("DiffVerifyHash");
            HideIdenticalCheckBox.Content = Loc.Get("DiffHideIdentical");
            IgnoreBuildGitCheckBox.Content = Loc.Get("DiffIgnoreDevDirs");
            RefreshButton.Content = Loc.Get("DevRefresh");

            var idx = Math.Max(0, FilterChips.SelectedIndex);
            FilterChips.ItemsSource = new[]
            {
                Loc.Get("DevFilterAll"),
                Loc.Get("DiffKindModified"),
                Loc.Get("DiffKindLeftOnly"),
                Loc.Get("DiffKindRightOnly"),
                Loc.Get("DiffKindSame"),
            };
            FilterChips.SelectedIndex = idx;
        }
        finally
        {
            _updatingControls = false;
        }
    }

    private async Task CompareAsync()
    {
        _cts.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        LeftPathText.Text = _leftRoot;
        RightPathText.Text = _rightRoot;
        ToolTip.SetTip(LeftPathText, _leftRoot);
        ToolTip.SetTip(RightPathText, _rightRoot);
        SummaryText.Text = Loc.Get("DiffComparingFolders");
        RefreshButton.IsEnabled = false;

        var verify = VerifyHashCheckBox.IsChecked == true;
        var ignoreDev = IgnoreBuildGitCheckBox.IsChecked == true;

        try
        {
            var summary = await Task.Run(() => FolderComparer.Compare(_leftRoot, _rightRoot, verify, ignoreDev, ct), ct);
            if (ct.IsCancellationRequested) return;

            _summary = summary;
            SummaryText.Text = Loc.Get("DiffFolderSummary", summary.ModifiedCount, summary.LeftOnlyCount, summary.RightOnlyCount, summary.SameCount);
            ApplyFilter();
        }
        catch (OperationCanceledException) { }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }

    private void ApplyFilter()
    {
        _visible.Clear();
        if (_summary is null) return;

        var hideSame = HideIdenticalCheckBox.IsChecked == true;
        var chip = FilterChips.SelectedIndex; // 0=All, 1=Modified, 2=LeftOnly, 3=RightOnly, 4=Same

        foreach (var entry in _summary.Entries)
        {
            if (hideSame && entry.Kind == FolderDiffKind.Same && chip != 4)
                continue;

            var match = chip switch
            {
                1 => entry.Kind == FolderDiffKind.Modified,
                2 => entry.Kind == FolderDiffKind.LeftOnly,
                3 => entry.Kind == FolderDiffKind.RightOnly,
                4 => entry.Kind == FolderDiffKind.Same,
                _ => true,
            };

            if (match)
                _visible.Add(new FolderDiffRow(entry));
        }
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (EntriesList.SelectedItem is FolderDiffRow { Entry: { Kind: FolderDiffKind.Modified, LeftFullPath: { } l, RightFullPath: { } r } })
            new FileDiffWindow(l, r).Show(this);
    }

    private void OnRightClick(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right) return;
        var row = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as FolderDiffRow;
        if (row is null) return;

        EntriesList.SelectedItem = row;
        var items = new List<Control>();

        if (row.Entry is { LeftFullPath: { } l, RightFullPath: { } r })
        {
            var cmpItem = new MenuItem { Header = Loc.Get("BrowseCompareFiles") };
            cmpItem.Click += (_, _) => new FileDiffWindow(l, r).Show(this);
            items.Add(cmpItem);
        }
        if (row.Entry.LeftFullPath is { } leftPath)
        {
            var revLeft = new MenuItem { Header = Loc.Get("DiffRevealLeft") };
            revLeft.Click += (_, _) => _shell?.ShowInFileManager(leftPath);
            items.Add(revLeft);
        }
        if (row.Entry.RightFullPath is { } rightPath)
        {
            var revRight = new MenuItem { Header = Loc.Get("DiffRevealRight") };
            revRight.Click += (_, _) => _shell?.ShowInFileManager(rightPath);
            items.Add(revRight);
        }

        if (items.Count > 0)
            new ContextMenu { ItemsSource = items }.Open(EntriesList);
    }
}

public sealed class FolderDiffRow
{
    private static readonly IBrush ModBg = Brush.Parse("#352e20");
    private static readonly IBrush ModBorder = Brush.Parse("#f9e2af");
    private static readonly IBrush ModFg = Brush.Parse("#f9e2af");
    private static readonly IBrush LeftBg = Brush.Parse("#38202a");
    private static readonly IBrush LeftBorder = Brush.Parse("#f38ba8");
    private static readonly IBrush LeftFg = Brush.Parse("#f38ba8");
    private static readonly IBrush RightBg = Brush.Parse("#1e3329");
    private static readonly IBrush RightBorder = Brush.Parse("#a6e3a1");
    private static readonly IBrush RightFg = Brush.Parse("#a6e3a1");
    private static readonly IBrush SameBg = Brush.Parse("#252536");
    private static readonly IBrush SameBorder = Brush.Parse("#45475a");
    private static readonly IBrush SameFg = Brush.Parse("#a6adc8");

    public FolderDiffEntry Entry { get; }
    public string RelativePath => Entry.RelativePath;
    public string LeftSizeText => Entry.LeftSize is { } s ? Format.Size(s) : "—";
    public string RightSizeText => Entry.RightSize is { } s ? Format.Size(s) : "—";

    public string StatusLabel => Entry.Kind switch
    {
        FolderDiffKind.Modified => LocalizationService.Instance.Get("DiffKindModified"),
        FolderDiffKind.LeftOnly => LocalizationService.Instance.Get("DiffKindLeftOnly"),
        FolderDiffKind.RightOnly => LocalizationService.Instance.Get("DiffKindRightOnly"),
        _ => LocalizationService.Instance.Get("DiffKindSame"),
    };

    public IBrush BadgeBackground => Entry.Kind switch
    {
        FolderDiffKind.Modified => ModBg,
        FolderDiffKind.LeftOnly => LeftBg,
        FolderDiffKind.RightOnly => RightBg,
        _ => SameBg,
    };

    public IBrush BadgeBorder => Entry.Kind switch
    {
        FolderDiffKind.Modified => ModBorder,
        FolderDiffKind.LeftOnly => LeftBorder,
        FolderDiffKind.RightOnly => RightBorder,
        _ => SameBorder,
    };

    public IBrush BadgeForeground => Entry.Kind switch
    {
        FolderDiffKind.Modified => ModFg,
        FolderDiffKind.LeftOnly => LeftFg,
        FolderDiffKind.RightOnly => RightFg,
        _ => SameFg,
    };

    public FolderDiffRow(FolderDiffEntry entry) => Entry = entry;
}
