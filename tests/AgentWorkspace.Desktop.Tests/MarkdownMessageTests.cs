using System.Windows;
using System.Windows.Documents;
using AgentWorkspace.Desktop.Controls;
using Xunit;

namespace AgentWorkspace.Desktop.Tests;

public sealed class MarkdownMessageTests
{
    [Fact]
    public void AgentReplyRendersNativeHeadingsListsTableAndCode()
    {
        OnSta(() =>
        {
            var control = new MessageText { Body = """
                ## 审查结果

                **需要修改**，随后进行 *复审*。

                > 保留已核验的文件。

                3. 更新按钮
                   - [x] 核对 `aria-pressed`
                4. 检查移动端

                | 项目 | 结果 | 证据 |
                | --- | :---: | --- |
                | **离线** | 通过 | 无外链 |
                | 布局 | 待验证 |
                | 代码规范 | 待验证 | 事件委托 | 忽略的额外列 |

                ```html
                <button>Show all</button>
                ```
                """ };

            var blocks = control.Document.Blocks;
            Assert.Equal(6, blocks.Count);
            var heading = Assert.IsType<Paragraph>(blocks.FirstBlock);
            Assert.Equal(18, heading.FontSize);
            Assert.Equal("审查结果", Assert.IsType<Run>(heading.Inlines.FirstInline).Text);
            var emphasis = Assert.IsType<Paragraph>(heading.NextBlock);
            Assert.Single(emphasis.Inlines.OfType<Bold>());
            Assert.Single(emphasis.Inlines.OfType<Italic>());
            Assert.IsType<Section>(emphasis.NextBlock);
            var list = Assert.Single(blocks.OfType<List>());
            Assert.Equal(3, list.StartIndex);
            Assert.Contains(list.ListItems.FirstListItem.Blocks, block => block is List);
            var table = Assert.Single(blocks.OfType<Table>());
            Assert.Equal(3, table.Columns.Count);
            Assert.Equal(4, table.RowGroups[0].Rows.Count);
            Assert.Equal("通过", new TextRange(table.RowGroups[0].Rows[1].Cells[1].ContentStart,
                table.RowGroups[0].Rows[1].Cells[1].ContentEnd).Text.Trim());
            var code = Assert.IsType<Section>(blocks.LastBlock);
            Assert.Equal("<button>Show all</button>", new TextRange(code.Blocks.LastBlock.ContentStart, code.Blocks.LastBlock.ContentEnd).Text.Trim());

            control.Width = 365;
            control.Measure(new Size(365, 900));
            control.Arrange(new Rect(0, 0, 365, control.DesiredSize.Height));
            Assert.True(control.DesiredSize.Height > 250);
            Assert.DoesNotContain("```", new TextRange(control.Document.ContentStart, control.Document.ContentEnd).Text);
        });
    }

