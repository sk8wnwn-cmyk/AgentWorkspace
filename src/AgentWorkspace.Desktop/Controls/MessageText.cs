using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Navigation;

namespace AgentWorkspace.Desktop.Controls;

/// <summary>Selectable Markdown with incremental document updates while a reply streams.</summary>
public sealed class MessageText : RichTextBox
{
    public static readonly DependencyProperty BodyProperty = DependencyProperty.Register(nameof(Body), typeof(string),
        typeof(MessageText), new PropertyMetadata("", (sender, _) => ((MessageText)sender).UpdateBody()));
    public static readonly DependencyProperty IsStreamingProperty = DependencyProperty.Register(nameof(IsStreaming), typeof(bool),
        typeof(MessageText), new PropertyMetadata(false, (sender, _) => ((MessageText)sender).UpdateBody()));
    public string Body { get => (string)GetValue(BodyProperty); set => SetValue(BodyProperty, value); }
    public bool IsStreaming { get => (bool)GetValue(IsStreamingProperty); set => SetValue(IsStreamingProperty, value); }

    private readonly StreamingMarkdown _stream = new();
    private string? _renderedBody;

    public MessageText()
    {
        IsReadOnly = true;
        BorderThickness = new(0);
        Padding = new(0);
        IsDocumentEnabled = true;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        IsUndoEnabled = false;
        AddHandler(Hyperlink.RequestNavigateEvent, new RequestNavigateEventHandler(OpenWebLink));
    }

    private void UpdateBody()
    {
        var body = Body ?? "";
        if (IsStreaming)
        {
            if (_stream.Active && body == _renderedBody) return;
            using (DeclareChangeBlock()) _stream.Update(Document, body);
        }
        else
        {
            if (!_stream.Active && body == _renderedBody) return;
            _stream.Reset();
            Document = MarkdownMessageDocument.Render(body);
        }
        _renderedBody = body;
    }

    private void OpenWebLink(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (!MarkdownMessageDocument.IsWebLink(e.Uri)) return;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception)
        {
            if (Window.GetWindow(this)?.DataContext is ViewModels.ShellViewModel shell)
                shell.Notice = "无法打开此链接，请检查默认浏览器。";
        }
    }
}
