using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using AgentWorkspace.Contracts;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Views;

public partial class TaskDeliveryPanel : UserControl
{
    private sealed record TaskRow(string Title, string State, string Error, string? ExecutionId, IReadOnlyList<RunDeliveryFile> Files);
    private IReadOnlyList<TaskRow> _rows = [];
    private readonly ShellViewModel _shell;
    private readonly ChatInspection _request;
    private readonly Action<MessageItemViewModel> _locate;
    private int _loadVersion;
    private bool _unloaded;

    public TaskDeliveryPanel(ShellViewModel shell, ChatInspection request, Action<MessageItemViewModel> locate)
    {
        InitializeComponent();
        Tag = _shell = shell;
        _request = request;
        _locate = locate;
        Loaded += async (_, _) =>
        {
            _unloaded = false;
            _shell.PropertyChanged += RefreshOnStateChanged;
            await RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            _unloaded = true;
            _loadVersion++;
            _shell.PropertyChanged -= RefreshOnStateChanged;
        };
    }

    private async void RefreshOnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.State)) await RefreshAsync();
    }

    private bool IsStillActive(int version) =>
        !_unloaded && version == _loadVersion &&
        ReferenceEquals(_shell.Inspection, _request) &&
        _shell.SelectedGroup?.Id == _request.Group.Id;

    private async Task RefreshAsync()
    {
        var version = ++_loadVersion;
        if (_request.RunId is null || _shell.SelectedGroup?.Id != _request.Group.Id)
        {
            ApplyView(null, []);
            return;
        }

        var snapshotRun = _shell.State.Runs.FirstOrDefault(r => r.Id == _request.RunId && r.GroupId == _request.Group.Id);
        if (snapshotRun is not null)
        {
            ApplyView(snapshotRun, _shell.State.Artifacts);
        }
        else if (_rows.Count == 0)
        {
            Goal.Text = "正在读取任务记录…";
            Summary.Text = "";
        }

        try
        {
            var detail = await _shell.ReadRunDetailAsync(_request.Group.Id, _request.RunId);
            if (!IsStillActive(version)) return;
            ApplyView(detail?.Run, detail?.Artifacts ?? []);
        }
        catch (Exception)
        {
            if (!IsStillActive(version)) return;
            if (snapshotRun is null) ApplyView(null, []);
        }
    }

    private void ApplyView(CollaborationRun? run, IEnumerable<ArtifactRecord> artifacts)
    {
        Goal.Text = run?.Goal ?? "当前无法读取任务记录";
        var files = RunDeliveryFile.From(run, _shell.State.Agents, artifacts);
        Summary.Text = run is null ? "" : $"{Labels.Status(run.Status)} · 交付文件 {files.Count}";
        var rows = run?.Tasks.OrderByDescending(t => t.Id == _request.TaskId).Select(task =>
        {
            var label = new TaskItemViewModel(task, _shell.State);
            return new TaskRow(task.Title, $"{label.AgentName} · {label.Status}", task.Error, task.ExecutionId,
                files.Where(file => file.TaskId == task.Id).ToArray());
        }).ToArray() ?? [];
        if (_rows.Count == rows.Length && _rows.Zip(rows).All(pair =>
            pair.First.Title == pair.Second.Title && pair.First.State == pair.Second.State && pair.First.Error == pair.Second.Error &&
            pair.First.ExecutionId == pair.Second.ExecutionId && pair.First.Files.SequenceEqual(pair.Second.Files))) return;
        Tasks.ItemsSource = _rows = rows;
    }

    private async void Locate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } button) return;
        button.IsEnabled = false;
        try
        {
            var message = await _shell.FindInFeedAsync(_request, id, CancellationToken.None);
            if (!ReferenceEquals(_request, _shell.Inspection)) return;
            if (message is null) LocationStatus.Text = "此执行没有可定位的群消息。";
            else
            {
                message.IsActivityExpanded = true;
                _locate(message);
                LocationStatus.Text = "";
            }
        }
        catch (Exception)
        {
            LocationStatus.Text = "暂时无法读取执行消息，请重试。";
        }
        finally { button.IsEnabled = true; }
    }
}
