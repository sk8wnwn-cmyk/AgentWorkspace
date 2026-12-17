using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Application;

public sealed partial class WorkspaceEngine
{
    private const string ExternalOutcomeUnknown =
        "外部任务可能已经执行。请从群文件位置核对原会话和工作目录。需要重新执行时，先停止，再发起新任务。";

    private static bool UsesExternalRuntime(AgentDefinition? agent) =>
        agent is not null && (agent.Seat?.IsExternal == true || agent.Runtime is RuntimeKind.LocalProcess or RuntimeKind.Remote);

    private static bool IsExternalSeatEngine(string? engine) =>
        SeatEngines.IsExternal(engine);

    private static ExecutionRuntimeKind ClassifyExecutionRuntime(AgentDefinition agent) =>
        agent.Seat?.Engine is "dsh" or "dsh-desktop" ? ExecutionRuntimeKind.Dsh :
        agent.Seat?.Engine == "codex" ? ExecutionRuntimeKind.Codex :
        SeatEngines.IsTextCli(agent.Seat?.Engine) ? ExecutionRuntimeKind.LocalProcess :
        agent.Runtime == RuntimeKind.LocalProcess ? ExecutionRuntimeKind.LocalProcess :
        agent.Runtime == RuntimeKind.Remote ? ExecutionRuntimeKind.Remote :
        ExecutionRuntimeKind.Application;

    private static bool NeedsExternalRecovery(WorkTask task, AgentDefinition? agent, IReadOnlyCollection<ProviderConnection>? providers = null)
    {
        if (task.Dispatch is { } dispatch) return dispatch.State == ExternalDispatchState.PossiblySent;
        bool unconfirmedTurn = task.ExecutionId is not null &&
            (task.Status is WorkStatus.Running or WorkStatus.Failed or WorkStatus.Interrupted ||
             task.Status is WorkStatus.Pending or WorkStatus.Ready && task.Result.Length == 0);
        if (!unconfirmedTurn) return false;
        if (task.ExecutionRuntime is { } recordedRuntime)
            return recordedRuntime != ExecutionRuntimeKind.Application;

        // Legacy records without ExecutionRuntime or Dispatch: confirm internal application origin before allowing retry.
        if (!string.IsNullOrEmpty(task.EngineSessionId) || IsExternalSeatEngine(task.SessionEngine)) return true;
        if (agent is null || UsesExternalRuntime(agent) || !agent.IsApplicationAgent) return true;
        if (task.SessionEngine is null) return false;
        bool confirmedProvider = task.SessionEngine == "demo" ||
            agent.ProviderId == task.SessionEngine ||
            (agent.Seat is { IsExternal: false } seat && seat.Engine == task.SessionEngine) ||
            providers?.Any(p => p.Id == task.SessionEngine) == true;
        return !confirmedProvider;
    }

    private WorkTask? FindUncertainExternalTask(CollaborationRun run) =>
        run.Tasks.FirstOrDefault(t => NeedsExternalRecovery(t, _state.Agents.FirstOrDefault(a => a.Id == t.AgentId), _state.Providers));

    private ProviderConnection? FindExecutionProvider(AgentDefinition agent) =>
        _state.Providers.FirstOrDefault(p => p.Id == agent.ProviderId && p.Enabled) ??
        (agent.Runtime == RuntimeKind.BuiltIn ? null : _state.Providers.FirstOrDefault(p => p.Id == "demo"));

    private bool CanReadOriginalResult(CollaborationRun run, WorkTask task)
    {
        var agent = _state.Agents.FirstOrDefault(a => a.Id == task.AgentId && a.Enabled);
        return task.ExecutionId is not null && task.InputRevision == run.InputRevision && agent is not null &&
            (task.ExecutionRuntime is null || task.ExecutionRuntime == ClassifyExecutionRuntime(agent)) &&
            (task.SessionEngine is null || task.SessionEngine == agent.Seat?.Engine) &&
            (task.ExecutionWorkspace is null || string.Equals(task.ExecutionWorkspace, agent.WorkspacePath, StringComparison.OrdinalIgnoreCase)) &&
            FindExecutionProvider(agent) is { } provider && _runtime(agent, provider) is IExternalTurnRecovery;
    }

    private async Task MarkExternalDispatchAsync(string runId, ExecutionRequest request, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var run = _state.Runs.First(r => r.Id == runId);
            var task = run.Tasks.First(t => t.Id == request.Task.Id);
            if (!Current(run, request) || task.ExecutionId != request.ExecutionId)
                throw new OperationCanceledException(ct);
            var dispatch = task.Dispatch;
            Require(dispatch is { State: ExternalDispatchState.Prepared } && dispatch.Generation == request.Generation,
                "外部执行的发送边界已提交或已过期。", "DuplicateExternalDispatch");
            task.Dispatch = dispatch! with { State = ExternalDispatchState.PossiblySent };
            Commit();
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> RecoverExternalTurnAsync(string runId, ExecutionRequest request, IAgentRuntime runtime, CancellationToken ct)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            var text = runtime is IExternalTurnRecovery reader
                ? await reader.ReadOriginalResultAsync(request, deadline.Token)
                : null;
            Require(!string.IsNullOrWhiteSpace(text) && text.Length <= 64_000, ExternalOutcomeUnknown, "ExternalOutcomeUnknown");
            await CompleteTaskAsync(runId, request, text!, false, ct, recovered: true);
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            await _gate.WaitAsync();
            try
            {
                var run = _state.Runs.First(r => r.Id == runId);
                var task = run.Tasks.First(t => t.Id == request.Task.Id);
                if (Current(run, request) && task.ExecutionId == request.ExecutionId)
                {
                    run.Status = RunStatus.Interrupted;
                    run.InterruptedSinceUtc = _clock.UtcNow;
                    run.StatusReason = ExternalOutcomeUnknown;
                    task.Status = WorkStatus.Interrupted;
                    task.Error = e is DomainException error && error.Code != "ExternalOutcomeUnknown"
                        ? PublicExecutionText.Clean(error.Message)
                        : ExternalOutcomeUnknown;
                    AddLog(run, task, "结果核对", task.Error, "Warning");
                    Commit();
                }
            }
            finally { _gate.Release(); }
            return false;
        }
    }
}
