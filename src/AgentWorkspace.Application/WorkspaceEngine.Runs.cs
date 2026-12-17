using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Domain.Scheduling;

namespace AgentWorkspace.Application;

public sealed partial class WorkspaceEngine
{
    private bool SendMessage(SendMessageRequest request, List<string> startRuns)
    {
        Require(!string.IsNullOrWhiteSpace(request.Content) && request.Content.Length <= 16000, "消息需要1至16,000个字符。");
        var group = RequireVisibleGroup(request.GroupId);
        var mentions = request.Mentions ?? [];
        Require(mentions.All(group.MemberIds.Contains), "提及的成员已不在群中。");
        var active = _state.Runs.FirstOrDefault(r => r.Id == group.ActiveRunId && !RunRules.IsTerminal(r.Status));
        if ((request.Mode == InputMode.Discussion || active is null || !IsCoordinatorClarification(active)) &&
            mentions.Count == 0 && RunRules.IsAcknowledgement(request.Content))
        {
            _pendingMessages.Add(new() { GroupId = group.Id, Kind = MessageKind.User, Content = request.Content.Trim(), ReplyToId = request.ReplyToId, CreatedUtc = _clock.UtcNow });
            AddLog(null, null, "参考消息", "纯确认消息仅保存，不触发执行；包含新要求的完整消息不适用此规则。");
            return true;
        }
        if (request.Mode == InputMode.NewTask) Require(active is null, "该群已有未结束任务。请补充当前任务，或先停止再新建。", "RunAlreadyActive");
        CollaborationRun? run = active;
        if (request.Mode == InputMode.NewTask || request.Mode == InputMode.Supplement && active is null)
        {
            Require(group.CoordinatorId is not null || !RequiresCoordinator(group),
                "请先配置主控席，再发起协作任务。草稿仍保留。", "CoordinatorRequired");
            run = new() { GroupId = group.Id, Goal = request.Content.Trim(), Limits = WireJson.Clone(_state.Settings.DefaultLimits), CreatedUtc = _clock.UtcNow };
            if (group.CoordinatorId is not null) StartCoordinatorRun(group, run);
            else BuildLegacyRun(group, run, mentions);
            RunRules.ValidateGraph(run.Tasks);
            if (!group.AutoCollaborate) { run.Status = RunStatus.Paused; run.StatusReason = RunRules.ManualStartReason; }
            else { run.StartedUtc = _clock.UtcNow; }
            _state.Runs.Add(run); group.ActiveRunId = run.Id;
            AddLog(run, null, "任务", $"已创建{run.Tasks.Count}个依赖工作项；执行上限{run.Limits.MaxExecutions}次。");
            if (run.Status == RunStatus.Running) startRuns.Add(run.Id);
        }
        else if (request.Mode == InputMode.Supplement && run is not null)
        {
            if (IsCoordinatorClarification(run)) AnswerCoordinator(run, request.Content.Trim(), startRuns);
            else SupplementRunGoal(group, run, request.Content.Trim(), startRuns);
        }
        _pendingMessages.Add(new() { GroupId = group.Id, RunId = request.Mode == InputMode.Discussion ? null : run?.Id,
            Kind = MessageKind.User, Content = request.Content.Trim(), ReplyToId = request.ReplyToId, Mentions = mentions, CreatedUtc = _clock.UtcNow });
        if (request.Mode == InputMode.Discussion)
        {
            AddLog(active, null, "群聊", "消息按仅讨论保存，未触发Agent执行。");
            return true;
        }
        return false;
    }

    private void BuildLegacyRun(ChatGroup group, CollaborationRun run, IReadOnlyCollection<string> mentions)
    {
            var members = GroupCollaborators(group).ToList();
            if (group.DialogueWorkflow) members = members.OrderBy(a => a.Seat!.Stage).ToList();
            if (mentions.Count > 0 && !group.DialogueWorkflow) members = members.Where(a => mentions.Contains(a.Id)).ToList();
            Require(members.Count > 0, "请先添加至少一位可用Agent。");
            string? previous = null;
            foreach (var agent in members)
            {
                var task = new WorkTask { Title = agent.Role switch { "规划" => "规划与分工", "审核" => "审核与验收", _ => "执行与交付" },
                    Stage = agent.Seat?.Stage, AgentId = agent.Id, Dependencies = previous is null ? [] : [previous], Acceptance = agent.Role == "审核" ? "明确审核结论，并引用前序产物中的具体结果。" : "提供与目标对应的具体可检查结果。" };
                run.Tasks.Add(task); previous = task.Id;
            }
    }

