using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Domain.Scheduling;

namespace AgentWorkspace.Desktop.ViewModels;

public enum WorkflowSignal { Idle, Running, Waiting, Complete }

public sealed record WorkflowMonitor(WorkflowSignal Signal, string Label)
{
    public static WorkflowMonitor From(CollaborationRun? run, bool connected, DesktopApprovalPrompt? approval)
    {
        if (!connected) return new(WorkflowSignal.Idle, "后台已断开");
        if (run is null) return new(WorkflowSignal.Idle, "空闲");
        return run.Status switch
        {
            RunStatus.Interrupted when RequiresOriginalResult(run) => new(WorkflowSignal.Waiting, "核对原执行结果"),
            RunStatus.Running when run.DesktopApprovalSinceUtc is not null ||
                (approval is not null && run.Tasks.Any(t => t.ExecutionId == approval.ExecutionId)) => new(WorkflowSignal.Waiting, "等待工具审批"),
            RunStatus.Running => new(WorkflowSignal.Running, RunningLabel(run)),
            RunStatus.WaitingInput when run.Tasks.Any(t => t.Id == run.DecisionTaskId && t.Coordination == CoordinatorStep.Intake)
                => new(WorkflowSignal.Waiting, "等待你补充"),
            RunStatus.WaitingInput => new(WorkflowSignal.Waiting, run.Tasks.FirstOrDefault(t => t.Id == run.DecisionTaskId)?.Stage switch
            {
                DialogueStage.Plan => "等待确认计划",
                DialogueStage.Review => "等待处理审查",
                _ => "等待输入"
            }),
            RunStatus.Paused when RunRules.IsWaitingForManualStart(run) => new(WorkflowSignal.Waiting, "等待你开始"),
            RunStatus.Pausing or RunStatus.Paused or RunStatus.Stopping => new(WorkflowSignal.Waiting, Labels.Status(run.Status)),
            RunStatus.Completed => new(WorkflowSignal.Complete, "已完成"),
            _ => new(WorkflowSignal.Idle, Labels.Status(run.Status))
        };
    }

    public static bool RequiresOriginalResult(CollaborationRun? run) =>
        run is { Status: RunStatus.Interrupted } && run.Tasks.Any(t =>
            t.Dispatch?.State == ExternalDispatchState.PossiblySent ||
            t.Dispatch is null && t.ExecutionId is not null && t.SessionEngine is not null && t.Status == WorkStatus.Interrupted);

    public static string Responsibility(CollaborationRun? run, WorkspaceState state, DesktopApprovalPrompt? approval)
    {
        if (run is null) return "";
        if (approval is not null && run.Tasks.Any(t => t.ExecutionId == approval.ExecutionId))
            return $"{approval.AgentName} · 等待你授权";

        var task = run.Status switch
        {
            RunStatus.WaitingInput => run.Tasks.FirstOrDefault(t => t.Id == run.DecisionTaskId),
            RunStatus.Running => run.Tasks.FirstOrDefault(t => t.Status == WorkStatus.Running)
                ?? run.Tasks.FirstOrDefault(t => t.Status == WorkStatus.Ready),
            RunStatus.Interrupted => run.Tasks.FirstOrDefault(t => t.Status == WorkStatus.Interrupted),
            RunStatus.Failed => run.Tasks.FirstOrDefault(t => t.Status == WorkStatus.Failed),
            _ => null
        };
        if (task is null) return run.Status == RunStatus.Running ? "等待可用执行席位" : "";
        var name = state.Agents.FirstOrDefault(a => a.Id == task.AgentId)?.Name ?? task.Title;
        if (run.Status == RunStatus.WaitingInput) return $"{name} · 等待你处理";
        return name;
    }

    private static string RunningLabel(CollaborationRun run)
    {
        if (run.Tasks.FirstOrDefault(t => t.Status == WorkStatus.Running)?.Coordination is { } step)
            return step switch
            {
                CoordinatorStep.Intake => "主控正在梳理",
                CoordinatorStep.Dispatch => "主控正在选择执行席",
                _ => "主控正在汇总"
            };
        var stages = run.Tasks.Where(t => t.Status == WorkStatus.Running).Select(t => t.Stage).Distinct().Take(2).ToArray();
        return stages.Length == 1 ? stages[0] switch
        {
            DialogueStage.Plan => "计划中",
            DialogueStage.Execute => "执行中",
            DialogueStage.Review => "审查中",
            _ => "协作中"
        } : "协作中";
    }
}
