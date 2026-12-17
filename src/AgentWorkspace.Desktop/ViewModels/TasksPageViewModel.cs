using System.Collections.ObjectModel;
using AgentWorkspace.Domain;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class TasksPageViewModel(ShellViewModel shell) : PageViewModel(shell)
{
    [ObservableProperty] private CollaborationRun? _selectedRun;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDeliveryFiles))]
    private IReadOnlyList<RunDeliveryFile> _deliveryFiles = [];
    public ObservableCollection<CollaborationRun> Runs { get; } = [];
    public ObservableCollection<TaskItemViewModel> Tasks { get; } = [];
    public bool HasRuns => Runs.Count > 0;
    public bool HasDeliveryFiles => DeliveryFiles.Count > 0;
    public string Status => Labels.Status(SelectedRun?.Status);
    public string Usage => SelectedRun is null ? "暂无任务" : $"执行 {SelectedRun.ExecutionCount}/{SelectedRun.Limits.MaxExecutions} · 请求 {SelectedRun.ModelRequestCount}/{SelectedRun.Limits.MaxModelRequests} · 工具 {SelectedRun.ToolCallCount}/{SelectedRun.Limits.MaxToolCalls}";
    public string TokenUsage => SelectedRun?.UsageKnown == true ? $"模型报告：输入 {SelectedRun.InputTokens:N0} / 输出 {SelectedRun.OutputTokens:N0} token；未估算金额" : "未获得真实token用量；演示与外部未知用量不显示为零费用";
    partial void OnSelectedRunChanged(CollaborationRun? value) => RefreshTasks();
    public void Refresh()
    {
        var old = SelectedRun?.Id;
        Runs.Clear(); foreach (var run in Shell.State.Runs.OrderByDescending(r => r.CreatedUtc)) Runs.Add(run);
        SelectedRun = Runs.FirstOrDefault(r => r.Id == old) ?? Runs.FirstOrDefault();
        OnPropertyChanged(nameof(HasRuns));
        RefreshTasks();
    }
    private void RefreshTasks()
    {
        Tasks.Clear(); foreach (var task in SelectedRun?.Tasks ?? []) Tasks.Add(new(task, Shell.State));
        var files = RunDeliveryFile.From(SelectedRun, Shell.State);
        if (!DeliveryFiles.SequenceEqual(files)) DeliveryFiles = files;
        OnPropertyChanged(nameof(Status)); OnPropertyChanged(nameof(Usage)); OnPropertyChanged(nameof(TokenUsage));
    }
}