    private void SupplementRunGoal(ChatGroup group, CollaborationRun run, string content, List<string> startRuns)
    {
        bool waitingForStart = RunRules.IsWaitingForManualStart(run);
        Require(RunRules.CanSupplementGoal(group, run),
            "请使用群内决策按钮修改计划或重新发起任务；普通发言请切换为「自由讨论」。");
            Require(FindUncertainExternalTask(run) is null, ExternalOutcomeUnknown, "ExternalOutcomeUnknown");
            run.InputRevision++; run.Generation++;
            run.Goal += "\n\n补充要求：" + content;
            Require(run.Goal.Length <= 32000, "本轮目标过长，请停止并拆分为新任务。");
            foreach (var task in run.Tasks)
            {
                task.Status = WorkStatus.Pending; task.Revision++; task.Result = ""; task.Error = "";
                task.ArtifactId = null; task.ToolArtifactIds.Clear(); task.Deliveries.Clear(); task.DeliveryWorkspace = null;
                task.ExecutionId = null; task.ExecutionRuntime = null; task.Dispatch = null;
            }
        if (waitingForStart)
        {
            AddLog(run, null, "输入更新", $"待开始任务的目标已更新至第 {run.InputRevision} 版。");
            return;
        }
            run.Status = RunStatus.Running; run.StatusReason = "已更新目标，旧版本输出不会覆盖当前任务。";
            if (_runCancellation.TryGetValue(run.Id, out var cancellation)) cancellation.Cancel();
            AddLog(run, null, "输入更新", $"目标版本更新至{run.InputRevision}，保留已消耗预算。");
            startRuns.Add(run.Id);
    }

