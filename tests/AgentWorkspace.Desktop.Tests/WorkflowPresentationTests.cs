using AgentWorkspace.Contracts;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Domain;
using Xunit;

namespace AgentWorkspace.Desktop.Tests;

public sealed class WorkflowPresentationTests
{
    [Fact]
    public void DeliveryListShowsVerifiedWorkspaceFilesInPlaceOfTheReplyRecord()
    {
        var step = new WorkTask { Stage = DialogueStage.Execute, Status = WorkStatus.Succeeded,
            ArtifactId = "reply", Deliveries = [new("minutes.py", "hash", 100), new("README.md", "hash", 80)] };
        var run = new CollaborationRun { Tasks = [step] };
        var state = new WorkspaceState { Artifacts = [new() { Id = "reply", RunId = run.Id, Name = "执行助手-1.md" }] };

        var files = RunDeliveryFile.From(run, state);
        Assert.Equal(["minutes.py", "README.md"], files.Select(file => file.Name));
        Assert.Equal(new DeliveryPathRequest(run.Id, step.Id, "minutes.py"), files[0].WorkspaceFile);

        step.Deliveries.Clear();
        Assert.Equal("reply", Assert.Single(RunDeliveryFile.From(run, state)).ArtifactId);
    }

    [Fact]
    public void ApprovalShowsDecodedPurposeAndScopeWhileRetainingExactRequest()
    {
        const string details = """{"command":"python \u0022C:\\Test\\verify.py\u0022","justification":"\u7F51\u9875\u9A8C\u6536","sandbox_permissions":"danger-full-access"}""";
        var prompt = new DesktopApprovalPrompt("turn", "执行席", new("request", "DSH 工具", "", details, true));
        var view = new DesktopApprovalPresentation(prompt);
        Assert.Equal("网页验收", view.Purpose);
        Assert.Equal("python \"C:\\Test\\verify.py\"", view.Command);
        Assert.StartsWith("完全访问", view.Permission);
        Assert.Contains("执行席 · 运行命令", view.Summary);
        Assert.Same(prompt, view.Request);
        Assert.Equal(details, view.Details);
        Assert.False(view.IsExpanded);
        var incomplete = new DesktopApprovalPresentation(prompt with { Approval = prompt.Approval with { Details = "不完整的参数", CanApprove = false } });
        Assert.Equal("不完整的参数", incomplete.Details);
        Assert.False(incomplete.Request.Approval.CanApprove);
    }

    [Fact]
    public void SourceChoiceDoesNotMixAccountsOrInventEffort()
    {
        AgentWorkspace.Contracts.AgentModelEntry[] entries =
        [
            new("current", "DeepSeek", false, "deepseek-v4-flash", "Flash", [new("high", "High")]),
            new("other", "Alternate", false, "Other.Model", "Other")
        ];
        var sources = SeatParameterCatalog.ResolveSources(entries, activeId: "current");
        Assert.True(sources[0].Enabled);
        Assert.False(sources[1].Enabled);
        Assert.NotEmpty(sources[1].Hint!);
        Assert.Equal("Other.Model", Assert.Single(SeatParameterCatalog.ResolveModels(entries, "other")).Label);
        Assert.Empty(SeatParameterCatalog.ResolveModels(entries, "missing"));
        Assert.Single(SeatParameterCatalog.ResolveEfforts(entries, "other", "Other.Model", "low"));
        Assert.Equal("high", SeatParameterCatalog.ResolveEfforts(entries, "current", "deepseek-v4-flash")[1].Label);
    }