    [Fact]
    public void LinkLabelsAreReadableAndOnlyWebAddressesAreNavigable()
    {
        OnSta(() =>
        {
            var control = new MessageText { Body = """
                [官方文档](https://example.com/docs) [本地文件](index.html) [其他协议](file:///C:/Windows)

                ![示意图](https://example.com/image.png) <button>原始 HTML</button>
                """ };

            var links = control.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines.OfType<Hyperlink>());
            Assert.Equal("https://example.com/docs", Assert.Single(links).NavigateUri.AbsoluteUri);
            var rendered = new TextRange(control.Document.ContentStart, control.Document.ContentEnd).Text;
            Assert.Contains("官方文档 本地文件 其他协议", rendered);
            Assert.Contains("示意图 <button>原始 HTML</button>", rendered);
        });
    }

    [Fact]
    public void LongFencedCodeBlock_RendersHeaderAndTogglesFoldWithoutLosingOriginalCode()
    {
        OnSta(() =>
        {
            var lines = Enumerable.Range(1, 28).Select(i => $"const line{i} = {i};").ToArray();
            var raw = string.Join("\n", lines);
            var control = new MessageText { Body = $"```typescript\n{raw}\n```" };

            var code = Assert.IsType<Section>(Assert.Single(control.Document.Blocks));
            var headerContainer = Assert.IsType<BlockUIContainer>(code.Blocks.FirstBlock);
            var codePara = Assert.IsType<Paragraph>(code.Blocks.LastBlock);

            // Starts fully expanded without auto-truncating code
            var fullText = new TextRange(codePara.ContentStart, codePara.ContentEnd).Text.Trim();
            Assert.Contains("const line1 = 1;", fullText);
            Assert.Contains("const line28 = 28;", fullText);

            var border = Assert.IsType<System.Windows.Controls.Border>(headerContainer.Child);
            var grid = Assert.IsType<System.Windows.Controls.Grid>(border.Child);
            var actions = grid.Children.OfType<System.Windows.Controls.StackPanel>().Last();
            var foldBtn = actions.Children.OfType<System.Windows.Controls.Button>().First(b => Equals(b.Content, "收起"));

            foldBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var foldedText = new TextRange(codePara.ContentStart, codePara.ContentEnd).Text;
            Assert.Contains("const line1 = 1;", foldedText);
            Assert.DoesNotContain("const line28 = 28;", foldedText);
            Assert.Contains("已折叠其余", foldedText);
            Assert.Equal("展开 (28 行)", foldBtn.Content);

            foldBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var restoredText = new TextRange(codePara.ContentStart, codePara.ContentEnd).Text.Trim();
            Assert.Contains("const line28 = 28;", restoredText);
            Assert.Equal("收起", foldBtn.Content);
        });
    }

    [Fact]
    public void StreamingRetainsSettledBlocksAndResolvesReferencesOnCompletion()
    {
        OnSta(() =>
        {
            var control = new MessageText { IsStreaming = true };
            var prefix = "# 开头\n\n[链接][ref]\n\n~~~cs\nint n;\n~~~\n\n";
            control.Body = prefix + "段落\n\n最后";
            var first = control.Document.Blocks.FirstBlock;
            var code = first!.NextBlock!.NextBlock;
            control.Body += "一行\n\n[ref]: https://example.com";
            Assert.Same(first, control.Document.Blocks.FirstBlock);
            Assert.Same(code, first.NextBlock!.NextBlock);
            control.IsStreaming = false;
            Assert.Contains(((Paragraph)control.Document.Blocks.FirstBlock!.NextBlock!).Inlines,
                inline => inline is Hyperlink);
            control.IsStreaming = true;
            control.Body = "重写";
            Assert.Equal("重写", new TextRange(control.Document.ContentStart, control.Document.ContentEnd).Text.Trim());
            control.Body = "";
            Assert.Empty(control.Document.Blocks.Cast<Block>());
        });
    }

    [Fact]
    public void StreamedMixedMarkdownMatchesSettledContentAcrossChunkBoundaries()
    {
        OnSta(() =>
        {
            var markdown = "# 标题\r\n\r\n> 引用\r\n\r\n- 项一\n- 项二\n\n" +
                "| A | B |\n|---|---|\n| 1 | 2 |\n\n~~~csharp\n" +
                string.Concat(Enumerable.Repeat("int n = 10;\n", 45)) + "~~~\n\n**结束**\n\n保留末尾";
            var stream = new MessageText { IsStreaming = true };
            string Text(MessageText c) => new TextRange(c.Document.ContentStart, c.Document.ContentEnd).Text;
            for (int length = 1; length < markdown.Length; length += 17)
                stream.Body = markdown[..length];
            stream.Body = markdown;
            var expected = new MessageText { Body = markdown };
            Assert.Equal(Text(expected), Text(stream));
            stream.IsStreaming = false;
            Assert.Equal(Text(expected), Text(stream));
        });
    }

    private static void OnSta(Action action) => WpfTestHost.RunOnWpfSta(_ => action());
}
