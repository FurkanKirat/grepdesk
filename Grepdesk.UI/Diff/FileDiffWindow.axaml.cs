using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Grepdesk.Core.Diff;

namespace Grepdesk.UI.Diff;

public partial class FileDiffWindow : Window
{
    private static LocalizationService Loc => LocalizationService.Instance;

    private readonly ObservableCollection<DiffLineItem> _rows = [];
    private string _leftPath;
    private string _rightPath;
    private TextDiffResult? _lastResult;

    public FileDiffWindow() : this("", "") { }

    public FileDiffWindow(string leftPath, string rightPath)
    {
        _leftPath = leftPath;
        _rightPath = rightPath;

        InitializeComponent();
        DiffList.ItemsSource = _rows;

        ChangesOnlyCheckBox.IsCheckedChanged += (_, _) => RenderRows();
        SwapButton.Click += async (_, _) =>
        {
            (_leftPath, _rightPath) = (_rightPath, _leftPath);
            await LoadDiffAsync();
        };
        RefreshButton.Click += async (_, _) => await LoadDiffAsync();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };

        ApplyLanguage();
        Opened += async (_, _) => await LoadDiffAsync();
    }

    private void ApplyLanguage()
    {
        Title = Loc.Get("DiffFileWindowTitle");
        ChangesOnlyCheckBox.Content = Loc.Get("DiffChangesOnly");
        SwapButton.Content = Loc.Get("DiffSwap");
        RefreshButton.Content = Loc.Get("DevRefresh");
    }

    private async Task LoadDiffAsync()
    {
        LeftPathText.Text = _leftPath;
        RightPathText.Text = _rightPath;
        ToolTip.SetTip(LeftPathText, _leftPath);
        ToolTip.SetTip(RightPathText, _rightPath);
        Title = $"{Loc.Get("DiffFileWindowTitle")} — {Path.GetFileName(_leftPath)} ↔ {Path.GetFileName(_rightPath)}";

        var result = await Task.Run(() => TextDiff.ComputeFiles(_leftPath, _rightPath));
        _lastResult = result;

        if (result.ErrorMessage is not null)
        {
            StatsText.Text = Loc.Get("DiffError");
            NoticeText.Text = result.ErrorMessage;
            NoticeText.IsVisible = true;
            _rows.Clear();
            return;
        }

        if (result.IsBinary)
        {
            StatsText.Text = Loc.Get("DiffBinaryTitle");
            NoticeText.Text = Loc.Get("DiffBinaryNotice");
            NoticeText.IsVisible = true;
            _rows.Clear();
            return;
        }

        NoticeText.IsVisible = result.Truncated;
        if (result.Truncated)
            NoticeText.Text = Loc.Get("DiffTruncatedNotice");

        StatsText.Text = Loc.Get("DiffStats", result.AddedCount, result.RemovedCount, result.ModifiedCount);
        RenderRows();
    }

    private void RenderRows()
    {
        _rows.Clear();
        if (_lastResult is null || _lastResult.IsBinary || _lastResult.ErrorMessage is not null)
            return;

        var source = ChangesOnlyCheckBox.IsChecked == true
            ? TextDiff.FilterChangesOnly(_lastResult.Rows)
            : _lastResult.Rows;

        foreach (var row in source)
            _rows.Add(new DiffLineItem(row));
    }
}

public sealed class DiffLineItem
{
    private static readonly IBrush Transparent = Brushes.Transparent;
    private static readonly IBrush AddedBg = Brush.Parse("#1e3329");
    private static readonly IBrush RemovedBg = Brush.Parse("#38202a");
    private static readonly IBrush ModifiedBg = Brush.Parse("#352e20");
    private static readonly IBrush SeparatorBg = Brush.Parse("#232334");

    private static readonly IBrush NormalFg = Brush.Parse("#cdd6f4");
    private static readonly IBrush AddedFg = Brush.Parse("#a6e3a1");
    private static readonly IBrush RemovedFg = Brush.Parse("#f38ba8");
    private static readonly IBrush ModifiedFg = Brush.Parse("#f9e2af");
    private static readonly IBrush MutedFg = Brush.Parse("#6c7086");

    public string LeftNumber { get; }
    public string LeftText { get; }
    public string RightNumber { get; }
    public string RightText { get; }
    public IBrush RowBackground { get; }
    public IBrush LeftForeground { get; }
    public IBrush RightForeground { get; }

    public DiffLineItem(DiffRow row)
    {
        LeftNumber = row.LeftLineNumber?.ToString() ?? "";
        LeftText = row.LeftText ?? "";
        RightNumber = row.RightLineNumber?.ToString() ?? "";
        RightText = row.RightText ?? "";

        if (row.IsSeparator)
        {
            RowBackground = SeparatorBg;
            LeftForeground = RightForeground = MutedFg;
            return;
        }

        RowBackground = row.Kind switch
        {
            DiffLineKind.Added => AddedBg,
            DiffLineKind.Removed => RemovedBg,
            DiffLineKind.Modified => ModifiedBg,
            _ => Transparent,
        };

        LeftForeground = row.Kind switch
        {
            DiffLineKind.Removed => RemovedFg,
            DiffLineKind.Modified => ModifiedFg,
            _ => NormalFg,
        };

        RightForeground = row.Kind switch
        {
            DiffLineKind.Added => AddedFg,
            DiffLineKind.Modified => ModifiedFg,
            _ => NormalFg,
        };
    }
}
