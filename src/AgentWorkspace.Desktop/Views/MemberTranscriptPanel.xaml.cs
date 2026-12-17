using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Views;

public partial class MemberTranscriptPanel : UserControl
{
    private readonly Func<string?, Task<List<ChatMessage>>> _read;
    private readonly Func<string?> _stream;
    private readonly Func<long> _revision;
    private readonly ObservableCollection<ChatMessage> _rows = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private long _seen = -1;
    private bool _busy;
    private bool _closed;

    public MemberTranscriptPanel(string name, string group, Func<string?, Task<List<ChatMessage>>> read, Func<string?> stream, Func<long> revision)
    {
        InitializeComponent();
        _read = read; _stream = stream; _revision = revision;
        MemberName.Text = name; GroupName.Text = group; Transcript.ItemsSource = _rows;
        Older.IsEnabled = false;
        _timer.Tick += async (_, _) => await RefreshAsync(false);
        Loaded += async (_, _) => { _closed = false; _timer.Start(); await RefreshAsync(false); };
        Unloaded += (_, _) => { _closed = true; _timer.Stop(); };
    }

    private async void LoadOlder(object sender, RoutedEventArgs e) => await RefreshAsync(true);

    private async Task RefreshAsync(bool older)
    {
        if (_busy || _closed) return;
        _busy = true;
        try
        {
            var revision = _revision();
            if (older && _rows.Count > 0)
            {
                var page = await _read(_rows[0].Id);
                if (_closed) return;
                for (var i = page.Count - 1; i >= 0; i--) _rows.Insert(0, page[i]);
                Older.IsEnabled = page.Count > 0;
            }
            else if (revision != _seen)
            {
                var last = _rows.LastOrDefault()?.Id;
                var page = await _read(null);
                var additions = new List<ChatMessage>();
                while (page.Count > 0 && !_closed)
                {
                    var index = last is null ? -1 : page.FindIndex(m => m.Id == last);
                    additions.InsertRange(0, page.Skip(index + 1));
                    if (index >= 0 || last is null) break;
                    page = await _read(page[0].Id);
                }
                if (_closed) return;
                foreach (var message in additions) _rows.Add(message);
                if (last is null && _rows.Count > 0)
                {
                    Older.IsEnabled = (await _read(_rows[0].Id)).Count > 0;
                    if (!_closed) Transcript.ScrollIntoView(_rows[^1]);
                }
                _seen = revision;
            }
            var streaming = _stream();
            Status.Text = !string.IsNullOrEmpty(streaming) ? "正在输出 · " + streaming[Math.Max(0, streaming.Length - 180)..] :
                _rows.Count == 0 ? "这个成员尚无已记录的任务输入。" : "";
        }
        catch (Exception ex) { if (!_closed) Status.Text = "暂时无法读取子对话：" + ex.Message; }
        finally { _busy = false; }
    }
}
