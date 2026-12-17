using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Domain.Scheduling;

namespace AgentWorkspace.Application;

public sealed partial class WorkspaceEngine
{
    private sealed record CoordinatorAdvice(string Action, string? Planner = null, string? Executor = null,
        string? Reviewer = null, string? Text = null);
    private sealed record ValidatedAdvice(string Text, Action? Apply = null);

    private bool RequiresCoordinator(ChatGroup group) => _enforceCoordinator &&
        GroupCollaborators(group).Any(a => a.Seat?.IsExternal == true || a.Runtime != RuntimeKind.BuiltIn ||
            _state.Providers.Any(p => p.Id == a.ProviderId && p.Kind != ProviderKind.Demo));

    private IEnumerable<AgentDefinition> GroupCollaborators(ChatGroup group) =>
        group.MemberIds.Where(id => id != group.CoordinatorId)
            .Select(id => _state.Agents.FirstOrDefault(a => a.Id == id && a.Enabled))
            .OfType<AgentDefinition>();

    private static DialogueStage? CollaboratorStage(AgentDefinition agent) => agent.Seat?.Stage ?? (agent.Role switch
    {
        "规划" or "计划" => DialogueStage.Plan,
        "执行" => DialogueStage.Execute,
        "审核" or "审查" => DialogueStage.Review,
        _ => null
    });

    private void ConfigureCoordinator(ChatGroup group, CoordinatorConfig config)
    {
        Require(!_state.Runs.Any(r => r.GroupId == group.Id && !RunRules.IsTerminal(r.Status)),
            "请先结束当前任务，再更改主控席。", "RunAlreadyActive");
        Require(config.RequestLimit is >= 3 and <= 24 && config.Model.Length <= 128, "主控请求上限为 3–24 次，模型 ID 最长 128 字。");
        Require(group.MemberIds.Count(id => id != group.CoordinatorId) < ChatGroup.MaxMembers, "主控席计入群容量。请保留一个席位。");
        var previous = _state.Agents.FirstOrDefault(a => a.Id == group.CoordinatorId && a.SeatGroupId == group.Id);
        var initial = previous ?? new AgentDefinition
        {
            Name = "主控席", Role = "主控", Initial = "主", Color = "#E1EAFB", SeatGroupId = group.Id,
            SystemPrompt = "你负责澄清、分工与总结群组任务。根据程序提供的数据输出结构化建议。", ConfigVersion = 0
        };
        var agent = WithCoordinatorEngine(group, initial, config,
            initial.Seat?.Engine == config.Connection || initial.ProviderId == config.Connection ? initial.ContextWindow : null);
        if (previous is null) _state.Agents.Add(agent); else _state.Agents[_state.Agents.IndexOf(previous)] = agent;
        group.CoordinatorId = agent.Id;
        group.CoordinatorRequestLimit = config.RequestLimit;
        group.MemberIds.Remove(agent.Id);
        group.MemberIds.Insert(0, agent.Id);
    }

    private AgentDefinition WithCoordinatorEngine(ChatGroup group, AgentDefinition agent, CoordinatorConfig config, int? context)
    {
        var engine = config.Connection;
        bool external = SeatEngines.IsExternal(engine);
        var provider = external ? null : _state.Providers.FirstOrDefault(p => p.Id == engine && p.Enabled);
        Require(engine != "dsh-desktop", "已有桌面会话不能绑定到主控席。");
        Require(external ? Directory.Exists(group.Workspace) : provider is not null, external
            ? "使用外部主控时，请先选择共享工作目录。"
            : "请选择已启用的模型连接。", "CoordinatorProviderMissing");
        var model = config.Model.Trim();
        var source = config.ModelSource.Trim();
        var effort = config.ReasoningEffort.Trim();
        Require(source.Length <= 128 && effort.Length <= 32, "主控模型来源或思考强度格式无效。");
        var permission = SeatEngines.PermissionFor(engine, config.Permission);
        Require(SeatEngines.CanUseMode(engine, config.NativeMode), "主控引擎不支持此权限模式。");
        Require(permission != SeatEngines.ReviewedTools || Directory.Exists(group.Workspace), "群聊审批需要有效的共享工作目录。");
        bool keep = external && agent.Seat?.Engine == engine && agent.WorkspacePath == group.Workspace &&
            agent.Seat.Permission == permission && agent.Seat.NativeMode == config.NativeMode &&
            agent.Seat.ModelSource == source && (engine == "dsh" || agent.Seat.Model == model);
        return agent with
        {
            Enabled = true, WorkspacePath = external || permission == SeatEngines.ReviewedTools ? group.Workspace : "",
            ProviderId = provider?.Id ?? "demo", ModelId = model.Length > 0 ? model : provider?.DefaultModel ?? "",
            ReasoningEffort = effort, ContextWindow = context, ConfigVersion = agent.ConfigVersion + 1,
            Seat = external || permission != "official" ? new DialogueSeat
            {
                Id = agent.Id, Name = agent.Name, Engine = engine, ModelSource = source, Model = model,
                ReasoningEffort = effort, ContextWindow = context, Permission = permission, NativeMode = config.NativeMode
            } : null,
            SessionId = keep ? agent.SessionId : ""
        };
    }

