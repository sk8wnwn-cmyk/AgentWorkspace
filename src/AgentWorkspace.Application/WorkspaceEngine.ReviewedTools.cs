using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Application;

public sealed partial class WorkspaceEngine
{
    private async Task RecordReviewedOperationAsync(string runId, ExecutionRequest request, ReviewedOperation change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var run = _state.Runs.Single(r => r.Id == runId);
            var task = run.Tasks.Single(t => t.Id == request.Task.Id);
            if (!Current(run, request) || task.ExecutionId != request.ExecutionId ||
                task.Status != WorkStatus.Running) throw new OperationCanceledException(ct);
            Require(SeatEngines.UsesReviewedTools(request.Agent.Seat) &&
                (request.Agent.Seat!.Permission == SeatEngines.ReviewedTools || change.Tool is "read" or "list"),
                "当前席位未获此工具权限。", "ToolDenied");
            var steps = task.ReviewedOperations;
            if (change.Step == ReviewedStep.Requested)
            {
                Require(run.ToolCallCount < run.Limits.MaxToolCalls, "本轮工具次数已用完。", "BudgetExceeded");
                Require(change.Tool is "read" or "list" or "write" or "command" &&
                    !steps.Any(s => s.Id == change.Id || s.Step == ReviewedStep.Started),
                    "工具请求重复或结果未确认。", "ToolDenied");
                if (task.Stage == DialogueStage.Review && change.Tool == "read")
                {
                    var delivered = run.Tasks.Where(t => t.Stage == DialogueStage.Execute && t.Status == WorkStatus.Succeeded)
                        .SelectMany(t => t.Deliveries)
                        .Where(f => string.Equals(f.RelativePath.Replace('/', Path.DirectorySeparatorChar),
                            change.Path, StringComparison.OrdinalIgnoreCase));
                    Require(delivered.All(f => f.Sha256 == change.Sha256), "文件自交付后已变化，请重新核验。", "DeliveryChanged");
                }
                run.ToolCallCount++;
                steps.Add(change);
            }
            else
            {
                var last = steps.LastOrDefault();
                Require(last is not null && last == (change with { Step = last.Step, ExitCode = null }) &&
                    (last.Step, change.Step) is (ReviewedStep.Requested, ReviewedStep.Started or ReviewedStep.Rejected)
                        or (ReviewedStep.Started, ReviewedStep.Completed), "工具请求已过期。", "ToolDenied");
                steps[^1] = change;
                // The CLI proposes text only. The uncertain side effect starts here, before local execution.
                if (change.Tool is "write" or "command")
                    task.Dispatch = new(change.Step == ReviewedStep.Started
                        ? ExternalDispatchState.PossiblySent : ExternalDispatchState.Prepared, request.Generation);
            }
            var label = change.Tool switch { "read" => "读取文件", "list" => "列出目录", "write" => "写入文件", _ => "执行命令" };
            var status = change.Step switch
            {
                ReviewedStep.Requested => "等待审批", ReviewedStep.Rejected => "已拒绝", ReviewedStep.Started => "执行中",
                _ => change.ExitCode is null or 0 ? "已完成" : $"退出码 {change.ExitCode}"
            };
            UpdateProgress(request.ExecutionId, status, new(change.Id, label, status, change.Path));
            AddLog(run, task, "工具", $"{label} · {status}");
            Commit();
        }
        finally { _gate.Release(); }
    }

    private static List<WorkspaceDelivery> VerifiedToolFiles(string workspace, WorkTask task)
    {
        var files = new List<WorkspaceDelivery>();
        foreach (var step in task.ReviewedOperations.Where(s => s is { Tool: "write", Step: ReviewedStep.Completed })
            .GroupBy(s => s.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()))
        {
            Require(files.Count < 24, "单步交付文件超过 24 项。");
            var file = VerifyDelivery(workspace, step.Path);
            Require(file.Sha256 == step.Sha256, "工作区文件在写入后已变化，请核对后继续。", "DeliveryChanged");
            files.Add(file);
        }
        return files;
    }

    private void ReconcileReviewedWrites(CollaborationRun run)
    {
        foreach (var task in run.Tasks.Where(t => t.Dispatch?.State == ExternalDispatchState.PossiblySent))
        {
            if (task.ReviewedOperations.LastOrDefault() is not { Step: ReviewedStep.Started } pending) continue;
            Require(pending.Tool == "write" && task.ExecutionWorkspace is not null,
                "命令已启动，退出结果未知。请核对工作目录后手动重跑本步或停止，不会自动重放。", "ExternalOutcomeUnknown");
            var file = VerifyDelivery(task.ExecutionWorkspace!, pending.Path);
            Require(file.Sha256 == pending.Sha256, "写入结果未确认，请先核对工作区。", "ExternalOutcomeUnknown");
            task.ReviewedOperations[^1] = pending with { Step = ReviewedStep.Completed };
            task.Dispatch = task.Dispatch! with { State = ExternalDispatchState.Prepared };
            AddLog(run, task, "结果核对", "已核对上次写入的文件哈希，无需重复写入。");
            Commit();
        }
    }
}