    private void ControlRun(RunRequest request, List<string> startRuns)
    {
        var run = _state.Runs.FirstOrDefault(r => r.Id == request.RunId) ?? throw new DomainException("RunMissing", "任务不存在。");
        RequireVisibleGroup(run.GroupId);
        if (request.Action == "stop")
        {
            if (RunRules.IsTerminal(run.Status)) return;
            run.Generation++; run.Status = RunStatus.Stopped; run.StatusReason = "用户停止了本轮协作。"; run.EndedUtc = _clock.UtcNow;
            if (run.Tasks.Any(t => _state.Agents.Any(a => a.Id == t.AgentId && a.Runtime == RuntimeKind.Remote)))
                run.StatusReason = "已停止本机派发和接收；远程服务内部取消能力未验证，可能仍在执行。";
            if (run.Tasks.Any(t => t.Status == WorkStatus.Running && _state.Agents.Any(a => a.Id == t.AgentId && a.Seat?.Engine is "dsh" or "dsh-desktop")))
                run.StatusReason = "群聊已停止派发，正在取消 DSH 后台请求。";
            foreach (var task in run.Tasks.Where(t => t.Status != WorkStatus.Succeeded)) task.Status = WorkStatus.Cancelled;
            if (_runCancellation.TryGetValue(run.Id, out var stop)) stop.Cancel();
            AddLog(run, null, "停止", "已取消待派发工作；旧代次回调不会重新开启任务。");
        }
        else if (request.Action == "pause")
        {
            if (run.Status != RunStatus.Running) return;
            run.Status = RunStatus.Pausing; run.StatusReason = "已阻止新派发，正在取消当前请求。";
            if (_runCancellation.TryGetValue(run.Id, out var pause)) pause.Cancel();
            else { run.Status = RunStatus.Paused; run.StatusReason = "已暂停。"; }
            AddLog(run, null, "暂停", run.StatusReason);
        }
        else if (request.Action == "resume")
        {
            if (run.Status == RunStatus.Running) return;
            Require(run.Status != RunStatus.Pausing, "后台正在暂停，请等待当前执行退出。", "RunBusy");
            Require(run.DecisionTaskId is null, "请先处理本轮待确认事项。");
            Require(!RunRules.IsTerminal(run.Status), "已结束任务不能直接恢复，请新建任务。");
            ReconcileReviewedWrites(run);
            var uncertain = FindUncertainExternalTask(run);
            if (uncertain is not null) Require(CanReadOriginalResult(run, uncertain), ExternalOutcomeUnknown, "ExternalOutcomeUnknown");
            if (run.Status == RunStatus.Interrupted)
            {
                var interrupted = run.InterruptedSinceUtc;
                if (interrupted is null && run.Tasks.Any(t => t.Status is WorkStatus.Failed or WorkStatus.Interrupted &&
                    _state.Agents.Any(a => a.Id == t.AgentId && a.Seat?.Engine == "dsh-desktop")))
                    interrupted = _store.ReadActivity(new(run.Id)).LastOrDefault(e => e.Category == "执行中断")?.CreatedUtc;
                var startBoundary = run.StartedUtc ?? run.CreatedUtc;
                if (interrupted is { } since && since >= startBoundary && _clock.UtcNow > since)
                    run.DecisionWait += _clock.UtcNow - since;
                run.InterruptedSinceUtc = null;
            }
            bool firstManualStart = RunRules.IsWaitingBeforeFirstExecution(run);
            if (uncertain is null)
                Require(RunRules.CheckBudget(run, _clock.UtcNow) is null, "本轮已达到限额，请停止并新建范围更小的任务。", "BudgetExceeded");
            if (firstManualStart) run.StartedUtc = _clock.UtcNow;
            foreach (var task in run.Tasks.Where(t => t.Status is WorkStatus.Interrupted or WorkStatus.Failed or WorkStatus.WaitingInput))
            { task.Status = WorkStatus.Pending; task.Error = ""; }
            run.Generation++; run.Status = RunStatus.Running; run.StatusReason = "";
            if (_runCancellation.TryGetValue(run.Id, out var resume)) resume.Cancel();
            AddLog(run, uncertain, "恢复", uncertain is null ? "用户明确恢复协作，原预算计数继续保留。" : "正在核对外部会话的原轮结果。");
            startRuns.Add(run.Id);
        }
        else if (request.Action == "retry")
        {
            Require(run.Status == RunStatus.Interrupted, "仅已中断的任务可重跑当前中断步骤。");
            Require(run.DecisionTaskId is null, "请先处理本轮待确认事项。");
            var interrupted = run.InterruptedSinceUtc;
            var startBoundary = run.StartedUtc ?? run.CreatedUtc;
            if (interrupted is { } since && since >= startBoundary && _clock.UtcNow > since)
                run.DecisionWait += _clock.UtcNow - since;
            run.InterruptedSinceUtc = null;
            Require(RunRules.CheckBudget(run, _clock.UtcNow) is null, "本轮已达到限额，请停止并新建范围更小的任务。", "BudgetExceeded");
            var resetTasks = run.Tasks.Where(t => t.Status is WorkStatus.Interrupted or WorkStatus.Failed).ToList();
            Require(resetTasks.Count > 0, "当前没有待重跑的中断步骤。");
            foreach (var task in resetTasks)
            {
                task.Status = WorkStatus.Pending;
                task.Revision++;
                task.Error = "";
                task.ArtifactId = null;
                task.ReviewedOperations.Clear();
                task.ToolArtifactIds.Clear();
                task.Deliveries.Clear();
                task.DeliveryWorkspace = null;
                task.ExecutionId = null;
                task.ExecutionRuntime = null;
                task.SessionEngine = null;
                task.EngineSessionId = null;
                task.Dispatch = null;
            }
            run.Generation++;
            run.Status = RunStatus.Running;
            run.StatusReason = "";
            AddLog(run, resetTasks[0], "重跑本步", "用户确认已核对状态，保留前置已完成步骤与预算，重跑当前中断步骤。");
            startRuns.Add(run.Id);
        }
        else throw new DomainException("ValidationFailed", "未知运行控制操作。");
    }
}
