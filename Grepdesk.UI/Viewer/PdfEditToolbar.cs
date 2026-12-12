using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Grepdesk.Core.Viewer;

namespace Grepdesk.UI.Viewer;

internal sealed record PdfEditToolbarState(
    bool CanUndo, bool CanRedo, PdfTool Tool, PdfColor Color, IReadOnlyList<PdfColor> Palette, double FontSize, bool Busy);

/// <summary>
/// The PDF editor's bar: undo, the tools (select, highlight, underline,
/// strike out, pen, text, eraser), color and text size, and the page tools
/// that act on the current page. Buttons don't take the keyboard.
/// </summary>
internal sealed class PdfEditToolbar : Border
{
    private static LocalizationService Loc => LocalizationService.Instance;

    private readonly Button _undo, _redo, _color;
    private readonly Border _colorBar;
    private readonly WrapPanel _palette = new() { Width = 6 * 28, Margin = new Thickness(4) };
    private readonly ComboBox _size;
    private readonly Dictionary<PdfTool, ToggleButton> _tools = new();
    private readonly List<Control> _pageTools = [];
    private readonly Action<PdfColor> _setColor;
    private IReadOnlyList<PdfColor> _shownPalette = [];
    private bool _updating;

    public PdfEditToolbar(PdfView view)
    {
        Background = Brush.Parse("#181825");
        BorderBrush = Brush.Parse("#313244");
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(10, 6);
        _setColor = view.SetColor;

        _undo = IconButton("↶", "PdfEditUndo", view.Undo);
        _redo = IconButton("↷", "PdfEditRedo", view.Redo);

        var tools = new[]
        {
            Tool(PdfTool.Select, Icon("M3,1 L3,14.5 L6.6,11 L9.2,15.6 L11.2,14.6 L8.7,10 L13.5,10 Z"), "PdfToolSelect", view),
            Tool(PdfTool.Highlight, new Border
            {
                Background = Brush.Parse("#FFE14D"),
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(2, 0),
                Child = new TextBlock { Text = "ab", FontSize = 11, Foreground = Brushes.Black },
            }, "PdfToolHighlight", view),
            Tool(PdfTool.Underline, new TextBlock { Text = "U", TextDecorations = TextDecorations.Underline }, "PdfToolUnderline", view),
            Tool(PdfTool.StrikeOut, new TextBlock { Text = "S", TextDecorations = TextDecorations.Strikethrough }, "PdfToolStrikeOut", view),
            Tool(PdfTool.Pen, Icon("M11.4,1.3 L14.7,4.6 L5.2,14.1 L1.2,14.8 L1.9,10.8 Z"), "PdfToolPen", view),
            Tool(PdfTool.Text, new TextBlock { Text = "T", FontWeight = FontWeight.Bold, FontFamily = new FontFamily("Georgia, Times New Roman, serif") }, "PdfToolText", view),
            Tool(PdfTool.Eraser, Icon("M10,1.5 L15,6.5 L9.6,11.9 L4.6,6.9 Z M3.9,7.6 L8.9,12.6 L7.5,14 L3.6,14 L1,11.4 Z"), "PdfToolEraser", view),
        };

        _colorBar = new Border { Height = 3, Width = 16, Margin = new Thickness(0, 2, 0, 0) };
        _color = new Button
        {
            Content = new StackPanel { Children = { new TextBlock { Text = "A", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center }, _colorBar } },
            Flyout = new Flyout { Content = _palette, Placement = PlacementMode.BottomEdgeAlignedLeft },
        };
        Compact(_color, "PdfEditColor");

        _size = new ComboBox { Width = 66, Height = 28, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        _size.ItemsSource = PdfView.FontSizes.Select(SizeLabel).ToList();
        ToolTip.SetTip(_size, Loc.Get("PdfEditFontSize"));
        _size.SelectionChanged += (_, _) =>
        {
            if (_updating || _size.SelectedIndex < 0) return;
            view.SetFontSize(PdfView.FontSizes[_size.SelectedIndex]);
        };

        var rotateLeft = IconButton("↺", "PdfRotateLeft", () => view.RotateCurrent(-1));
        var rotateRight = IconButton("↻", "PdfRotateRight", () => view.RotateCurrent(1));
        var moveUp = IconButton("↑", "PdfMoveUp", () => view.MoveCurrent(-1));
        var moveDown = IconButton("↓", "PdfMoveDown", () => view.MoveCurrent(1));
        var delete = IconButton(Icon("M5.5,1 h5 v1.5 h4 v1.6 H1.5 V2.5 h4 z M2.8,5.2 h10.4 l-0.9,9.8 h-8.6 z"), "PdfDeletePage", view.DeleteCurrent);
        var insert = TextButton("PdfInsertPages", "PdfInsertTip", () => _ = view.InsertPdfAsync());
        var extract = TextButton("PdfExtractPages", "PdfExtractTip", () => _ = view.ExtractPagesAsync());
        _pageTools.AddRange([rotateLeft, rotateRight, moveUp, moveDown, delete, insert, extract]);

        Child = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                Group(_undo, _redo),
                Group(tools),
                Group(_color, _size),
                Group(rotateLeft, rotateRight, moveUp, moveDown, delete),
                Group(insert, extract),
            },
        };
    }

    public void Update(PdfEditToolbarState state)
    {
        _updating = true;
        try
        {
            _undo.IsEnabled = state.CanUndo;
            _redo.IsEnabled = state.CanRedo;
            foreach (var (tool, toggle) in _tools) toggle.IsChecked = tool == state.Tool;
            foreach (var control in _pageTools) control.IsEnabled = !state.Busy;

            var usesColor = state.Tool is not (PdfTool.Select or PdfTool.Eraser);
            _color.IsEnabled = usesColor;
            _colorBar.Background = new SolidColorBrush(ToColor(state.Color), usesColor ? 1 : 0.4);
            if (!ReferenceEquals(_shownPalette, state.Palette)) ShowPalette(state.Palette);

            _size.IsVisible = state.Tool == PdfTool.Text;
            _size.SelectedIndex = Array.IndexOf(PdfView.FontSizes, state.FontSize);
        }
        finally
        {
            _updating = false;
        }
    }

    public static Color ToColor(PdfColor c) => Color.FromRgb(c.R, c.G, c.B);

    private static string SizeLabel(double size) => size.ToString("0.#", CultureInfo.CurrentCulture);

    private void ShowPalette(IReadOnlyList<PdfColor> palette)
    {
        _shownPalette = palette;
        _palette.Children.Clear();
        foreach (var color in palette)
        {
            var swatch = new Button
            {
                Width = 24,
                Height = 24,
                Margin = new Thickness(2),
                Padding = default,
                Focusable = false,
                Background = new SolidColorBrush(ToColor(color)),
                BorderBrush = Brush.Parse("#45475a"),
                BorderThickness = new Thickness(1),
            };
            swatch.Click += (_, _) =>
            {
                _color.Flyout?.Hide();
                _setColor(color);
            };
            _palette.Children.Add(swatch);
        }
    }

    private ToggleButton Tool(PdfTool tool, object content, string tipKey, PdfView view)
    {
        var toggle = new ToggleButton { Content = content };
        Compact(toggle, tipKey);
        // The view decides which tool is on; Update sets the toggles from it.
        toggle.Click += (_, _) =>
        {
            if (_updating) return;
            view.SelectTool(tool);
        };
        _tools[tool] = toggle;
        return toggle;
    }

    private static StackPanel Group(params Control[] children)
    {
        var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Margin = new Thickness(0, 2, 14, 2), VerticalAlignment = VerticalAlignment.Center };
        group.Children.AddRange(children);
        return group;
    }

    private static PathIcon Icon(string data) => new() { Data = Geometry.Parse(data), Width = 14, Height = 14 };

    private static void Compact(ContentControl control, string tipKey)
    {
        control.Padding = new Thickness(7, 4);
        control.MinWidth = 30;
        control.Height = 28;
        control.Focusable = false;
        control.HorizontalContentAlignment = HorizontalAlignment.Center;
        control.VerticalContentAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(control, Loc.Get(tipKey));
    }

    private static Button IconButton(object content, string tipKey, Action action)
    {
        var button = new Button { Content = content };
        Compact(button, tipKey);
        button.Click += (_, _) => action();
        return button;
    }

    private static Button TextButton(string textKey, string tipKey, Action action)
    {
        var button = new Button { Content = new TextBlock { Text = Loc.Get(textKey), FontSize = 12 } };
        Compact(button, tipKey);
        button.Padding = new Thickness(10, 4);
        button.Click += (_, _) => action();
        return button;
    }
}