    [Theory]
    [InlineData(DialogueStage.Plan, "计划中", "计划")]
    [InlineData(DialogueStage.Execute, "执行中", "执行")]
    [InlineData(DialogueStage.Review, "审查中", "审查")]
    public void CurrentTaskSetsMonitorAndRoleEvenWhenSeatsUseTheSameLogo(DialogueStage stage, string status, string role)
    {
        var seat = new AgentDefinition { Seat = new DialogueSeat { Engine = "dsh-desktop", Stage = stage } };
        var task = new WorkTask { AgentId = seat.Id, Stage = stage, Status = WorkStatus.Running };
        var run = new CollaborationRun { Tasks = [task], Status = RunStatus.Running };
        Assert.Equal(new WorkflowMonitor(WorkflowSignal.Running, status), WorkflowMonitor.From(run, true, null));
        var identity = AgentIdentity.From(seat, "助", "#E1EDFF");
        Assert.Equal(AgentBrand.DeepSeekHarness, identity.Brand);
        Assert.Equal(role, identity.Role);
        Assert.Equal(AgentBrand.Codex, AgentIdentity.From(seat with { Seat = seat.Seat with { Engine = "codex" } }, "助", "#E1EDFF").Brand);
    }

    [Fact]
    public void MonitorSeparatesToolApprovalAndPlanDecisionFromRunningAndCompletion()
    {
        var plan = new WorkTask { Stage = DialogueStage.Plan, Status = WorkStatus.Succeeded };
        var execution = new WorkTask { Stage = DialogueStage.Execute, Status = WorkStatus.Running, ExecutionId = "current" };
        var review = new WorkTask { Stage = DialogueStage.Review, Status = WorkStatus.Pending };
        var run = new CollaborationRun { Tasks = [plan, execution, review], Status = RunStatus.Running };
        var approval = new DesktopApprovalPrompt("current", "执行", new("request", "write", "请求写文件", "预览.html", true));
        Assert.Equal(new WorkflowMonitor(WorkflowSignal.Waiting, "等待工具审批"), WorkflowMonitor.From(run, true, approval));
        Assert.Equal(WorkflowSignal.Running, WorkflowMonitor.From(run, true, approval with { ExecutionId = "other" }).Signal);
        run.Status = RunStatus.WaitingInput;
        run.DecisionTaskId = plan.Id;
        Assert.Equal(new WorkflowMonitor(WorkflowSignal.Waiting, "等待确认计划"), WorkflowMonitor.From(run, true, null));
        run.DecisionTaskId = review.Id;
        Assert.Equal(new WorkflowMonitor(WorkflowSignal.Waiting, "等待处理审查"), WorkflowMonitor.From(run, true, null));
        run.Status = RunStatus.Completed;
        Assert.Equal(new WorkflowMonitor(WorkflowSignal.Complete, "已完成"), WorkflowMonitor.From(run, true, null));
        Assert.Equal(new WorkflowMonitor(WorkflowSignal.Idle, "后台已断开"), WorkflowMonitor.From(run, false, null));
    }

    [Fact]
    public void DeliveryListMapsOverflowArtifactsFromExplicitArtifactCollection()
    {
        var agent = new AgentDefinition { Id = "exec-1", Name = "执行助手", Role = "执行" };
        var task = new WorkTask { Id = "task-21", Title = "执行与交付", AgentId = agent.Id, Status = WorkStatus.Succeeded, ToolArtifactIds = ["art-101"] };
        var run = new CollaborationRun { Id = "earliest-run-21", GroupId = "group-a", Goal = "第 1 轮历史交付目标", Status = RunStatus.Completed, Tasks = [task] };
        var detailArtifacts = new[] { new ArtifactRecord { Id = "art-101", RunId = run.Id, TaskId = task.Id, Name = "earliest-result.txt" } };

        // Empty snapshot artifacts return 0 files, whereas explicit RunDetailView artifacts return the overflow tool artifact.
        Assert.Empty(RunDeliveryFile.From(run, [agent], []));
        var resolved = Assert.Single(RunDeliveryFile.From(run, [agent], detailArtifacts));
        Assert.Equal("earliest-result.txt", resolved.Name);
        Assert.Equal("art-101", resolved.ArtifactId);
    }
}
