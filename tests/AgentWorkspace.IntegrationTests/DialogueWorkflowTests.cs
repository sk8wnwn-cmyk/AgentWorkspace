using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Runtimes;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class DialogueWorkflowTests
{
    [Fact]
    public void AccountLimitsAndUsageReceiptsKeepNativeUnitsSeparate()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"rateLimitsByLimitId":{"codex":{"primary":{"windowDurationMins":300,"usedPercent":12.5},
             "secondary":{"usedPercent":101},"credits":{"balance":"4.20"}}},
             "usage":{"credits":3,"balance":{"amount":15.25,"currency":"CNY"}}}
            """);
        var account = CodexQuota.Parse(doc.RootElement);
        Assert.Equal(12.5m, Assert.Single(account.Windows).UsedPercent);
        Assert.Equal(4.2m, account.Balance);
        var receipt = CliMeter.Read(doc.RootElement)!;
        Assert.Equal(new ReportedCharge(15.25m, "CNY"), receipt.Balance);
        Assert.Equal(new ReportedCharge(3m, "credits"), Assert.Single(receipt.Charges!));
        using var missing = System.Text.Json.JsonDocument.Parse("""{"balance":0.123}""");
        Assert.Null(CliMeter.Read(missing.RootElement));
        Assert.Empty(CodexQuota.Parse(missing.RootElement).Windows);
    }

    [Fact]
    public async Task OrdinaryGroupCanAddExternalSeatsLaterWithoutLosingMessages()
    {
        await using var fixture = new EngineFixture();
        await fixture.Command("groups.save", new GroupRequest("稍后配置", []));
        var group = fixture.Store.Load().Groups.Last();
        await fixture.Command("messages.send", new SendMessageRequest(group.Id, "保留这条留言", InputMode.Discussion));
        var seats = new List<DialogueSeat>
        {
            new() { Name = "计划", Engine = "dsh", Stage = DialogueStage.Plan, Permission = "read-only" },
            new() { Name = "执行", Engine = "codex", Stage = DialogueStage.Execute, Permission = "workspace-write" }
        };
        await fixture.Command("groups.save", new GroupRequest(group.Name, [], Id: group.Id, Seats: seats,
            Workspace: fixture.DirectoryPath, Source: DialogueSource.External));
        var updated = fixture.Store.Load().Groups.Single(g => g.Id == group.Id);
        Assert.True(updated.DialogueWorkflow);
        Assert.Equal(seats.Select(s => s.Id), updated.MemberIds);
        Assert.Contains(fixture.Store.ReadMessages(group.Id), message => message.Content == "保留这条留言");
    }

    [Fact]
    public async Task MidRunMemberParameterUpdate_AllowsNonRunningSeatsAndBlocksRunningSeat()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PausingSeatRuntime(started, gate);
        await using var fx = new EngineFixture(runtime);
        var planSeat = new DialogueSeat { Name = "计划席", Engine = "dsh", ModelSource = "deepseek-account", Model = "deepseek-flash", Stage = DialogueStage.Plan, Permission = "read-only" };
        var execSeat = new DialogueSeat { Name = "执行席", Engine = "dsh", ModelSource = "deepseek-account", Model = "deepseek-flash", Stage = DialogueStage.Execute, Permission = "workspace-write" };
        var revSeat = new DialogueSeat { Name = "审查席", Engine = "dsh", ModelSource = "deepseek-account", Model = "deepseek-flash", Stage = DialogueStage.Review, Permission = "read-only" };

        await fx.Command("groups.save", new GroupRequest("动态改参验收", [], Seats: [planSeat, execSeat, revSeat],
            Workspace: fx.DirectoryPath, Source: DialogueSource.External));
        var group = fx.Store.Load().Groups.Last();

        await fx.Command("messages.send", new SendMessageRequest(group.Id, "编写演示 HTML", InputMode.NewTask));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Plan seat is actively Running -> must reject with SeatBusy
        var busyEx = await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.updateMember",
            new MemberSeatUpdateRequest(group.Id, planSeat.Id, "dsh", "deepseek-account", "deepseek-v4-pro", "max", null, "read-only")));
        Assert.Equal("SeatBusy", busyEx.Code);

        // Execute seat has NOT started yet -> must succeed mid-run!
        await fx.Command("groups.updateMember",
            new MemberSeatUpdateRequest(group.Id, execSeat.Id, "dsh", "deepseek-account", "deepseek-v4-pro", "max", null, "danger-full-access"));

        gate.TrySetResult();
        var waitingPlan = (await fx.WaitFor(s => s.State.Runs.Last().DecisionTaskId is not null)).State.Runs.Last();

        // Plan seat has now finished its turn -> modifying Plan seat mid-run now succeeds too!
        await fx.Command("groups.updateMember",
            new MemberSeatUpdateRequest(group.Id, planSeat.Id, "dsh", "deepseek-account", "deepseek-v4-pro", "high", null, "read-only"));

        await fx.Command("runs.decide", new DecisionRequest(waitingPlan.Id, waitingPlan.DecisionTaskId!, waitingPlan.Generation, "accept", 0));
        await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Completed);

        var execCall = runtime.Recorded.Single(r => r.Task.Stage == DialogueStage.Execute);
        Assert.Equal("deepseek-v4-pro", execCall.Agent.Seat!.Model);
        var stored = Assert.Single(fx.Store.ReadMessages(group.Id), m => m.Kind == MessageKind.Agent && m.TaskId == execCall.Task.Id);
        Assert.Equal("deepseek-flash", stored.ModelId);
        Assert.Equal(25, stored.Usage!.TotalTokens);
        Assert.Equal(.015m, Assert.Single(stored.Usage.Charges).Amount);
        Assert.Equal(new ReportedCharge(4m, "credits"), stored.Usage.Balance);
        Assert.Equal("max", execCall.Agent.Seat.ReasoningEffort);
        Assert.Equal("danger-full-access", execCall.Agent.Seat.Permission);
    }

    private sealed class PausingSeatRuntime(TaskCompletionSource started, TaskCompletionSource gate) : IAgentRuntime
    {
        public List<ExecutionRequest> Recorded { get; } = [];
        public RuntimeCapabilities Capabilities { get; } = new(true, true, false, "中段暂停测试运行时");

        public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Recorded.Add(request);
            await services.ReserveModelCall(ct);
            if (request.Task.Stage == DialogueStage.Plan)
            {
                started.TrySetResult();
                await gate.Task.WaitAsync(ct);
                yield return new("text", "步骤一\n[OPTION]\n步骤二");
            }
            else if (request.Task.Stage == DialogueStage.Execute)
            {
                yield return new("usage", InputTokens: 10, OutputTokens: 4, ModelId: "deepseek-flash", Charges: [new(.01m, "USD")], Balance: new(5m, "credits"));
                yield return new("usage", InputTokens: 9, OutputTokens: 2, Charges: [new(.005m, "USD")], Balance: new(4m, "credits"));
                yield return new("text", "已完成执行");
            }
            else
            {
                yield return new("text", "检查通过\n[APPROVED]");
            }
            yield return new("done");
        }
    }

    [Fact]
    public async Task RepeatEngineSeatsWaitForExplicitPlanAndRework()
    {
        await using var fx = new EngineFixture();
        var seats = new List<DialogueSeat> { new() { Name = "审查", Stage = DialogueStage.Review },
            new() { Name = "执行" }, new() { Name = "计划", Stage = DialogueStage.Plan } };
        await fx.Command("groups.save", new GroupRequest("独立群", [], Seats: seats));
        var state = fx.Store.Load(); var group = state.Groups.Last();
        Assert.Equal(3, state.Agents.Count(a => a.SeatGroupId == group.Id));
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "创建英语学习网页", InputMode.NewTask));
        async Task<CollaborationRun> WaitGate(DialogueStage stage) => (await fx.WaitFor(s => s.State.Runs.Last() is { DecisionTaskId: not null } r &&
            r.Tasks.Any(t => t.Id == r.DecisionTaskId && t.Stage == stage))).State.Runs.Last();
        DecisionRequest Decide(CollaborationRun r, string action, int option = 0, string note = "") => new(r.Id, r.DecisionTaskId!, r.Generation, action, option, note);
        var plan = await WaitGate(DialogueStage.Plan);
        Assert.Equal(1, plan.ExecutionCount);
        Assert.Equal(seats[2].Id, plan.Tasks[0].AgentId);
        Assert.Equal(2, ((string[])await fx.Command("runs.choices", new PathRequest(plan.Id))).Length);
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("runs.control", new RunRequest(plan.Id, "resume")));
        await fx.Command("runs.decide", Decide(plan, "revise", note: "加上打卡"));
        var updated = await WaitGate(DialogueStage.Plan);
        Assert.Equal(2, updated.ExecutionCount);
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("runs.decide", Decide(plan, "accept")));
        await fx.Command("runs.decide", Decide(updated, "accept", 1));
        // Offline demo passes on revision 2; there must be no further plan dispatch.
        var end = (await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Completed)).State.Runs.Last();
        Assert.Equal(4, end.ExecutionCount);
        Assert.Contains("方案 B", fx.Store.Load().Runs.Last().ApprovedPlan);
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "第二项", InputMode.NewTask));
        plan = await WaitGate(DialogueStage.Plan);
        await fx.Command("runs.decide", Decide(plan, "accept"));
        var review = await WaitGate(DialogueStage.Review);
        Assert.Equal(3, review.ExecutionCount);
        await fx.Command("runs.decide", Decide(review, "revise", note: "采纳意见"));
        var second = await WaitGate(DialogueStage.Plan);
        Assert.Equal(4, second.ExecutionCount);
        await fx.Command("runs.decide", Decide(second, "accept"));
        await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Completed);
    }

    [Fact]
    public async Task RejectUnsupportedEngineAndCrossGroupSeatReuse()
    {
        await using var fx = new EngineFixture();
        var seat = new DialogueSeat { Name = "第一席" };
        await fx.Command("groups.save", new GroupRequest("群一", [], Seats: [seat]));
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.save", new GroupRequest("群二", [], Seats: [seat])));
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.save", new GroupRequest("群三", [], Seats: [new() { Name = "审查", Engine = "antigravity" }])));
        Assert.Equal(2, fx.Store.Load().Groups.Count);
    }

    [Fact]
    public async Task DesktopSeatRequiresUniqueBoundSessionAndExplicitPermission()
    {
        await using var fx = new EngineFixture();
        var seat = new DialogueSeat { Engine = "dsh-desktop", Name = "审查", Stage = DialogueStage.Review, Permission = "read-only" };
        GroupRequest Group(params DialogueSeat[] seats) => new("桌面协作", [], Seats: seats.ToList(), Source: DialogueSource.External, Workspace: fx.DirectoryPath);
        seat.DesktopSessionId = "session-" + Guid.NewGuid();
        var second = seat with { Id = Guid.NewGuid().ToString("N"), Name = "其他席位" };
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.save", Group(seat, second)));
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.save", Group(seat with { Permission = "official" })));
        await fx.Command("groups.save", Group(seat, second with { DesktopSessionId = "session-" + Guid.NewGuid() }));
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.save", Group(second)));
        var stored = fx.Store.Load().Agents.Single(a => a.Id == seat.Id);
        Assert.False(stored.IsApplicationAgent);
        Assert.Equal(seat.DesktopSessionId, stored.Seat!.DesktopSessionId);
    }

    [Fact]
    public async Task AllDshDesktopSeatsUseTheirOwnBindingAndReturnMessagesToTheGroup()
    {
        const string plan = "交付离线单词卡，包含 20 个单词";
        const string delivery = "已生成网页\n[FILE] index.html";
        var runtime = new DshWorkflowFixture(plan, delivery);
        await using var fx = new EngineFixture(runtime);
        var seats = Enum.GetValues<DialogueStage>().Select(stage => new DialogueSeat
        {
            Engine = "dsh-desktop",
            Name = stage.ToString(),
            Stage = stage,
            Permission = stage == DialogueStage.Execute ? "workspace-write" : "read-only",
            DesktopModelProvider = stage == DialogueStage.Execute ? "自定义渠道" : "DeepSeek 账号",
            Model = "共享模型名称"
        }).ToArray();

        await fx.Command("groups.save", new GroupRequest("三个 DSH 席位", [], Seats: seats.ToList(),
            Source: DialogueSource.External, Workspace: fx.DirectoryPath));
        var group = fx.Store.Load().Groups.Last();
        Assert.All(fx.Store.Load().Agents.Where(a => a.SeatGroupId == group.Id), a =>
        {
            Assert.True(a.Seat!.DesktopSessionManaged);
            Assert.Empty(a.Seat.DesktopSessionId);
        });

        for (var round = 1; round <= 2; round++)
        {
            await fx.Command("messages.send", new SendMessageRequest(group.Id, $"英语练习网页任务 {round}", InputMode.NewTask));
            var pending = (await fx.WaitFor(s => s.State.Runs.Last().DecisionTaskId is not null)).State.Runs.Last();
            Assert.Equal((round - 1) * 3 + 1, runtime.Calls.Count);
            Assert.Equal(1, pending.ModelRequestCount);
            await fx.Command("runs.decide", new DecisionRequest(pending.Id, pending.DecisionTaskId!, pending.Generation, "accept", 1));
            if (round == 2)
            {
                var review = (await fx.WaitFor(s => s.State.Runs.Last() is { DecisionTaskId: not null, ModelRequestCount: 3 })).State.Runs.Last();
                await fx.Command("runs.decide", new DecisionRequest(review.Id, review.DecisionTaskId!, review.Generation, "revise_execute", Feedback: "修正拼写"));
            }
            var complete = (await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Completed)).State.Runs.Last();
            Assert.Equal(round == 1 ? 3 : 5, complete.ModelRequestCount);
        }

        Assert.Equal(3, runtime.NewSessions.Count);
        var first = runtime.Calls.Take(3).ToArray();
        var second = runtime.Calls.Skip(3).ToArray();
        Assert.Equal(first.Select(c => c.SessionId), second.Take(3).Select(c => c.SessionId));
        Assert.Equal(first.Skip(1).Select(c => c.SessionId), second.Skip(3).Select(c => c.SessionId));
        Assert.Equal(seats.Select(s => s.DesktopModelProvider), first.Select(c => c.Request.Agent.Seat!.DesktopModelProvider));
        Assert.Contains(plan, first[1].Request.Context.Last().Content);
        Assert.DoesNotContain("做选择题", first[1].Request.Context.Last().Content);
        Assert.Contains("已核实交付：index.html", first[2].Request.Context.Last().Content);
        var messages = fx.Store.ReadMessages(group.Id, null, 30).Where(m => m.Kind == MessageKind.Agent).ToArray();
        Assert.Equal(seats.Concat(seats).Concat(seats.Skip(1)).Select(s => s.Id), messages.Select(m => m.SenderId));
        Assert.Equal(delivery, messages[1].Content);

        var run = fx.Store.Load().Runs.Last();
        var execute = run.Tasks.Single(t => t.Stage == DialogueStage.Execute);
        var deliveredFile = new DeliveryPathRequest(run.Id, execute.Id, "index.html");
        var originalPath = Path.Combine(fx.DirectoryPath, "index.html");
        Assert.Equal(originalPath, await fx.Command("deliveries.resolve", deliveredFile));
        var alternate = Directory.CreateDirectory(Path.Combine(fx.DirectoryPath, "current"));
        await File.WriteAllTextAsync(Path.Combine(alternate.FullName, "index.html"), "another file");
        await fx.Command("groups.save", new GroupRequest(group.Name, [], Id: group.Id, Seats: seats.ToList(),
            Source: DialogueSource.External, Workspace: alternate.FullName));
        Assert.Equal(originalPath, await fx.Command("deliveries.resolve", deliveredFile));
        var unlisted = await Assert.ThrowsAsync<DomainException>(() =>
            fx.Command("deliveries.resolve", deliveredFile with { RelativePath = @"current\index.html" }));
        Assert.Equal("DeliveryMissing", unlisted.Code);
        File.Delete(originalPath);
        var missing = await Assert.ThrowsAsync<DomainException>(() => fx.Command("deliveries.resolve", deliveredFile));
        Assert.Equal("FileMissing", missing.Code);
    }

    private sealed class DshWorkflowFixture(string plan, string delivery) : IAgentRuntime
    {
        public List<(ExecutionRequest Request, string SessionId)> Calls { get; } = [];
        public List<string> NewSessions { get; } = [];
        public RuntimeCapabilities Capabilities { get; } = new(false, true, false, "隔离 DSH 桌面适配器");

        public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var id = request.Agent.Seat!.DesktopSessionId;
            if (id.Length == 0)
            {
                id = "session-" + Guid.NewGuid();
                await services.BindDesktopSession!(id, ct);
                NewSessions.Add(id);
            }
            Calls.Add((request, id));
            await services.ReserveModelCall(ct);
            if (request.Task.Stage == DialogueStage.Execute)
                await File.WriteAllTextAsync(Path.Combine(request.Agent.WorkspacePath, "index.html"), "<h1>Study plan</h1>", ct);
            yield return new("text", request.Task.Stage switch
            {
                DialogueStage.Plan => $"做选择题\n[OPTION]\n{plan}",
                DialogueStage.Execute => delivery,
                DialogueStage.Review when request.Goal.EndsWith("2", StringComparison.Ordinal) && request.InputRevision == 1 => "请修正拼写\n[REVISE]",
                _ => "已核对网页\n[APPROVED]"
            });
            yield return new("done");
        }
    }

    [Fact]
    public async Task DesktopToolApprovalAppearsInGroupAndClearsBeforeReview()
    {
        var runtime = new ApprovalRuntime();
        await using var fx = new EngineFixture(runtime);
        var seats = new List<DialogueSeat> {
            new() { Name = "执行", Engine = "dsh-desktop", Permission = "workspace-write" },
            new() { Name = "审查", Engine = "dsh-desktop", Permission = "read-only", Stage = DialogueStage.Review }
        };
        await fx.Command("groups.save", new GroupRequest("审批联调", [], Seats: seats, Workspace: fx.DirectoryPath,
            Source: DialogueSource.External));
        var group = fx.Store.Load().Groups.Last();
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "生成离线练习", InputMode.NewTask));
        async Task<WorkspaceSnapshot> GroupSnapshot() => (WorkspaceSnapshot)await fx.Command("workspace.snapshot", new QueryRequest(group.Id));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        WorkspaceSnapshot snapshot;
        do { snapshot = await GroupSnapshot(); if (snapshot.DesktopApproval is null) await Task.Delay(25, limit.Token); }
        while (snapshot.DesktopApproval is null);
        Assert.Equal("写入预览", snapshot.DesktopApproval.Approval.Reason);
        Assert.Equal("执行", snapshot.DesktopApproval.AgentName);
        Assert.NotNull(snapshot.State.Runs.Last().DesktopApprovalSinceUtc);
        Assert.Equal(WorkStatus.Pending, snapshot.State.Runs.Last().Tasks[1].Status);
        Assert.Null((await fx.Snapshot()).DesktopApproval);
        runtime.Approved.SetResult();
        var done = (await fx.WaitFor(state => state.State.Runs.Last().Status == RunStatus.Completed)).State.Runs.Last();
        Assert.Null((await GroupSnapshot()).DesktopApproval);
        Assert.True(done.DecisionWait > TimeSpan.Zero);
        Assert.Equal(2, done.ModelRequestCount);
        Assert.Equal(2, fx.Store.ReadMessages(group.Id).Count(m => m.Kind == MessageKind.Agent));
    }

    private sealed class ApprovalRuntime : IAgentRuntime
    {
        internal TaskCompletionSource Approved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public RuntimeCapabilities Capabilities { get; } = new(false, true, false, "DSH 审批模拟");
        public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await services.ReserveModelCall(ct);
            if (request.Task.Stage == DialogueStage.Execute)
            {
                await services.DesktopApprovalChanged!(new("request-1", "write", "写入预览", "{ path: preview.html }", true), ct);
                await Approved.Task.WaitAsync(ct);
                await services.DesktopApprovalChanged!(null, ct);
                await File.WriteAllTextAsync(Path.Combine(request.Agent.WorkspacePath, "preview.html"), "<h1>Preview</h1>", ct);
                yield return new("text", "已生成预览。\n[FILE] preview.html");
            }
            else
            {
                Assert.Contains("已核实交付：preview.html", request.Context.Last().Content);
                yield return new("text", "封存通过。\n[APPROVED]");
            }
            yield return new("done");
        }
    }

    [Theory]
    [InlineData("codex", false)]
    [InlineData("claude-haha", false)]
    [InlineData("claude-haha", true)]
    public async Task ReviewGrantChecksDeliveryAndReviewerAndOnlyRepeatsReview(string engine, bool requestRead)
    {
        var runtime = new SeatRuntime { AskForSource = true, RequestRead = requestRead };
        await using var fx = new EngineFixture(runtime);
        var first = new DialogueSeat { Name = "开发", Engine = "codex", Permission = "workspace-write" };
        var second = new DialogueSeat { Name = "审查", Engine = engine, Stage = DialogueStage.Review, Permission = "read-only" };
        await fx.Command("groups.save", new GroupRequest("复审", [], Seats: [first, second], Workspace: fx.DirectoryPath));
        var group = fx.Store.Load().Groups.Last();
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "生成页面", InputMode.NewTask));
        var waiting = (await fx.WaitFor(s => s.State.Runs.Last().DecisionTaskId != null)).State.Runs.Last();
        var task = waiting.Tasks.Single(t => t.Id == waiting.DecisionTaskId);
        var reviewer = fx.Store.Load().Agents.Single(a => a.Id == task.AgentId);
        var decision = new DecisionRequest(waiting.Id, task.Id, waiting.Generation, "review_file",
            ReviewFile: "index.html", ReviewerId: reviewer.Id, ReviewerConfig: reviewer.ConfigVersion);
        Assert.DoesNotContain("Study plan", Assert.Single(runtime.Reviews));
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("runs.decide", decision with { ReviewerConfig = 999 }));
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("runs.decide", decision with { ReviewFile = "../other" }));
        var path = Path.Combine(fx.DirectoryPath, "index.html");
        File.WriteAllText(path, "changed");
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("runs.decide", decision));
        File.WriteAllText(path, "<h1>Study plan</h1>");
        await fx.Command("runs.decide", decision);
        await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Completed);
        Assert.Equal(1, runtime.Executions);
        Assert.Equal(2, runtime.Reviews.Count);
        Assert.All(runtime.Reviews, text =>
        {
            Assert.DoesNotContain("Study plan", text);
            Assert.Contains("已核实交付：index.html", text);
            Assert.DoesNotContain(fx.DirectoryPath, text);
        });
        Assert.Contains("复审路径：index.html", runtime.Reviews.Last());
        Assert.Equal(requestRead ? 1 : 0, fx.Store.Load().Runs.Last().ToolCallCount);
        Assert.Equal(requestRead, runtime.SawReadResult);
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("runs.decide", decision));
    }

    private sealed class SeatRuntime : IAgentRuntime
    {
        public bool AskForSource { get; init; }
        public bool RequestRead { get; init; }
        public bool SawReadResult { get; private set; }
        public int Executions { get; private set; }
        public List<string> Reviews { get; } = [];
        public RuntimeCapabilities Capabilities { get; } = new(true, true, true, "隔离适配器");
        public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            if (request is { ReviewPath: not null, Agent.Seat.Engine: "claude-haha" })
            {
                Reviews.Add(request.Context.Last().Content);
                var cli = new TextCliRuntime((input, _, _) =>
                {
                    if (input.Contains("Study plan")) SawReadResult = true;
                    if (input.Contains("AW_READ_"))
                    {
                        Assert.False(SawReadResult);
                        if (RequestRead) return Task.FromResult(System.Text.RegularExpressions.Regex.Match(input, "AW_READ_[a-f0-9]{32}").Value);
                    }
                    return Task.FromResult("核对完成\n[APPROVED]");
                });
                await foreach (var e in cli.ExecuteAsync(request, services with { MarkExternalDispatch = null }, ct)) yield return e;
                yield break;
            }
            await services.ReserveModelCall(ct);
            yield return new("session", request.Agent.SessionId.Length == 0 ? Guid.NewGuid().ToString("N") : request.Agent.SessionId);
            if (request.Task.Stage == DialogueStage.Execute)
            {
                Executions++;
                await File.WriteAllTextAsync(Path.Combine(request.Agent.WorkspacePath, "index.html"), "<h1>Study plan</h1>", ct);
                yield return new("text", "已生成网页\n[FILE] index.html");
            }
            else
            {
                Reviews.Add(request.Context.Last().Content);
                yield return new("text", AskForSource && Reviews.Count == 1 ? "需要文件正文\n[REVISE]" : "已核对网页\n[APPROVED]");
            }
            yield return new("done");
        }
    }
    [Fact]
    public async Task SharedEngineHasIndependentPersistentSessionsAndVerifiedFile()
    {
        await using var fx = new EngineFixture(new SeatRuntime());
        var first = new DialogueSeat { Name = "开发", Engine = "codex", Permission = "workspace-write" };
        var second = new DialogueSeat { Name = "测试", Engine = "codex", Stage = DialogueStage.Review, Permission = "read-only" };
        await fx.Command("groups.save", new GroupRequest("英语网页", [], Seats: [first, second], Workspace: fx.DirectoryPath));
        var group = fx.Store.Load().Groups.Last();
        string[]? previous = null;
        for (int round = 1; round <= 2; round++)
        {
            await fx.Command("messages.send", new SendMessageRequest(group.Id, "交付英语学习页面", InputMode.NewTask));
            await fx.WaitFor(s => s.State.Runs.Count == round && s.State.Runs.Last().Status == RunStatus.Completed);
            var persisted = fx.Store.Load();
            var sessions = persisted.Agents.Where(a => a.SeatGroupId == group.Id).OrderBy(a => a.Id).Select(a => a.SessionId).ToArray();
            Assert.Equal(2, sessions.Distinct().Count()); Assert.All(sessions, id => Assert.False(string.IsNullOrEmpty(id)));
            if (previous is not null) Assert.Equal(previous, sessions); previous = sessions;
            var file = Assert.Single(persisted.Runs.Last().Tasks[0].Deliveries);
            Assert.Equal("index.html", file.RelativePath);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(fx.DirectoryPath, "index.html")))), file.Sha256);
        }
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("dsh")]
    public void OfficialTurnEventsRequireSessionAndCompletion(string engine)
    {
        var parser = new CliTurnResult();
        string? identity = parser.Read(engine == "codex" ? """{"type":"thread.started","thread_id":"one"}""" : """{"type":"session","sessionId":"one"}""", engine);
        Assert.Equal("one", identity);
        if (engine == "codex") parser.Read("""{"type":"item.completed","item":{"type":"agent_message","text":"交付"}}""", engine);
        Assert.False(parser.Completed);
        parser.Read(engine == "codex" ? """{"type":"turn.completed"}""" : """{"type":"final","text":"交付"}""", engine);
        Assert.True(parser.Completed && parser.HasSession); Assert.Equal("交付", parser.Text);
    }

    [Fact]
    public async Task DshSupportsModelPermissionAndExtractsStructuredError()
    {
        var parser = new CliTurnResult();
        parser.Read("""{"type":"session","sessionId":"s1"}""", "dsh");
        parser.Read("""{"type":"final","sessionId":"s1","reason":{"kind":"error","error":{"code":"MISSING_CREDENTIAL","message":"no API key for provider route deepseek-official"}},"text":""}""", "dsh");
        Assert.False(parser.Completed);
        Assert.Equal("MISSING_CREDENTIAL", parser.ErrorCode);
        var formatted = DialogueCliRuntime.FormatCliError("dsh", parser, "", 1);
        Assert.Contains("DSH 缺少凭据", formatted);
        Assert.Contains("deepseek-official", formatted);

        await using var fx = new EngineFixture();
        var seats = new List<DialogueSeat>
        {
            new() { Name = "DSH计划", Engine = "dsh", Stage = DialogueStage.Plan, Model = "aa/deepseek-v4.1-flash-cn", Permission = "read-only" },
            new() { Name = "DSH执行", Engine = "dsh", Stage = DialogueStage.Execute, Model = "aa/deepseek-v4.1-flash-ai", Permission = "workspace-write" },
            new() { Name = "DSH审查", Engine = "dsh", Stage = DialogueStage.Review, Permission = "danger-full-access" }
        };
        await fx.Command("groups.save", new GroupRequest("全DSH群", [], Seats: seats, Workspace: fx.DirectoryPath, Source: DialogueSource.External));
        var saved = fx.Store.Load().Agents.Where(a => a.Seat?.Engine == "dsh").ToList();
        Assert.Equal(3, saved.Count);
        Assert.Contains(saved, a => a.Seat!.Model == "aa/deepseek-v4.1-flash-cn" && a.Seat.Permission == "read-only");
        Assert.Contains(saved, a => a.Seat!.Model == "aa/deepseek-v4.1-flash-ai" && a.Seat.Permission == "workspace-write");
    }
}