    private void StartCoordinatorRun(ChatGroup group, CollaborationRun run)
    {
        var members = GroupCollaborators(group).Select(CollaboratorStage).ToHashSet();
        Require(members.Contains(DialogueStage.Plan) && members.Contains(DialogueStage.Execute) && members.Contains(DialogueStage.Review),
            "请给协作群配置计划、执行和审核席位。", "CoordinatorTeamMissing");
        Require(AvailableExecutors(group).Any(), "当前没有可用的执行席，请检查席位及模型连接。", "InvalidCoordinatorSeat");
        var coordinator = _state.Agents.FirstOrDefault(a => a.Id == group.CoordinatorId && a.Enabled && a.SeatGroupId == group.Id);
        Require(coordinator is not null && FindExecutionProvider(coordinator) is not null && group.MemberIds.Contains(coordinator.Id),
            "主控席的模型连接不可用，请重新配置。", "CoordinatorProviderMissing");
        Require(group.CoordinatorRequestLimit >= 3, "请先把主控请求上限设为至少 3 次，以覆盖规划、派发和交付汇总。", "CoordinatorBudgetRequired");
        run.CoordinatorRequestLimit = group.CoordinatorRequestLimit;
        run.Tasks.Add(new() { Title = "梳理目标与分工", AgentId = coordinator!.Id, Coordination = CoordinatorStep.Intake });
    }

    private bool IsCoordinatorClarification(CollaborationRun run) => run.Status == RunStatus.WaitingInput &&
        run.Tasks.Any(t => t.Id == run.DecisionTaskId && t.Coordination == CoordinatorStep.Intake);

    private void AnswerCoordinator(CollaborationRun run, string answer, List<string> startRuns)
    {
        var task = run.Tasks.Single(t => t.Id == run.DecisionTaskId);
        run.Goal += "\n\n用户补充：" + answer;
        Require(run.Goal.Length <= 32000, "本轮目标过长，请停止并拆分为新任务。");
        if (run.DecisionSinceUtc is { } since && _clock.UtcNow > since) run.DecisionWait += _clock.UtcNow - since;
        run.DecisionSinceUtc = null;
        run.DecisionTaskId = null;
        run.InputRevision++;
        run.Generation++;
        ResetWorkflowSteps([task]);
        run.Status = RunStatus.Running;
        run.StatusReason = "补充要求已交回主控席。";
        startRuns.Add(run.Id);
    }

