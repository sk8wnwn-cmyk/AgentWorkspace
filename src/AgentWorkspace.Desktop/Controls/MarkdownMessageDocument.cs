using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Block = System.Windows.Documents.Block;
using MarkdownTable = Markdig.Extensions.Tables.Table;
using MarkdownTableCell = Markdig.Extensions.Tables.TableCell;
using MarkdownTableRow = Markdig.Extensions.Tables.TableRow;
using PipeTableOptions = Markdig.Extensions.Tables.PipeTableOptions;
using TableColumnAlign = Markdig.Extensions.Tables.TableColumnAlign;

namespace AgentWorkspace.Desktop.Controls;

internal static class MarkdownMessageDocument
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml()
        .UsePipeTables(new PipeTableOptions { UseGfmRules = true }).UseTaskLists().UseAutoLinks()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough).Build();
    private static readonly FontFamily CodeFont = new("Cascadia Mono, Consolas, Microsoft YaHei UI");

    internal static FlowDocument Render(string markdown)
    {
        var document = new FlowDocument { PagePadding = new(0), ColumnWidth = double.PositiveInfinity, LineHeight = 22 };
        AddBlocks(Markdown.Parse(markdown, Pipeline), document.Blocks);
        if (document.Blocks.FirstBlock is { } first) first.Margin = new(first.Margin.Left, 0, first.Margin.Right, first.Margin.Bottom);
        if (document.Blocks.LastBlock is { } last) last.Margin = new(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
        return document;
    }

    internal static MarkdownDocument Parse(string text) => Markdown.Parse(text, Pipeline);

    internal static void AddBlocks(ContainerBlock source, BlockCollection target, bool compact = false)
    {
        foreach (var block in source)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    var title = ParagraphFrom(heading, new(0, 9, 0, 5));
                    title.FontSize = heading.Level switch { 1 => 21, 2 => 18, 3 => 16, _ => 14 };
                    title.FontWeight = FontWeights.SemiBold;
                    title.LineHeight = title.FontSize + 7;
                    target.Add(title);
                    break;
                case ParagraphBlock paragraph:
                    target.Add(ParagraphFrom(paragraph, compact ? new(0) : new(0, 0, 0, 8)));
                    break;
                case QuoteBlock quote:
                    var quotation = Panel(new(3, 0, 0, 0), new(11, 3, 4, 3));
                    quotation.SetResourceReference(TextElement.ForegroundProperty, "SecondaryText");
                    AddBlocks(quote, quotation.Blocks, compact: true);
                    target.Add(quotation);
                    break;
                case ListBlock list:
                    target.Add(RenderList(list));
                    break;
                case CodeBlock code:
                    target.Add(RenderCode(code));
                    break;
                case MarkdownTable table:
                    target.Add(RenderTable(table));
                    break;
                case ThematicBreakBlock:
                    var rule = new Paragraph { Margin = new(0, 6, 0, 9), LineHeight = 2, BorderThickness = new(0, 0, 0, 1) };
                    rule.SetResourceReference(Block.BorderBrushProperty, "Divider");
                    target.Add(rule);
                    break;
                case LinkReferenceDefinitionGroup:
                    break;
                case ContainerBlock nested:
                    AddBlocks(nested, target, compact);
                    break;
            }
        }
    }

    private static List RenderList(ListBlock source)
    {
        var list = new List { Margin = new(0, 1, 0, 7), Padding = new(22, 0, 0, 0), MarkerOffset = 3,
            MarkerStyle = source.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc };
        if (source.IsOrdered && int.TryParse(source.OrderedStart, NumberStyles.None, CultureInfo.InvariantCulture, out var start))
            list.StartIndex = Math.Max(1, start);
        foreach (var item in source.OfType<ListItemBlock>())
        {
            var row = new ListItem { Margin = new(0, 0, 0, 2) };
            AddBlocks(item, row.Blocks, compact: true);
            list.ListItems.Add(row);
        }
        return list;
    }

    internal const int CodeFoldLineThreshold = 24;
    private const int CodeFoldPreviewLines = 12;

    private static Section RenderCode(CodeBlock source)
    {
        var panel = Panel(new(1), new(0));
        panel.SetResourceReference(TextElement.BackgroundProperty, "Canvas");
        panel.SetResourceReference(Block.BorderBrushProperty, "FacetBorder");

        var rawText = source.Lines.ToString();
        var normalized = rawText.TrimEnd('\r', '\n');
        var lines = normalized.Length == 0 ? [] : normalized.Split(["\r\n", "\n"], StringSplitOptions.None);
        var langLabel = source is FencedCodeBlock { Info.Length: > 0 and <= 32 } fenced ? fenced.Info.Trim() : "code";

        var codeRun = new Run(rawText);
        var codeParagraph = new Paragraph(codeRun)
        {
            FontFamily = CodeFont,
            FontSize = 13,
            LineHeight = 19.5,
            Margin = new(0),
            Padding = new(12, 8, 12, 9)
        };

        var header = new System.Windows.Controls.Border
        {
            BorderThickness = new(0, 0, 0, 1),
            Padding = new(12, 5, 8, 5)
        };
        header.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "CodeHeaderSurface");
        header.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "Divider");

        var headerGrid = new System.Windows.Controls.Grid();
        headerGrid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });

        var leftStack = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var langBlock = new System.Windows.Controls.TextBlock
        {
            Text = langLabel,
            FontFamily = CodeFont,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        langBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SecondaryText");
        leftStack.Children.Add(langBlock);

        if (lines.Length >= 4)
        {
            var countBlock = new System.Windows.Controls.TextBlock
            {
                Text = $" · {lines.Length} 行",
                FontSize = 11,
                Opacity = 0.78,
                VerticalAlignment = VerticalAlignment.Center
            };
            countBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SecondaryText");
            leftStack.Children.Add(countBlock);
        }
        headerGrid.Children.Add(leftStack);

        var actions = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        System.Windows.Controls.Grid.SetColumn(actions, 1);

        if (lines.Length >= CodeFoldLineThreshold)
        {
            bool folded = false;
            var foldBtn = CreateCodeHeaderButton("收起", $"折叠代码块（共 {lines.Length} 行）");
            foldBtn.Margin = new(0, 0, 4, 0);
            foldBtn.Click += (_, _) =>
            {
                folded = !folded;
                codeRun.Text = folded
                    ? string.Join(Environment.NewLine, lines.Take(CodeFoldPreviewLines)) +
                      $"{Environment.NewLine}… （已折叠其余 {lines.Length - CodeFoldPreviewLines} 行）"
                    : rawText;
                foldBtn.Content = folded ? $"展开 ({lines.Length} 行)" : "收起";
            };
            actions.Children.Add(foldBtn);
        }

        var copyBtn = CreateCodeHeaderButton("复制", "复制代码");
        copyBtn.Click += async (_, _) =>
        {
            try
            {
                Clipboard.SetText(normalized.Length > 0 ? normalized : rawText);
                copyBtn.Content = "已复制 ✓";
                await Task.Delay(1400);
                copyBtn.Content = "复制";
            }
            catch (Exception) { }
        };
        actions.Children.Add(copyBtn);

        headerGrid.Children.Add(actions);
        header.Child = headerGrid;

        panel.Blocks.Add(new BlockUIContainer(header) { Margin = new(0) });
        panel.Blocks.Add(codeParagraph);
        return panel;
    }

    private static System.Windows.Controls.Button CreateCodeHeaderButton(string text, string tooltip)
    {
        var button = new System.Windows.Controls.Button
        {
            Content = text,
            ToolTip = tooltip,
            FontSize = 11,
            Padding = new(7, 2, 7, 2),
            MinHeight = 22,
            BorderThickness = new(0),
            Background = Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        button.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Accent");
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private static Section Panel(Thickness border, Thickness padding)
    {
        var section = new Section { Margin = new(0, 2, 0, 9), BorderThickness = border, Padding = padding };
        section.SetResourceReference(Block.BorderBrushProperty, "Divider");
        return section;
    }

    private static Table RenderTable(MarkdownTable source)
    {
        var table = new Table { CellSpacing = 0, Margin = new(0, 2, 0, 10), FontSize = 13, LineHeight = 20 };
        var rows = new TableRowGroup();
        table.RowGroups.Add(rows);
        var definitions = source.ColumnDefinitions;
        var sizes = definitions.Select(_ => 4).ToArray();
        foreach (var sourceRow in source.OfType<MarkdownTableRow>())
        {
            var row = new TableRow();
            if (sourceRow.IsHeader) row.SetResourceReference(TextElement.BackgroundProperty, "Canvas");
            var column = 0;
            foreach (var cell in sourceRow.OfType<MarkdownTableCell>().Take(definitions.Count))
            {
                var align = definitions[column].Alignment;
                var visual = new TableCell { Padding = new(7, 5, 7, 5), BorderThickness = new(0, 0, 0, 1),
                    FontWeight = sourceRow.IsHeader ? FontWeights.SemiBold : FontWeights.Normal,
                    TextAlignment = align switch { TableColumnAlign.Center => TextAlignment.Center, TableColumnAlign.Right => TextAlignment.Right, _ => TextAlignment.Left } };
                visual.SetResourceReference(TableCell.BorderBrushProperty, "Divider");
                AddBlocks(cell, visual.Blocks, compact: true);
                row.Cells.Add(visual);
                sizes[column] = Math.Max(sizes[column], Math.Clamp(cell.Span.Length, 0, 100));
                column++;
            }
            rows.Rows.Add(row);
        }
        foreach (var size in sizes) table.Columns.Add(new TableColumn { Width = new(Math.Sqrt(size), GridUnitType.Star) });
        return table;
    }

    private static Paragraph ParagraphFrom(LeafBlock block, Thickness margin)
    {
        var paragraph = new Paragraph { Margin = margin };
        if (block.Inline is { } inline) AddInlines(inline, paragraph.Inlines);
        return paragraph;
    }

    private static void AddInlines(ContainerInline source, InlineCollection target)
    {
        foreach (var inline in source)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    target.Add(new Run(literal.Content.ToString()));
                    break;
                case LineBreakInline line:
                    target.Add(line.IsHard ? new LineBreak() : new Run(" "));
                    break;
                case HtmlEntityInline entity:
                    target.Add(new Run(entity.Transcoded.ToString()));
                    break;
                case CodeInline code:
                    var token = new Run(code.Content) { FontFamily = CodeFont, FontSize = 13 };
                    token.SetResourceReference(TextElement.BackgroundProperty, "Canvas");
                    target.Add(token);
                    break;
                case EmphasisInline emphasis:
                    Span span = emphasis.DelimiterChar == '~' ? new Span { TextDecorations = TextDecorations.Strikethrough }
                        : emphasis.DelimiterCount == 2 ? new Bold() : new Italic();
                    AddInlines(emphasis, span.Inlines);
                    target.Add(span);
                    break;
                case TaskList task:
                    target.Add(new Run(task.Checked ? "☑ " : "☐ "));
                    break;
                case LinkInline { IsImage: true } image:
                    var label = new Span { FontStyle = FontStyles.Italic };
                    label.SetResourceReference(TextElement.ForegroundProperty, "SecondaryText");
                    AddInlines(image, label.Inlines);
                    if (label.Inlines.Count == 0) label.Inlines.Add(new Run("图片"));
                    target.Add(label);
                    break;
                case LinkInline link:
                    var linkLabel = LinkLabel(link.GetDynamicUrl?.Invoke() ?? link.Url);
                    AddInlines(link, linkLabel.Inlines);
                    target.Add(linkLabel);
                    break;
                case AutolinkInline automatic:
                    var autoLabel = LinkLabel(automatic.Url);
                    autoLabel.Inlines.Add(new Run(automatic.Url));
                    target.Add(autoLabel);
                    break;
                case ContainerInline child:
                    AddInlines(child, target);
                    break;
            }
        }
    }

    private static Span LinkLabel(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsWebLink(uri)) return new Span();
        var link = new Hyperlink { NavigateUri = uri, ToolTip = uri.AbsoluteUri, TextDecorations = null };
        link.SetResourceReference(TextElement.ForegroundProperty, "Accent");
        return link;
    }

    internal static bool IsWebLink(Uri uri) => uri.IsAbsoluteUri && uri.Scheme is "http" or "https";
}
