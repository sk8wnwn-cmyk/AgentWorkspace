using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Domain.Scheduling;

namespace AgentWorkspace.Application;

public sealed partial class WorkspaceEngine
{
    private static WorkspaceDelivery VerifyDelivery(string workspace, string relative) =>
        HashDelivery(ResolveWorkspaceRead(workspace, relative), relative);

    private static WorkspaceDelivery HashDelivery(string fullPath, string relative)
    {
        using var input = File.OpenRead(fullPath);
        Require(input.Length <= 32 * 1024 * 1024, "单个交付文件的核验上限为 32 MiB。");
        return new(relative, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input)), input.Length);
    }

    private string ResolveDelivery(DeliveryPathRequest request)
    {
        var run = _state.Runs.FirstOrDefault(r => r.Id == request.RunId)
            ?? throw new DomainException("RunMissing", "任务不存在。");
        var group = FindGroup(run.GroupId);
        Require(!group.IsTrashed, "请先恢复群组再打开产物。", "GroupHidden");
        var task = run.Tasks.FirstOrDefault(t => t.Id == request.TaskId)
            ?? throw new DomainException("DeliveryMissing", "找不到此轮的交付文件。");
        var file = task.Deliveries.FirstOrDefault(d => d.RelativePath.Equals(request.RelativePath, StringComparison.OrdinalIgnoreCase))
            ?? throw new DomainException("DeliveryMissing", "找不到此轮的交付文件。");
        var workspace = task.DeliveryWorkspace ?? group.Workspace;
        Require(Directory.Exists(workspace), "交付文件的工作目录已移动或不可用。", "WorkspaceMissing");
        var path = ResolveWorkspaceRead(workspace, file.RelativePath);
        if (task.DeliveryWorkspace is not null) return path;

        // Older records only stored the relative path. Match the hash before revealing a file in the current directory.
        var current = HashDelivery(path, file.RelativePath);
        Require(current.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase),
            "旧交付的原始位置无法确认。请在工作目录中查找。", "DeliveryChanged");
        return path;
    }

    private void SaveDialogueGroup(GroupRequest request)
    {
        var seats = request.Seats!;
        Require(seats.Count is >= 1 and <= ChatGroup.MaxMembers, "请选择 1–16 个独立对话。");
        Require(request.Workspace.Length == 0 || (Path.IsPathFullyQualified(request.Workspace) && Directory.Exists(request.Workspace)), "请选择存在的工作目录。");
        Require(seats.Select(s => s.Id).Distinct().Count() == seats.Count, "每席需要独立对话 ID。");
        var desktopSeats = seats.Where(s => s.Engine == "dsh-desktop").ToArray();
        var boundDesktopSeats = desktopSeats.Where(s => s.DesktopSessionId.Length > 0).ToArray();
        Require(boundDesktopSeats.Select(s => s.DesktopSessionId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == boundDesktopSeats.Length, "请为每个 DSH 桌面席位选择不同会话。");
        foreach (var seat in desktopSeats)
        {
            Require(seat.DesktopModelProvider.Length <= 128 && (seat.DesktopModelProvider.Length == 0 || !string.IsNullOrWhiteSpace(seat.Model)),
                "请重新选择 DSH 模型渠道和模型。");
            Require(seat.Permission is "read-only" or "workspace-write" or "danger-full-access", "请选择 DSH 会话权限。");
            if (seat.DesktopSessionId.Length == 0)
            {
                seat.DesktopSessionManaged = true;
                continue;
            }
            Require(IsDshSessionId(seat.DesktopSessionId), "无效的 DSH 会话 ID。");
            Require(!_state.Agents.Any(a => a.Enabled && a.SeatGroupId != request.Id &&
                string.Equals(a.Seat?.DesktopSessionId, seat.DesktopSessionId, StringComparison.OrdinalIgnoreCase)
                && _state.Groups.Any(g => g.Id == a.SeatGroupId)), "该 DSH 会话已经绑定其他群，请使用独立会话。");
        }
        var group = request.Id is null ? new ChatGroup() : RequireVisibleGroup(request.Id);
        Require(seats.All(s => s.Id != group.CoordinatorId), "主控席通过单独的设置配置。");
        Require(seats.Count < ChatGroup.MaxMembers || group.CoordinatorId is null && request.Coordinator is null,
            "主控席计入群容量。请保留一个席位。");
        Require(request.Id is null || group.DialogueWorkflow || request.Source == DialogueSource.External,
            "普通群可以添加外部 Agent 工作流。");
        Require(!_state.Runs.Any(r => r.GroupId == group.Id && !RunRules.IsTerminal(r.Status)), "请先结束当前任务再编辑对话。");
        var source = group.Source ?? request.Source;
        Require(group.Source is null || request.Source is null || request.Source == group.Source, "已有工作流的来源不能更改。");
        Require(source is null || Enum.IsDefined(source.Value), "无效的 Agent 来源。");
        if (request.Id is null) { Require(_state.Groups.Count < 64, "群组数量已达上限。"); _state.Groups.Add(group); }
        foreach (var seat in seats)
        {
            Require(Guid.TryParseExact(seat.Id, "N", out _) && !string.IsNullOrWhiteSpace(seat.Name) && seat.Name.Length <= 40 &&
                SeatEngines.CanUseMode(seat.Engine, seat.NativeMode) && seat.Instructions.Length <= 4000 && seat.Model.Length <= 128 && seat.ModelSource.Length <= 128 &&
                seat.ReasoningEffort.Length <= 32 && (seat.ContextWindow is null or (>= 1024 and <= 4_000_000)) &&
                Enum.IsDefined(seat.Stage), "请检查对话名称、模型与分工。");
            var external = seat.IsExternal;
            seat.Permission = SeatEngines.PermissionFor(seat.Engine, seat.Permission);
            Require(source is null || external == (source == DialogueSource.External), "成员引擎与群工作流来源不一致。");
            var provider = _state.Providers.FirstOrDefault(p => p.Id == seat.Engine && p.Enabled);
            Require(seat.IsExternal || provider is not null, "此引擎暂不支持。");
            Require(!(external || SeatEngines.UsesReviewedTools(seat)) || Directory.Exists(request.Workspace), "请选择有效的共享工作目录。");
            var old = _state.Agents.SingleOrDefault(a => a.Id == seat.Id);
            Require(old is null || old.SeatGroupId == group.Id, "该对话属于另一个群。");
            var role = seat.Stage switch { DialogueStage.Plan => "规划", DialogueStage.Review => "审核", _ => "执行" };
            var agent = new AgentDefinition { Id = seat.Id, Name = seat.Name.Trim(), Role = role, Initial = role[..1],
                SeatGroupId = group.Id, Seat = seat, SystemPrompt = seat.Instructions, WorkspacePath = request.Workspace,
                ProviderId = provider?.Id ?? "demo", ModelId = seat.Model.Length > 0 ? seat.Model : provider?.DefaultModel ?? "",
                ReasoningEffort = seat.ReasoningEffort, ContextWindow = seat.ContextWindow,
                ConfigVersion = (old?.ConfigVersion ?? 0) + 1,
                AllowRead = request.Workspace.Length > 0 && provider is not null,
                SessionId = old?.Seat?.Engine == seat.Engine && old.WorkspacePath == request.Workspace &&
                    old.Seat.ModelSource == seat.ModelSource && (seat.Engine == "dsh" || old.Seat.Model == seat.Model) &&
                    old.Seat.Permission == seat.Permission && old.Seat.NativeMode == seat.NativeMode && old.Seat.DesktopModelProvider == seat.DesktopModelProvider &&
                    old.Seat.DesktopSessionId == seat.DesktopSessionId ? old.SessionId : seat.Engine == "dsh-desktop" ? seat.DesktopSessionId : "" };
            if (old is null) _state.Agents.Add(agent); else _state.Agents[_state.Agents.IndexOf(old)] = agent;
        }
        var ids = seats.Select(s => s.Id).ToList();
        if (group.CoordinatorId is { } existing) ids.Insert(0, existing);
        foreach (var old in _state.Agents.Where(a => a.SeatGroupId == group.Id && !ids.Contains(a.Id))) old.Enabled = false;
        group.Source = source; group.DialogueWorkflow = true; group.Workspace = request.Workspace; group.MemberIds = ids;
        group.Name = request.Name.Trim(); group.AutoCollaborate = request.AutoCollaborate;
        ApplyGroupAvatar(group, request.AvatarIndex, request.AvatarPixels);
        if (request.Coordinator is { } coordinator) ConfigureCoordinator(group, coordinator);
        Require(request.Id is not null || group.CoordinatorId is not null || !RequiresCoordinator(group),
            "创建协作群前，请选择主控席的模型连接。", "CoordinatorRequired");
    }

    private void UpdateMemberSeat(MemberSeatUpdateRequest request)
    {
        var group = RequireVisibleGroup(request.GroupId);
        var agent = _state.Agents.FirstOrDefault(a => a.Id == request.AgentId && a.Enabled &&
            (a.SeatGroupId == group.Id || group.MemberIds.Contains(a.Id)))
            ?? throw new DomainException("AgentMissing", "找不到要修改的群成员。");

        var activeRun = _state.Runs.LastOrDefault(r => r.GroupId == group.Id && !RunRules.IsTerminal(r.Status));
        bool runningNow = activeRun is not null && activeRun.Tasks.Any(t => t.AgentId == agent.Id && t.Status == WorkStatus.Running);
        Require(!runningNow, "该成员正在运行当前步骤，请等待本步完成后再修改参数。", "SeatBusy");

        var engine = request.Engine.Trim();
        var source = request.ModelSource.Trim();
        var model = request.Model.Trim();
        var effort = request.ReasoningEffort.Trim();
        var contextWindow = request.ContextWindow;
        var permission = request.Permission.Trim();
        if (permission.Length == 0 && agent.Seat?.Engine == engine) permission = agent.Seat.Permission;

        Require(engine.Length is > 0 and <= 64 && source.Length <= 128 && model.Length <= 128 && effort.Length <= 32,
            "请检查引擎、模型来源、模型 ID 与思考强度格式。");
        Require(contextWindow is null or (>= 1024 and <= 4_000_000), "上下文容量需在 1024 至 4000000 之间，或留空使用默认。");

        int index = _state.Agents.IndexOf(agent);
        if (agent.Id == group.CoordinatorId)
        {
            int limit = request.CoordinatorRequestLimit ?? group.CoordinatorRequestLimit;
            Require(limit is >= 3 and <= 24, "主控请求上限为 3–24 次。");
            _state.Agents[index] = WithCoordinatorEngine(group, agent,
                new CoordinatorConfig(engine, model, limit, source, effort, permission, request.NativeMode), contextWindow);
            group.CoordinatorRequestLimit = limit;
            if (activeRun is not null && limit >= activeRun.CoordinatorRequestCount)
                activeRun.CoordinatorRequestLimit = limit;
            AddLog(activeRun, null, "成员配置", $"已更新主控席参数（{engine} · {(model.Length > 0 ? model : "默认模型")}）。");
            return;
        }

        if (agent.Seat is { } oldSeat)
        {
            bool external = SeatEngines.IsExternal(engine);
            Require(group.Source is null || external == (group.Source == DialogueSource.External), "成员引擎与群工作流来源不一致。");
            var provider = _state.Providers.FirstOrDefault(p => p.Id == engine && p.Enabled);
            Require(external || provider is not null, "此引擎暂不支持或连接未启用。");
            var normalizedPerm = SeatEngines.PermissionFor(engine, permission);
            Require(!(external || normalizedPerm == SeatEngines.ReviewedTools) || Directory.Exists(group.Workspace), "请选择有效的共享工作目录。");

            Require(SeatEngines.CanUseMode(engine, request.NativeMode), "当前客户端不支持此权限模式。");
            var updatedSeat = oldSeat with
            {
                Engine = engine,
                ModelSource = source,
                Model = model,
                ReasoningEffort = effort,
                ContextWindow = contextWindow,
                Permission = normalizedPerm,
                NativeMode = request.NativeMode,
                DesktopSessionId = engine == "dsh-desktop" ? oldSeat.DesktopSessionId : "",
                DesktopSessionManaged = engine == "dsh-desktop" && oldSeat.DesktopSessionManaged,
                DesktopModelProvider = engine == "dsh-desktop" ? oldSeat.DesktopModelProvider : ""
            };
            bool keepSession = oldSeat.Engine == engine && oldSeat.ModelSource == source &&
                               oldSeat.Permission == normalizedPerm && oldSeat.NativeMode == request.NativeMode && (engine == "dsh" || oldSeat.Model == model);
            var updatedAgent = agent with
            {
                Seat = updatedSeat,
                WorkspacePath = group.Workspace,
                ProviderId = provider?.Id ?? "demo",
                ModelId = model.Length > 0 ? model : provider?.DefaultModel ?? "",
                ReasoningEffort = effort,
                ContextWindow = contextWindow,
                AllowRead = group.Workspace.Length > 0 && provider is not null,
                ConfigVersion = agent.ConfigVersion + 1,
                SessionId = keepSession ? agent.SessionId : engine == "dsh-desktop" ? updatedSeat.DesktopSessionId : ""
            };
            _state.Agents[index] = updatedAgent;
            AddLog(activeRun, null, "成员配置", $"已更新 {updatedAgent.Name} 参数（{engine} · {(model.Length > 0 ? model : "默认模型")}）。");
            return;
        }

        var appProvider = _state.Providers.FirstOrDefault(p => p.Id == engine && p.Enabled)
            ?? throw new DomainException("ProviderMissing", "请选择已启用的模型连接。");
        _state.Agents[index] = agent with
        {
            ProviderId = appProvider.Id,
            ModelId = model.Length > 0 ? model : appProvider.DefaultModel,
            ReasoningEffort = effort,
            ContextWindow = contextWindow,
            ConfigVersion = agent.ConfigVersion + 1
        };
        AddLog(activeRun, null, "成员配置", $"已更新 {agent.Name} 参数。");
    }

    private static bool IsDshSessionId(string id) =>
        id.StartsWith("session-", StringComparison.Ordinal) && Guid.TryParseExact(id[8..], "D", out _);

    private async Task BindDshSessionAsync(string runId, ExecutionRequest request, string id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var run = _state.Runs.First(r => r.Id == runId);
            if (!Current(run, request) || run.Tasks.First(t => t.Id == request.Task.Id).ExecutionId != request.ExecutionId)
                throw new OperationCanceledException(ct);
            var agent = _state.Agents.Single(a => a.Id == request.Agent.Id);
            var seat = agent.Seat!;
            Require(seat.Engine == "dsh-desktop" && IsDshSessionId(id), "无法记录 DSH 会话绑定。");
            Require(seat.DesktopSessionId.Length == 0 || seat.DesktopSessionId == id, "DSH 会话绑定已变更，已停止派发。");
            Require(!_state.Agents.Any(a => a.Id != agent.Id && a.Enabled &&
                string.Equals(a.Seat?.DesktopSessionId, id, StringComparison.OrdinalIgnoreCase) &&
                _state.Groups.Any(g => g.Id == a.SeatGroupId)), "DSH 返回的空白会话已属于另一席位。");
            seat.DesktopSessionId = id;
            seat.DesktopSessionManaged = true;
            agent.SessionId = id;
            run.Tasks.Single(t => t.Id == request.Task.Id).EngineSessionId = id;
            AddLog(run, request.Task, "会话", $"已为 {agent.Name} 绑定 DSH 对话，后续继续使用该对话。");
            Commit();
        }
        finally { _gate.Release(); }
    }

    private static string[] PlanOptions(CollaborationRun run) => run.Tasks
        .Where(t => t.Stage == DialogueStage.Plan && t.Status == WorkStatus.Succeeded)
        .SelectMany(t => SplitPlanOptions(t.Result)).ToArray();

    private static string[] SplitPlanOptions(string text) =>
        System.Text.RegularExpressions.Regex.Split(text, @"(?m)^\s*\[OPTION\]\s*$")
        .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();

    private PlanVersion[] PlanVersions(CollaborationRun run)
    {
        var tasks = run.Tasks.Where(t => t.Stage == DialogueStage.Plan).ToDictionary(t => t.Id);
        var revisions = new Dictionary<string, int>();
        var versions = new List<PlanVersion>();
        foreach (var result in _store.ReadPlanResults(run.GroupId, run.Id))
        {
            if (!tasks.TryGetValue(result.TaskId, out var task)) continue;
            bool current = task.ArtifactId == result.ArtifactId;
            int inferred = revisions.GetValueOrDefault(task.Id) + 1;
            int revision = result.Revision ?? (current ? Math.Max(inferred, task.Revision) : inferred);
            revisions[task.Id] = revision;
            versions.Add(new(result.Id, revision, result.SeatName, current));
        }
        versions.Reverse();
        return versions.ToArray();
    }

    private string[] ReadPlanOptions(CollaborationRun run, string? id)
    {
        if (id is null) return PlanOptions(run);
        var message = _store.ReadMessage(run.GroupId, id);
        Require(message is { Kind: MessageKind.Agent, ArtifactId: not null } && message.RunId == run.Id &&
            run.Tasks.Any(t => t.Stage == DialogueStage.Plan && t.Id == message.TaskId),
            "所选计划版本已不可用，请重新打开选择计划。", "PlanVersionMissing");
        return SplitPlanOptions(message!.Content);
    }

    private void CompleteDialogueStep(CollaborationRun run, WorkTask task, string text, bool revision)
    {
        if (task.Stage == DialogueStage.Plan && run.Tasks.All(t => t.Stage != DialogueStage.Plan || t.Status == WorkStatus.Succeeded))
            run.StatusReason = "请选择方案。";
        else if (task.Stage == DialogueStage.Review && (revision || text.TrimEnd().Split('\n')[^1].Trim() != "[APPROVED]"))
            run.StatusReason = run.Tasks.Any(t => t.Stage == DialogueStage.Plan)
                ? "审查待处理，可重新规划或保留并结束。"
                : "审查待处理，可保留并结束。";
        else return;
        run.DecisionSinceUtc = _clock.UtcNow; run.DecisionTaskId = task.Id; run.Status = RunStatus.WaitingInput;
    }

    private CollaborationRun FindDecision(string runId, string taskId, int generation)
    {
        var run = _state.Runs.FirstOrDefault(r => r.Id == runId)
            ?? throw new DomainException("RunMissing", "任务不存在。");
        RequireVisibleGroup(run.GroupId);
        Require(run.Status == RunStatus.WaitingInput && run.DecisionTaskId == taskId && run.Generation == generation, "此项决定已处理或已过期。");
        return run;
    }

    private void Decide(DecisionRequest request, List<string> startRuns)
    {
        var run = FindDecision(request.RunId, request.TaskId, request.Generation);
        var task = run.Tasks.Single(t => t.Id == request.TaskId);
        Require(request.Feedback.Length <= 4000, "反馈最多 4000 字。");
        string? audit = null;
        if (request.Action == "accept" && task.Stage == DialogueStage.Plan)
        {
            Require(string.IsNullOrWhiteSpace(request.Feedback), "请先更新方案，或清空修改意见。", "PlanFeedbackRequiresRevision");
            var options = ReadPlanOptions(run, request.PlanVersionId);
            Require(request.Option >= 0 && request.Option < options.Length, "请选择该版本的候选计划。");
            var revision = task.Revision;
            if (request.PlanVersionId is { } versionId)
            {
                var version = PlanVersions(run).SingleOrDefault(v => v.Id == versionId);
                Require(version is not null, "所选方案已不可用，请重新打开。");
                revision = version!.Revision;
            }
            audit = $"已提交第 {revision} 版 · 方案 {request.Option + 1}。";
            PrepareCoordinatorDispatch(run);
            run.ApprovedPlan = options[request.Option];
            run.StatusReason = "已提交方案。";
            run.RevisionNote = "";
            run.RevisionFeedbackStage = null;
        }
        else if (request.Action == "revise" && task.Stage is DialogueStage.Plan or DialogueStage.Review)
        {
            Require(run.Tasks.Any(t => t.Stage == DialogueStage.Plan), "本轮没有计划助手，无法退回修改计划。", "PlanSeatMissing");
            Require(task.Stage == DialogueStage.Review || !string.IsNullOrWhiteSpace(request.Feedback), "请填写希望修改的内容。");
            var previous = task.Stage == DialogueStage.Review
                ? $"上一版获批计划：\n{run.ApprovedPlan}\n审查意见：\n{task.Result}"
                : "上一版计划：\n" + task.Result;
            run.RevisionNote = previous + (string.IsNullOrWhiteSpace(request.Feedback) ? "" : "\n用户意见：" + request.Feedback);
            run.RevisionFeedbackStage = DialogueStage.Plan;
            run.ApprovedPlan = ""; run.InputRevision++;
            ResetWorkflowSteps(run.Tasks.Where(s => s.Coordination != CoordinatorStep.Intake));
            if (run.Tasks.Any(s => s.Coordination == CoordinatorStep.Dispatch))
                run.Tasks.Single(s => s.Stage == DialogueStage.Execute).AgentId = "";
            run.StatusReason = "已请求重新规划。";
        }
        else if (request.Action == "revise_execute" && task.Stage == DialogueStage.Review && run.Tasks.All(t => t.Coordination is null))
        {
            Require(!string.IsNullOrWhiteSpace(run.ApprovedPlan), "当前没有已批准的计划，请重新规划。");
            Require(run.Tasks.Any(t => t.Stage == DialogueStage.Execute), "本轮没有执行助手，无法直接修改交付。");
            run.RevisionNote = task.Result + (string.IsNullOrWhiteSpace(request.Feedback) ? "" : "\n" + request.Feedback);
            run.RevisionFeedbackStage = DialogueStage.Execute;
            run.InputRevision++;
            ResetWorkflowSteps(run.Tasks.Where(s => s.Stage is DialogueStage.Execute or DialogueStage.Review));
            run.StatusReason = "用户已同意小修，保留原计划直接重新执行。";
        }
        else if (request.Action == "review_file" && task.Stage == DialogueStage.Review)
        {
            AuthorizeReview(run, task, request);
        }
        else if (request.Action == "finish" && task.Stage == DialogueStage.Review)
        {
            AppendWorkflowTrace(run, task, "用户决定", "保留并结束", request.Feedback);
            ControlRun(new(run.Id, "stop"), startRuns);
            run.DecisionTaskId = null; run.StatusReason = "用户保留现有交付并结束，审查意见已记录。"; return;
        }
        else throw new DomainException("InvalidDecision", "当前阶段不支持此操作。");
        if (run.DecisionSinceUtc is { } since && _clock.UtcNow >= since) run.DecisionWait += _clock.UtcNow - since;
        run.DecisionSinceUtc = null; run.DecisionTaskId = null; run.Generation++; run.Status = RunStatus.Running;
        AddLog(run, task, "用户决定", audit ?? run.StatusReason);
        AppendWorkflowTrace(run, task, "用户决定", audit ?? run.StatusReason, request.Feedback);
        _pendingMessages.Add(new() { GroupId = run.GroupId, RunId = run.Id, Kind = MessageKind.User,
            ReplyToId = request.Action == "accept" ? request.PlanVersionId : null,
            Content = run.StatusReason + (request.Feedback.Length > 0 ? "\n" + request.Feedback : "") });
        startRuns.Add(run.Id);
    }

    private sealed record PendingTraceCopy(string RunId, int Revision);
    private sealed record PreparedTrace(string Markdown, int Revision, ArtifactRecord Artifact);

    private static void ResetWorkflowSteps(IEnumerable<WorkTask> steps)
    {
        foreach (var step in steps)
        {
            step.Deliveries.Clear();
            step.DeliveryWorkspace = null;
            step.ToolArtifactIds.Clear();
            step.Revision++;
            step.Status = WorkStatus.Pending;
            step.Result = "";
            step.Error = "";
            step.ArtifactId = null;
            step.ExecutionId = null;
            step.ExecutionRuntime = null;
            step.Dispatch = null;
        }
    }

    private static DialogueStage RevisionFeedbackRecipient(CollaborationRun run)
    {
        if (run.RevisionFeedbackStage is { } target) return target;
        // Older runs kept the previous plan revision only when execution was explicitly sent back for repair.
        return run.ApprovedPlan.Length > 0 && run.Tasks.Any(t => t.Stage == DialogueStage.Plan &&
            t.Status == WorkStatus.Succeeded && t.InputRevision < run.InputRevision)
            ? DialogueStage.Execute : DialogueStage.Plan;
    }

    private PreparedTrace PrepareWorkflowTrace(CollaborationRun run, WorkTask? task, string actor, string action, string detail, IEnumerable<string>? files = null)
    {
        var group = _state.Groups.FirstOrDefault(g => g.Id == run.GroupId);
        var baseMarkdown = run.TraceMarkdown.Length == 0
            ? $"# 全流程操作记录\n\n- 群组：{group?.Name ?? run.GroupId}\n- 目标：{run.Goal.Replace('\n', ' ')}\n- 开始时间：{_clock.UtcNow.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n\n---\n"
            : run.TraceMarkdown;
        var stage = task?.Stage switch { DialogueStage.Plan => "计划", DialogueStage.Execute => "执行", DialogueStage.Review => "审查", _ => "协作" };
        var rev = task?.Revision ?? run.InputRevision;
        var sb = new System.Text.StringBuilder(baseMarkdown);
        sb.AppendLine($"\n## [{_clock.UtcNow.ToLocalTime():HH:mm:ss}] 第 {rev} 轮 · {stage} · {actor}");
        sb.AppendLine($"- 动作：{action}");
        if (!string.IsNullOrWhiteSpace(detail))
        {
            var trimmed = detail.Trim();
            if (trimmed.Length > 1200) trimmed = trimmed[..1200] + "\n…（已截断）";
            sb.AppendLine($"- 内容摘要：\n\n```\n{trimmed}\n```");
        }
        var fileList = files?.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct().ToList() ?? [];
        if (fileList.Count > 0)
            sb.AppendLine($"- 关联文件：{string.Join("，", fileList)}");
        var nextMarkdown = sb.ToString();
        var nextRevision = (run.TraceRevision == 0 && run.TraceMarkdown.Length > 0 ? 1 : run.TraceRevision) + 1;

        var ownerTaskId = task?.Id ?? run.Tasks.FirstOrDefault()?.Id ?? run.Id;
        var artifact = _artifacts.Write(run.Id, ownerTaskId, "workflow-trace.md", nextMarkdown);
        return new(nextMarkdown, nextRevision, artifact);
    }

    private void ApplyPreparedWorkflowTrace(CollaborationRun run, PreparedTrace prepared)
    {
        run.TraceMarkdown = prepared.Markdown;
        run.TraceRevision = prepared.Revision;
        if (!string.IsNullOrEmpty(run.TraceArtifactId))
            _state.Artifacts.RemoveAll(a => a.Id == run.TraceArtifactId);
        _state.Artifacts.Add(prepared.Artifact);
        run.TraceArtifactId = prepared.Artifact.Id;
        var group = _state.Groups.FirstOrDefault(g => g.Id == run.GroupId);
        if (!string.IsNullOrWhiteSpace(group?.Workspace))
            _pendingTraceCopies.Add(new(run.Id, prepared.Revision));
        else
            run.TraceCopyError = null;
    }

    private void AppendWorkflowTrace(CollaborationRun run, WorkTask? task, string actor, string action, string detail, IEnumerable<string>? files = null)
        => ApplyPreparedWorkflowTrace(run, PrepareWorkflowTrace(run, task, actor, action, detail, files));

    private async Task FlushCommittedTraceCopiesAsync(CancellationToken ct = default)
    {
        while (_committedTraceCopies.TryDequeue(out var pending))
            await SyncTraceCopyCoreAsync(pending.RunId, pending.Revision, requireExactRevision: false, commandId: null, throwOnFailure: false, ct);
    }

    private async Task RewriteTraceCopyAsync(TraceCopyRequest request, string commandId, CancellationToken ct)
        => await SyncTraceCopyCoreAsync(request.RunId, request.ExpectedRevision, requireExactRevision: request.ExpectedRevision.HasValue, commandId: commandId, throwOnFailure: true, ct);

    private async Task SyncTraceCopyCoreAsync(string runId, int? targetRevision, bool requireExactRevision, string? commandId, bool throwOnFailure, CancellationToken ct)
    {
        await _traceCopyGate.WaitAsync(ct);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                string workspace;
                string markdown;
                int currentRevision;
                await _gate.WaitAsync(ct);
                try
                {
                    if (commandId is not null && _store.WasProcessed(commandId)) return;
                    var run = _state.Runs.FirstOrDefault(r => r.Id == runId);
                    if (run is null)
                    {
                        if (throwOnFailure) throw new DomainException("RunMissing", "任务不存在。");
                        return;
                    }
                    var group = throwOnFailure ? RequireVisibleGroup(run.GroupId) : _state.Groups.FirstOrDefault(g => g.Id == run.GroupId);
                    if (group is null || group.IsTrashed)
                    {
                        if (throwOnFailure) throw new DomainException("GroupHidden", "请先恢复群组再继续操作。");
                        return;
                    }
                    if (run.TraceMarkdown.Length == 0)
                    {
                        if (throwOnFailure) throw new DomainException("TraceMissing", "当前轮次尚无流程日志可同步。");
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(group.Workspace))
                    {
                        if (throwOnFailure) throw new DomainException("WorkspaceMissing", "当前群组未配置项目目录。");
                        return;
                    }
                    currentRevision = run.TraceRevision == 0 ? 1 : run.TraceRevision;
                    if (requireExactRevision && targetRevision.HasValue && targetRevision.Value != currentRevision)
                        throw new DomainException("TraceRevisionMismatch", "流程日志已更新，请按最新记录重写副本。");
                    if (!requireExactRevision && targetRevision.HasValue && targetRevision.Value < currentRevision)
                        return;
                    workspace = group.Workspace;
                    markdown = run.TraceMarkdown;
                    if (!string.IsNullOrEmpty(run.TraceArtifactId) &&
                        _state.Artifacts.FirstOrDefault(a => a.Id == run.TraceArtifactId) is { } managedArtifact)
                    {
                        var managedPath = _artifacts.Resolve(managedArtifact);
                        if (File.Exists(managedPath))
                            markdown = File.ReadAllText(managedPath, System.Text.Encoding.UTF8);
                    }
                }
                finally { _gate.Release(); }

                Exception? writeFailure = null;
                try
                {
                    WriteWorkspaceTraceFile(workspace, runId, markdown);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DomainException)
                {
                    writeFailure = ex;
                }

                bool retryNewer = false;
                await _gate.WaitAsync(ct);
                try
                {
                    var run = _state.Runs.FirstOrDefault(r => r.Id == runId);
                    if (run is null) return;
                    var latestRevision = run.TraceRevision == 0 ? 1 : run.TraceRevision;
                    if (latestRevision != currentRevision)
                    {
                        if (throwOnFailure && !requireExactRevision && attempt == 0)
                        {
                            retryNewer = true;
                        }
                        else return;
                    }
                    else if (writeFailure is null)
                    {
                        bool hadError = run.TraceCopyError is not null;
                        run.TraceCopyError = null;
                        if (commandId is not null || hadError)
                        {
                            AddLog(run, null, "流程日志副本", "已将最新流程日志副本同步到项目目录。");
                            Commit(commandId);
                        }
                        return;
                    }
                    else
                    {
                        var summary = $"项目目录中的流程日志副本写入失败（托管日志已保存，可稍后重写副本）：{PublicExecutionText.Clean(SafeError(writeFailure))}";
                        run.TraceCopyError = summary;
                        AddLog(run, null, "流程日志副本", summary, "Warning");
                        Commit();
                    }
                }
                finally { _gate.Release(); }

                if (retryNewer) continue;
                if (writeFailure is not null && throwOnFailure)
                    throw new DomainException("TraceCopyFailed", $"项目目录中的流程日志副本写入失败：{PublicExecutionText.Clean(SafeError(writeFailure))}");
                return;
            }
        }
        finally { _traceCopyGate.Release(); }
    }

    private static void WriteWorkspaceTraceFile(string workspace, string runId, string traceMarkdown)
    {
        if (!Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace))
            throw new IOException("项目目录不存在或无法访问。");
        var rootInfo = new DirectoryInfo(workspace);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("项目目录不能是链接目录。");
        var traceDir = Path.Combine(workspace, ".agent-workspace");
        if (File.Exists(traceDir))
            throw new IOException("项目目录中的 .agent-workspace 被同名文件占用。");
        Directory.CreateDirectory(traceDir);
        if ((new DirectoryInfo(traceDir).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException(".agent-workspace 目录不能是符号链接。");
        var traceFile = Path.Combine(traceDir, $"workflow-trace-{runId[..Math.Min(8, runId.Length)]}.md");
        if (File.Exists(traceFile) && (File.GetAttributes(traceFile) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("目标流程日志副本不能是符号链接。");
        var temp = $"{traceFile}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, traceMarkdown, System.Text.Encoding.UTF8);
            File.Move(temp, traceFile, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }
}
