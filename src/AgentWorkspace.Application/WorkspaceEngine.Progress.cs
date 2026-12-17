using System.Text;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Application;

public sealed partial class WorkspaceEngine
{
    private sealed class LiveProgress(ChatMessage message)
    {
        internal ChatMessage Message { get; set; } = message;
        internal StringBuilder Preview { get; } = new();
    }

    private static string? RequestedModel(ExecutionRequest request)
    {
        var model = request.Agent.ModelId.Trim();
        return model is "" or "demo" or "auto" or "default" ? null : model;
    }

    private readonly Dictionary<string, LiveProgress> _liveProgress = [];

    private List<ChatMessage> ReadGroupMessages(string groupId, string? beforeId = null, string? search = null)
    {
        var page = _store.ReadMessages(groupId, beforeId, 50, search);
        for (var i = 0; i < page.Count; i++)
        {
            var message = page[i];
            if (message.Activity is { Active: true } activity && !_liveProgress.ContainsKey(message.Id))
                page[i] = message with { Activity = activity with { Active = false, Status = "已中断", Error = "本机后台已重启，请核对该次执行。" } };
        }
        return page;
    }

    private void BeginProgress(CollaborationRun run, ExecutionRequest request)
    {
        var message = new ChatMessage
        {
            Id = request.ExecutionId, GroupId = run.GroupId, RunId = run.Id, TaskId = request.Task.Id,
            SenderId = request.Agent.Id, SenderName = request.Agent.Name, Initial = request.Agent.Initial, Color = request.Agent.Color,
            ModelId = RequestedModel(request), Kind = MessageKind.Execution, Content = request.Task.Title, CreatedUtc = _clock.UtcNow,
            Activity = new(request.Task.Stage, "正在处理", true, [])
        };
        _liveProgress.Add(message.Id, new(message));
        _pendingMessages.Add(message);
    }

    private bool UpdateProgress(string executionId, string status, ExecutionOperation? operation = null)
    {
        if (!_liveProgress.TryGetValue(executionId, out var live) || live.Message.Activity is not { } activity) return false;
        var operations = activity.Operations;
        if (operation is not null)
        {
            var index = Array.FindIndex(operations, op => op.Id == operation.Id);
            var prior = index >= 0 ? operations[index] : null;
            var safe = new ExecutionOperation(operation.Id,
                string.IsNullOrWhiteSpace(operation.Action) ? prior?.Action ?? "工具操作" : PublicExecutionText.Clean(operation.Action, 100),
                operation.Status.Length == 0 ? prior?.Status ?? "已报告" : operation.Status,
                operation.Details.Length == 0 ? prior?.Details ?? "" : PublicExecutionText.Clean(operation.Details, 450),
                operation.Error.Length == 0 ? prior?.Error ?? "" : PublicExecutionText.Clean(operation.Error, 450));
            if (prior != safe)
            {
                operations = index >= 0 ? (ExecutionOperation[])operations.Clone() : [.. operations.TakeLast(39), safe];
                if (index >= 0) operations[index] = safe;
            }
        }
        var next = activity with { Status = status, Operations = operations };
        if (next == activity) return false;
        live.Message = live.Message with { Activity = next };
        _pendingMessages.Add(live.Message);
        return true;
    }

    private void EndProgress(string executionId, string status, string error = "")
    {
        if (!_liveProgress.Remove(executionId, out var live) || live.Message.Activity is not { } current) return;
        var operations = current.Operations.Select(op => op.Status is "执行中" or "等待执行"
            ? op with { Status = "结果未确认" } : op).ToArray();
        _pendingMessages.Add(live.Message with { Activity = current with { Active = false, Status = status, Error = error, Operations = operations } });
    }

    private async Task ReportRuntimeProgressAsync(string runId, ExecutionRequest request, AgentEvent item, StringBuilder result, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var run = _state.Runs.First(r => r.Id == runId);
            if (!Current(run, request) || !_liveProgress.TryGetValue(request.ExecutionId, out var live)) return;
            string? status = null;
            if (item.Kind is "text" or "preview" or "result")
            {
                if (item.Kind != "preview")
                {
                    result.Append(item.Text);
                    if (result.Length > 64_000) throw new DomainException("OutputTooLarge", "本次执行输出过长，请拆分任务。");
                }
                if (item.Kind == "result" || item.Text.Length == 0) return;
                if (item.Kind == "preview") live.Preview.Clear();
                if (live.Preview.Length + item.Text.Length > 64_000)
                    throw new DomainException("OutputTooLarge", "本次执行输出过长，请拆分任务。");
                live.Preview.Append(item.Text);
                status = "输出中";
            }
            else if (item.Kind == "thinking") status = "思考中";
            else if (item.Operation is not null) status = "执行中";
            if (status is null) return;
            if (_desktopApprovals.TryGetValue(runId, out var approval) && approval.ExecutionId == request.ExecutionId)
                status = "等待审批";
            if (UpdateProgress(request.ExecutionId, status, item.Operation)) Commit();
        }
        finally { _gate.Release(); }
    }
}
