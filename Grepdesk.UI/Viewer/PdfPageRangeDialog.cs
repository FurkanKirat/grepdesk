using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Grepdesk.Core.Viewer;

namespace Grepdesk.UI.Viewer;

/// <summary>The pages chosen in <see cref="PdfPageRangeDialog"/>: zero-based, in order, and the text as typed.</summary>
internal sealed record PdfPageRange(IReadOnlyList<int> Pages, string Text);

/// <summary>Asks which pages to extract, as "1-3, 5", checking them as they are typed.</summary>
internal sealed class PdfPageRangeDialog : Window
{
    private static LocalizationService Loc => LocalizationService.Instance;

    private PdfPageRangeDialog(int pageCount, string initial)
    {
        Title = Loc.Get("PdfExtractTitle");
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush.Parse("#1e1e2e");

        var box = new TextBox { Text = initial };
        var error = new TextBlock
        {
            Text = Loc.Get("PdfExtractInvalid", pageCount),
            Foreground = Brush.Parse("#f38ba8"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };
        var extract = new Button
        {
            Content = Loc.Get("PdfExtractButton"),
            Background = Brush.Parse("#89b4fa"),
            Foreground = Brush.Parse("#11111b"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 6),
            IsDefault = true,
        };
        var cancel = new Button
        {
            Content = Loc.Get("JobCancel"),
            Background = Brush.Parse("#313244"),
            Foreground = Brush.Parse("#cdd6f4"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 6),
            IsCancel = true,
        };

        PdfPageRange? Parse() => PdfEditDocument.ParsePageRanges(box.Text ?? "", pageCount) is { } pages
            ? new PdfPageRange(pages, (box.Text ?? "").Trim())
            : null;

        box.TextChanged += (_, _) =>
        {
            var valid = Parse() is not null;
            error.IsVisible = !valid && !string.IsNullOrWhiteSpace(box.Text);
            extract.IsEnabled = valid;
        };
        extract.Click += (_, _) =>
        {
            if (Parse() is { } range) Close(range);
        };
        cancel.Click += (_, _) => Close(null);

        Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = Loc.Get("PdfExtractPrompt", pageCount), Foreground = Brush.Parse("#cdd6f4"), FontSize = 14, TextWrapping = TextWrapping.Wrap },
                box,
                error,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 10, 0, 0),
                    Children = { cancel, extract },
                },
            },
        };

        Opened += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(null); };
    }

    public static Task<PdfPageRange?> ShowAsync(Window owner, int pageCount, string initial) =>
        new PdfPageRangeDialog(pageCount, initial).ShowDialog<PdfPageRange?>(owner);
}
