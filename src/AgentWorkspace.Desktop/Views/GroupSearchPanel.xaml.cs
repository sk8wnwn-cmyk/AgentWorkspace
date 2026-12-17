using System.Windows;
using System.Windows.Controls;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Views;

public partial class GroupSearchPanel : UserControl
{
    private readonly ShellViewModel _shell;
    private readonly ChatInspection _request;
    private readonly Action<MessageItemViewModel> _locate;
    private CancellationTokenSource? _pending;

    public GroupSearchPanel(ShellViewModel shell, ChatInspection request, Action<MessageItemViewModel> locate)
    {
        InitializeComponent();
        _shell = shell;
        _request = request;
        _locate = locate;
        Loaded += (_, _) => Query.Focus();
        Unloaded += (_, _) => _pending?.Cancel();
    }

    private sealed record Hit(string Id, string Sender, string Time, string Snippet);

    private async void QueryChanged(object sender, TextChangedEventArgs e)
    {
        _pending?.Cancel();
        var term = Query.Text.Trim();
        Results.ItemsSource = null;
        Status.Text = term.Length == 0 ? "输入关键词搜索本群消息" : "正在搜索…";
        if (term.Length == 0) return;
        using var pending = new CancellationTokenSource();
        _pending = pending;
        try
        {
            await Task.Delay(220, pending.Token);
            var rows = await _shell.SearchGroupAsync(_request.Group.Id, term, pending.Token);
            pending.Token.ThrowIfCancellationRequested();
            Results.ItemsSource = rows.AsEnumerable().Reverse().Select(m =>
                new Hit(m.Id, m.SenderName, m.CreatedUtc.ToLocalTime().ToString("MM-dd HH:mm"), MessageItemViewModel.SearchSnippet(m, term))).ToList();
            Status.Text = rows.Count switch { 0 => "没有匹配的消息", 50 => "显示最近 50 条匹配消息", _ => $"找到 {rows.Count} 条消息" };
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (Exception ex) { if (!pending.IsCancellationRequested) Status.Text = "搜索失败：" + ex.Message; }
        finally { if (ReferenceEquals(_pending, pending)) _pending = null; }
    }

    private async void OpenResult(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Hit hit }) return;
        _pending?.Cancel();
        using var pending = new CancellationTokenSource();
        _pending = pending;
        try
        {
            var row = await _shell.FindInFeedAsync(_request, hit.Id, pending.Token);
            if (pending.IsCancellationRequested || !IsLoaded) return;
            if (row is null) Status.Text = "这条消息已无法定位。";
            else _locate(row);
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (Exception ex) { if (!pending.IsCancellationRequested) Status.Text = "定位失败：" + ex.Message; }
        finally { if (ReferenceEquals(_pending, pending)) _pending = null; }
    }

    internal void FocusQuery() => Query.Focus();
}
