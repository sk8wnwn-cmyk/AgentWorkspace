using System.Windows.Documents;
using Markdig.Syntax;
using Block = System.Windows.Documents.Block;

namespace AgentWorkspace.Desktop.Controls;

/// <summary>Keep settled WPF elements attached. Reparse the last two blocks
/// with their indentation. Completion resolves references across blocks.</summary>
internal sealed class StreamingMarkdown
{
    private string _previous = "";
    private int _offset;
    private Block? _settled;
    public bool Active { get; private set; }

    public void Reset()
    {
        Active = false;
        _settled = null;
        _previous = "";
        _offset = 0;
    }

    public void Update(FlowDocument document, string text)
    {
        if (!Active || !text.StartsWith(_previous, StringComparison.Ordinal))
        {
            Reset();
            document.PagePadding = new(0);
            document.ColumnWidth = double.PositiveInfinity;
            document.LineHeight = 22;
            document.Blocks.Clear();
            Active = true;
        }
        _previous = text;
        var tail = text[_offset..];
        var nodes = MarkdownMessageDocument.Parse(tail);
        int freeze = Math.Max(0, nodes.Count - 2);
        if (freeze > 0 && nodes.Any(n => n is LinkReferenceDefinitionGroup)) freeze = 0;
        var start = _settled;
        while (document.Blocks.LastBlock is { } last && last != start)
            document.Blocks.Remove(last);
        MarkdownMessageDocument.AddBlocks(nodes, document.Blocks);
        if (start == null && document.Blocks.FirstBlock is { } first && first.Margin.Top != 0)
            first.Margin = new(first.Margin.Left, 0, first.Margin.Right, first.Margin.Bottom);

        if (freeze == 0) return;
        var boundary = nodes[freeze].Span.Start;
        if (boundary <= 0 || boundary > tail.Length) return;
        while (boundary > 0 && tail[boundary - 1] is not ('\r' or '\n')) boundary--;
        if (boundary <= nodes[freeze - 1].Span.End) return;
        var cursor = start;
        for (int i = 0; i < freeze; i++)
        {
            cursor = cursor is null ? document.Blocks.FirstBlock : cursor.NextBlock;
            if (cursor is null) return;
        }
        _settled = cursor;
        _offset += boundary;
    }
}