    private List<ModelMessage> BuildCoordinatorContext(CollaborationRun run, WorkTask task)
    {
        var group = FindGroup(run.GroupId);
        if (task.Coordination == CoordinatorStep.Delivery)
        {
            var evidence = run.Tasks.Where(t => t.Stage is DialogueStage.Execute or DialogueStage.Review)
                .Where(t => t.Status == WorkStatus.Succeeded)
                .Select(t => $"{t.Title}\n{t.Result[..Math.Min(3500, t.Result.Length)]}\n核验交付：{string.Join("、", t.Deliveries.Select(f => f.RelativePath))}");
            return [
                new("system", """你是群组主控席。根据已审核结果总结实际交付与验证范围。只返回 JSON {"action":"deliver","text":"简明交付汇总"}。如需工具核对证据，先完成核对再输出最终 JSON，不补造证据。"""),
                new("user", $"用户目标：\n{run.Goal}\n\n已完成的工作项：\n{string.Join("\n\n", evidence)}")
            ];
        }
        if (task.Coordination == CoordinatorStep.Dispatch)
        {
            var candidates = AvailableExecutors(group).Select(agent => new
            {
                id = agent.Id,
                name = agent.Name,
                stage = DialogueStage.Execute,
                engine = agent.Seat?.Engine ?? "application",
                model = agent.Seat?.Model ?? agent.ModelId,
                permission = agent.Seat?.Permission
            }).ToArray();
            Require(candidates.Length > 0, "当前没有可用的执行席，请检查席位及模型连接。", "InvalidCoordinatorSeat");
            return [
                new("system", """你是群组主控席。严格按照用户已批准的计划，从候选执行席中选一个最合适的执行者。只返回 {"action":"dispatch","executor":"候选执行席 ID","text":"选择理由"}。需要工具时先核对，再返回最终 JSON。不得改写计划或代替执行席执行任务。"""),
                new("user", $"用户目标：\n{run.Goal}\n\n用户已批准的计划：\n{run.ApprovedPlan}\n\n候选成员：{JsonSerializer.Serialize(candidates, WireJson.Options)}\n")
            ];
        }
        var members = GroupCollaborators(group).Where(agent => CollaboratorStage(agent) is not null)
            .Select(agent => new { id = agent.Id, name = agent.Name, stage = CollaboratorStage(agent) });
        return [
            new("system", """你是群组主控席，负责澄清目标并提议分工。只返回一个 JSON 对象。若需要用户补充，输出 {"action":"clarify","text":"具体问题"}。信息足够时，输出 {"action":"plan","planner":"计划席 ID","reviewer":"审核席 ID","text":"分工和可检查的验收要点"}。待用户明确批准计划后再选择执行席。ID 必须从输入的对应角色选取。如需工具先按权限核对工作区，再返回最终 JSON。不要代替执行席执行任务。"""),
            new("user", $"用户目标：\n{run.Goal}\n\n候选成员：{JsonSerializer.Serialize(members, WireJson.Options)}\n主控可用请求：{run.CoordinatorRequestLimit - run.CoordinatorRequestCount}")
        ];
    }

    private ValidatedAdvice ValidateCoordinatorAdvice(CollaborationRun run, WorkTask task, string output)
    {
        Require(output.Length <= 6000, "主控建议过长，未接受。", "InvalidCoordinatorAdvice");
        var raw = output.Trim();
        if (raw.StartsWith("```", StringComparison.Ordinal) && raw.EndsWith("```", StringComparison.Ordinal) && raw.IndexOf('\n') is var newline && newline >= 0)
            raw = raw[(newline + 1)..^3].Trim();
        CoordinatorAdvice? advice;
        try { advice = JsonSerializer.Deserialize<CoordinatorAdvice>(raw, WireJson.Options); }
        catch (JsonException) { throw new DomainException("InvalidCoordinatorAdvice", "主控未返回可读取的结构化建议。"); }
        Require(advice?.Text is { Length: > 0 and <= 3000 } text && !string.IsNullOrWhiteSpace(text),
            "主控建议缺少可用的说明。", "InvalidCoordinatorAdvice");
        if (task.Coordination == CoordinatorStep.Delivery)
        {
            Require(advice!.Action == "deliver", "主控仅可汇总已审核交付。", "InvalidCoordinatorAdvice");
            return new(advice.Text!.Trim());
        }
        if (task.Coordination == CoordinatorStep.Dispatch)
        {
            Require(advice!.Action == "dispatch" && run.ApprovedPlan.Length > 0,
                "主控建议必须依据已批准的计划选择执行席。", "InvalidCoordinatorAdvice");
            var assignee = AvailableExecutors(FindGroup(run.GroupId)).FirstOrDefault(agent => agent.Id == advice.Executor);
            Require(assignee is not null, "主控选择的执行席不属于当前群、角色不匹配或连接已失效。", "InvalidCoordinatorSeat");
            var pendingExecution = run.Tasks.Single(t => t.Stage == DialogueStage.Execute && t.Dependencies.Contains(task.Id));
            return new($"派发给「{assignee!.Name}」。{advice.Text!.Trim()}", () => pendingExecution.AgentId = assignee.Id);
        }
        if (advice!.Action == "clarify")
        {
            return new(advice.Text!.Trim(), () =>
            {
                run.DecisionTaskId = task.Id;
                run.DecisionSinceUtc = _clock.UtcNow;
                run.Status = RunStatus.WaitingInput;
                run.StatusReason = "主控正在等待你的补充。";
                RecordHandoff(run, task, "主控席", "你", "请补充要求");
            });
        }
        Require(advice.Action == "plan", "主控建议的动作不适用于当前阶段。", "InvalidCoordinatorAdvice");
        var members = GroupCollaborators(FindGroup(run.GroupId)).ToDictionary(a => a.Id);
        string Assigned(string? id, DialogueStage stage)
        {
            Require(id is not null && members.TryGetValue(id, out var candidate) && CollaboratorStage(candidate) == stage,
                "主控选择的席位不属于当前群或角色不匹配。", "InvalidCoordinatorSeat");
            return id!;
        }
        var plan = new WorkTask { Title = "拟定协作计划", AgentId = Assigned(advice.Planner, DialogueStage.Plan), Stage = DialogueStage.Plan,
            Dependencies = [task.Id], Acceptance = advice.Text!.Trim() };
        var execute = new WorkTask { Title = "执行已批准的计划", Stage = DialogueStage.Execute, Dependencies = [plan.Id] };
        var review = new WorkTask { Title = "审核实际交付", AgentId = Assigned(advice.Reviewer, DialogueStage.Review),
            Stage = DialogueStage.Review, Dependencies = [execute.Id] };
        var deliver = new WorkTask { Title = "汇总审核与交付", AgentId = task.AgentId, Coordination = CoordinatorStep.Delivery, Dependencies = [review.Id] };
        RunRules.ValidateGraph([.. run.Tasks, plan, execute, review, deliver]);
        return new(advice.Text!.Trim(), () => run.Tasks.AddRange([plan, execute, review, deliver]));
    }

