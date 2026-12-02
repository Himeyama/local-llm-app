using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Markdig.Extensions.Tables;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace LocalLlm.Gui.Controls;

// Parse Markdown into native WinUI elements. No web scripts or raw HTML execute.
public sealed class MarkdownView(Action<Uri> openLink)
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables().UseAutoLinks().UseEmphasisExtras().DisableHtml().Build();
    private static Brush Surface => (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"];

    public StackPanel Render(string markdown)
    {
        var panel = new StackPanel { Spacing = 10 };
        foreach (var block in Markdown.Parse(markdown, Pipeline)) panel.Children.Add(RenderBlock(block));
        return panel;
    }

    private UIElement RenderBlock(Markdig.Syntax.Block block)
    {
        switch (block)
        {
            case HeadingBlock heading:
                return Text(heading.Inline, heading.Level switch { 1 => 26, 2 => 22, 3 => 19, _ => 16 }, true);
            case ParagraphBlock paragraph: return Text(paragraph.Inline);
            case CodeBlock code:
                return RenderCodeBlock(code.Lines.ToString(), (code as FencedCodeBlock)?.Info);
            case QuoteBlock quote:
                return new Border { Child = RenderContainer(quote), BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"], BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(12, 4, 0, 4) };
            case ListBlock list:
                var items = new StackPanel { Spacing = 3 }; int number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                foreach (var item in list.OfType<ListItemBlock>())
                {
                    var row = new Grid { ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.Children.Add(new TextBlock { Text = list.IsOrdered ? $"{number++}." : "•", FontFamily = new FontFamily("Noto Sans JP"), FontSize = 15 });
                    var body = RenderContainer(item); Grid.SetColumn(body, 1); row.Children.Add(body); items.Children.Add(row);
                }
                return items;
            case Table table:
                var grid = new Grid(); int rowIndex = 0;
                int columns = table.OfType<TableRow>().Select(r => r.Count).DefaultIfEmpty(0).Max();
                for (int c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                foreach (var row in table.OfType<TableRow>())
                {
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); int column = 0;
                    foreach (var cell in row.OfType<TableCell>())
                    {
                        var cellPanel = RenderContainer(cell);
                        if (row.IsHeader) foreach (var view in cellPanel.Children.OfType<RichTextBlock>()) view.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                        var border = new Border { Child = cellPanel, Padding = new Thickness(12, 8, 12, 8), BorderBrush = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"], BorderThickness = new Thickness(0, 0, 0, 1), MinWidth = 80, MaxWidth = 360, Background = row.IsHeader ? Surface : null };
                        Grid.SetRow(border, rowIndex); Grid.SetColumn(border, column++); grid.Children.Add(border);
                    }
                    rowIndex++;
                }
                return new ScrollViewer { Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
            case ThematicBreakBlock: return new Border { Height = 1, Background = Surface, Margin = new Thickness(0, 6, 0, 6) };
            case ContainerBlock container: return RenderContainer(container);
            default: return new TextBlock();
        }
    }

    public static Border RenderCodeBlock(string text, string? language = null, double fontSize = 13, int? startLine = null, bool toolDiff = false)
    {
        var content = new TextBlock { FontFamily = new FontFamily("Cascadia Code, Noto Sans JP"), FontSize = fontSize,
            IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        var codePanel = new StackPanel { Spacing = 6 };
        if (string.Equals(language, "diff", StringComparison.OrdinalIgnoreCase))
        {
            var colored = new List<(Run Run, bool Added)>();
            var gutter = new TextBlock { FontFamily = content.FontFamily, FontSize = fontSize, IsTextSelectionEnabled = false, TextWrapping = TextWrapping.NoWrap };
            content.TextWrapping = TextWrapping.NoWrap;
            var lines = text.Split('\n');
            int oldLine = startLine ?? 1, newLine = startLine ?? 1;
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                string prefix = "      ";
                bool change = line.StartsWith('-') || line.StartsWith('+');
                if (change)
                {
                    int number = line[0] == '-' ? oldLine++ : newLine++;
                    prefix = number.ToString().PadLeft(5) + " " + line[0] + " ";
                }
                string newline = i + 1 < lines.Length ? "\n" : "";
                var gutterRun = new Run { Text = prefix + newline };
                string body = change ? line[1..] : line;
                if (change && toolDiff && body.StartsWith(' ')) body = body[1..];
                var run = new Run { Text = body + newline };
                if (change) { colored.Add((run, line[0] == '+')); colored.Add((gutterRun, line[0] == '+')); }
                gutter.Inlines.Add(gutterRun);
                content.Inlines.Add(run);
            }
            void UpdateColors()
            {
                var dark = content.ActualTheme == ElementTheme.Dark;
                var added = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 124, 222, 150) : Windows.UI.Color.FromArgb(255, 19, 115, 51));
                var removed = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 255, 145, 145) : Windows.UI.Color.FromArgb(255, 180, 35, 40));
                foreach (var (run, isAdded) in colored) run.Foreground = isAdded ? added : removed;
            }
            content.ActualThemeChanged += (_, _) => UpdateColors();
            UpdateColors();
            if (!toolDiff) codePanel.Children.Add(new TextBlock { Text = "差分", FontFamily = new FontFamily("Noto Sans JP"), FontSize = 12, Opacity = 0.65 });
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(gutter); row.Children.Add(content);
            codePanel.Children.Add(new ScrollViewer { Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        }
        else
        {
            content.Text = text;
            if (!string.IsNullOrWhiteSpace(language)) codePanel.Children.Add(new TextBlock { Text = language, FontFamily = new FontFamily("Noto Sans JP"), FontSize = 12, Opacity = 0.65 });
            codePanel.Children.Add(content);
        }
        return new Border { Child = codePanel, Background = Surface, CornerRadius = new CornerRadius(8), Padding = new Thickness(12) };
    }

    private StackPanel RenderContainer(ContainerBlock container)
    {
        var panel = new StackPanel { Spacing = 4 };
        foreach (var block in container) panel.Children.Add(RenderBlock(block));
        return panel;
    }

    private RichTextBlock Text(ContainerInline? source, double fontSize = 15, bool bold = false)
    {
        var view = new RichTextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = new FontFamily("Noto Sans JP"), FontSize = fontSize };
        if (bold) view.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var paragraph = new Paragraph();
        if (source != null) foreach (var inline in source) paragraph.Inlines.Add(RenderInline(inline));
        view.Blocks.Add(paragraph); return view;
    }

    private Microsoft.UI.Xaml.Documents.Inline RenderInline(Markdig.Syntax.Inlines.Inline inline)
    {
        switch (inline)
        {
            case LiteralInline literal: return new Run { Text = literal.Content.ToString() };
            case LineBreakInline: return new LineBreak();
            case CodeInline code: return new Run { Text = code.Content, FontFamily = new FontFamily("Cascadia Code, Noto Sans JP"), FontSize = 13 };
            case EmphasisInline emphasis:
                Span styled = emphasis.DelimiterChar == '~' ? new Span { TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough }
                    : emphasis.DelimiterCount >= 2 ? new Bold() : new Italic();
                foreach (var child in emphasis) styled.Inlines.Add(RenderInline(child));
                return styled;
            case LinkInline link:
                if (Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    var hyperlink = new Hyperlink();
                    foreach (var child in link) hyperlink.Inlines.Add(RenderInline(child));
                    hyperlink.Click += (_, _) => openLink(uri); return hyperlink;
                }
                var label = new Span(); foreach (var child in link) label.Inlines.Add(RenderInline(child)); return label;
            case AutolinkInline auto when Uri.TryCreate(auto.Url, UriKind.Absolute, out var autoUri) && autoUri.Scheme is "http" or "https":
                var autolink = new Hyperlink(); autolink.Inlines.Add(new Run { Text = auto.Url }); autolink.Click += (_, _) => openLink(autoUri); return autolink;
            case ContainerInline container:
                var span = new Span(); foreach (var child in container) span.Inlines.Add(RenderInline(child)); return span;
            default: return new Run { Text = inline.ToString() ?? "" };
        }
    }
}