    private IEnumerable<AgentDefinition> AvailableExecutors(ChatGroup group) =>
        GroupCollaborators(group).Where(agent => CollaboratorStage(agent) == DialogueStage.Execute &&
            FindExecutionProvider(agent) is not null);

    private static bool HasCoordinatorRequest(CollaborationRun run, WorkTask task) =>
        run.CoordinatorRequestLimit - run.CoordinatorRequestCount > (task.Coordination == CoordinatorStep.Dispatch ? 1 : 0);

    private void PrepareCoordinatorDispatch(CollaborationRun run)
    {
        var intake = run.Tasks.FirstOrDefault(task => task.Coordination == CoordinatorStep.Intake);
        if (intake is null) return;
        Require(run.CoordinatorRequestLimit - run.CoordinatorRequestCount >= 2,
            "主控剩余请求需至少 2 次，以选择执行席并汇总交付。可结束本轮并调整群的主控上限。", "BudgetExceeded");
        Require(AvailableExecutors(FindGroup(run.GroupId)).Any(),
            "当前没有可用的执行席，请检查席位及模型连接。", "InvalidCoordinatorSeat");
        if (run.Tasks.Any(task => task.Coordination == CoordinatorStep.Dispatch)) return;
        var execute = run.Tasks.Single(task => task.Stage == DialogueStage.Execute);
        var dispatch = new WorkTask { Title = "选择执行席", AgentId = intake.AgentId, Coordination = CoordinatorStep.Dispatch,
            Dependencies = [.. execute.Dependencies] };
        var updatedExecution = execute with { Dependencies = [dispatch.Id] };
        RunRules.ValidateGraph([.. run.Tasks.Where(task => task.Id != execute.Id), dispatch, updatedExecution]);
        execute.Dependencies = updatedExecution.Dependencies;
        run.Tasks.Insert(run.Tasks.IndexOf(execute), dispatch);
    }

    private void RecordHandoff(CollaborationRun run, WorkTask task, string from, string to, string action)
    {
        string description = $"{from} → {to} · {action}";
        AddLog(run, task, "席位交接", description);
        _pendingMessages.Add(new() { GroupId = run.GroupId, RunId = run.Id, TaskId = task.Id,
            Kind = MessageKind.System, SenderName = "席位交接", Content = description, CreatedUtc = _clock.UtcNow });
    }

    private void RecordCoordinatorDispatch(CollaborationRun run, WorkTask task, AgentDefinition assignee)
    {
        if (run.Tasks.All(t => t.Coordination is null)) return;
        var predecessor = run.Tasks.FirstOrDefault(t => task.Dependencies.Contains(t.Id));
        string from = predecessor is null ? "你" : _state.Agents.FirstOrDefault(a => a.Id == predecessor.AgentId)?.Name ?? predecessor.Title;
        if (task.Stage == DialogueStage.Plan && task.Revision > 1) from = "你";
        if (task.Coordination == CoordinatorStep.Dispatch) from = "你";
        RecordHandoff(run, task, from, assignee.Name, task.Title);
    }
}
