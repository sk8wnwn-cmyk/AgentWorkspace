using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Runtimes;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed partial class ReviewedToolTests
{
    [Fact]
    public async Task EverySeatCanRequestToolsAndReviewSeesOnlyPathUntilApproved()
    {
        var plan = new DialogueSeat { Name = "计划", Engine = "workbuddy", Stage = DialogueStage.Plan, Permission = SeatEngines.ReviewedTools };
        var execute = new DialogueSeat { Name = "执行", Engine = "claude-haha", Permission = SeatEngines.ReviewedTools };
        var review = new DialogueSeat { Name = "审查", Engine = "claude-haha", Stage = DialogueStage.Review, Permission = "read-only", NativeMode = "dontAsk" };
        int turn = 0;
        string beforeRead = "", afterRead = "";
        var runtime = new TextCliRuntime((input, _, _) =>
        {
            int current = ++turn;
            if (current == 8) beforeRead = input;
            if (current == 9) afterRead = input;
            return Task.FromResult(current switch
            {
                1 or 3 => Proposal(input, """{"tool":"list","path":"."}"""),
                2 => JsonSerializer.Serialize(new { action = "plan", planner = plan.Id, reviewer = review.Id, text = "检查页面" }),
                4 => "创建 index.html 并审查",
                5 => JsonSerializer.Serialize(new { action = "dispatch", executor = execute.Id, text = "执行本计划" }),
                6 => Proposal(input, """{"tool":"write","path":"index.html","content":"<h1>ReadAfterGrant</h1>"}"""),
                7 => "已完成\n[FILE] index.html",
                8 => Proposal(input, """{"tool":"read","path":"index.html"}"""),
                9 => "已核对\n[APPROVED]",
                10 => """{"action":"deliver","text":"交付已核对"}""",
                _ => throw new InvalidOperationException()
            });
        });
        await using var fx = new EngineFixture(runtime, enforceCoordinator: true);
        await fx.Command("groups.save", new GroupRequest("全席位", [], Seats: [plan, execute, review], Workspace: fx.DirectoryPath,
            Source: DialogueSource.External, Coordinator: new("codex", RequestLimit: 8, Permission: SeatEngines.ReviewedTools)));
        var group = fx.Store.Load().Groups.Last();
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "制作 HTML", InputMode.NewTask));
        string? previous = null;
        async Task Allow()
        {
            var prompt = await Pending(fx, group.Id, previous);
            previous = prompt.Approval.Id;
            runtime.Decide(new(prompt.ExecutionId, previous, true));
        }
        await Allow();
        await Allow();
        var waiting = (await fx.WaitFor(s => s.State.Runs.Last().DecisionTaskId != null)).State.Runs.Last();
        await fx.Command("runs.decide", new DecisionRequest(waiting.Id, waiting.DecisionTaskId!, waiting.Generation, "accept", 0));
        await Allow();
        await Allow();
        var done = (await fx.WaitFor(s => s.State.Runs.Last().Status is RunStatus.Completed or RunStatus.Interrupted)).State.Runs.Last();
        Assert.True(done.Status == RunStatus.Completed, done.StatusReason);
        Assert.Equal(4, done.ToolCallCount);
        Assert.Equal(10, done.ModelRequestCount);
        Assert.Contains("已核实交付：index.html", beforeRead);
        Assert.DoesNotContain("ReadAfterGrant", beforeRead);
        Assert.DoesNotContain("\"tool\":\"write\"", beforeRead);
        Assert.Contains("ReadAfterGrant", afterRead);
        Assert.All(done.Tasks.SelectMany(t => t.ReviewedOperations), o => Assert.Equal(ReviewedStep.Completed, o.Step));
    }

    [Theory]
    [InlineData("command")]
    [InlineData("write")]
    public async Task ReadOnlyRejectsSideEffectsBeforeApproval(string action)
    {
        var runtime = new TextCliRuntime((input, _, _) => Task.FromResult(Proposal(input,
            action == "command" ? """{"tool":"command","program":"where","args":["where.exe"]}""" :
                """{"tool":"write","path":"never.txt","content":"no"}""")));
        await using var fx = new EngineFixture(runtime);
        var seat = new DialogueSeat { Name = "对话", Engine = "claude-haha", Permission = "read-only" };
        await fx.Command("groups.save", new GroupRequest("只读", [], Seats: [seat], Workspace: fx.DirectoryPath));
        var group = fx.Store.Load().Groups.Last();
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "测试", InputMode.NewTask));
        var failed = await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Interrupted);
        Assert.Equal(0, failed.State.Runs.Last().ToolCallCount);
        Assert.Null(failed.DesktopApproval);
        Assert.False(File.Exists(Path.Combine(fx.DirectoryPath, "never.txt")));
    }

    [Fact]
    public async Task NativePermissionSurvivesReloadAndCanBeChangedForEverySeat()
    {
        await using var fx = new EngineFixture();
        var seats = Enum.GetValues<DialogueStage>().Select(stage => new DialogueSeat
        {
            Name = stage.ToString(), Engine = "claude-haha", Stage = stage, Permission = SeatEngines.NativeTools, NativeMode = "plan"
        }).ToList();
        await fx.Command("groups.save", new GroupRequest("原生模式", [], Workspace: fx.DirectoryPath, Seats: seats,
            Source: DialogueSource.External, Coordinator: new("workbuddy", Permission: SeatEngines.NativeTools, NativeMode: "plan")));
        var group = fx.Store.Load().Groups.Last();
        await fx.RestartAsync(state => state.Agents.Where(a => a.SeatGroupId == group.Id).ToList().ForEach(a => a.SessionId = "old"));
        Assert.Equal(4, group.MemberIds.Count);
        foreach (var id in group.MemberIds)
        {
            var before = fx.Store.Load().Agents.Single(a => a.Id == id);
            Assert.Equal(SeatEngines.NativeTools, before.Seat!.Permission);
            Assert.Equal("plan", before.Seat.NativeMode);
            var update = new MemberSeatUpdateRequest(group.Id, id, before.Seat.Engine, Permission: SeatEngines.NativeTools, NativeMode: "acceptEdits");
            await fx.Command("groups.updateMember", update);
            var after = fx.Store.Load().Agents.Single(a => a.Id == id);
            Assert.Equal("acceptEdits", after.Seat!.NativeMode);
            Assert.Equal("", after.SessionId);
            await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.updateMember", update with { NativeMode = "unknown" }));
            await fx.Command("groups.updateMember", update with { Permission = SeatEngines.ReviewedTools, NativeMode = "" });
            Assert.True(SeatEngines.UsesReviewedTools(fx.Store.Load().Agents.Single(a => a.Id == id).Seat));
        }
    }

    private sealed class OfflineProvider : IModelProvider
    {
        private int _count;
        public async IAsyncEnumerable<ModelEvent> GenerateAsync(ModelRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Assert.Empty(request.Tools!);
            await Task.Yield();
            yield return new("text", ++_count == 1
                ? Proposal(request.Messages.Single().Content, """{"tool":"write","path":"api.txt","content":"approved"}""")
                : "已完成");
        }
        public Task<ConnectionTestResult> TestAsync(ProviderConnection connection, string modelId, bool inference, CancellationToken ct)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task ProviderSeatWritesOnlyThroughTheGroupApprovalChannel()
    {
        var runtime = new BuiltinAgentRuntime(new OfflineProvider());
        await using var fx = new EngineFixture(runtime);
        var provider = new ProviderConnection { Name = "离线连接", Kind = ProviderKind.Ollama,
            BaseUrl = "http://127.0.0.1:11434", DefaultModel = "offline" };
        await fx.Command("providers.save", new SaveProviderRequest(provider, ""));
        var seat = new DialogueSeat { Name = "连接", Engine = provider.Id, Permission = SeatEngines.ReviewedTools };
        await fx.Command("groups.save", new GroupRequest("模型", [], Seats: [seat], Workspace: fx.DirectoryPath, Source: DialogueSource.Application));
        var group = fx.Store.Load().Groups.Last();
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "写文件", InputMode.NewTask));
        var prompt = await Pending(fx, group.Id);
        Assert.StartsWith("workspace:model:", prompt.Approval.Id);
        var path = Path.Combine(fx.DirectoryPath, "api.txt");
        Assert.False(File.Exists(path));
        runtime.Decide(new(prompt.ExecutionId, prompt.Approval.Id, true));
        var done = await fx.WaitFor(s => s.State.Runs.Last().Status is RunStatus.Interrupted or RunStatus.Completed);
        Assert.Equal(RunStatus.Completed, done.State.Runs.Last().Status);
        Assert.Equal("approved", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task NativeClientReadsInSelectedWorkspace()
    {
        if (Environment.GetEnvironmentVariable("AW_TEST_ENGINE") != "native-claude-haha" ||
            !int.TryParse(Environment.GetEnvironmentVariable("AW_TEST_LOOPBACK_PORT"), out int port))
        {
            await Assert.ThrowsAsync<DomainException>(() => TextCliRuntime.RunTurnAsync(
                new() { Engine = "claude-haha", Permission = SeatEngines.NativeTools }, "no workspace", null, default));
            return;
        }
        var workspace = Path.Combine(Environment.GetEnvironmentVariable("AW_TEST_PROFILE")!, "project");
        Directory.CreateDirectory(workspace);
        var file = Path.Combine(workspace, "review.html");
        await File.WriteAllTextAsync(file, "<h1>NativeReadConfirmed</h1>");
        var seat = new DialogueSeat { Engine = "claude-haha", Permission = SeatEngines.NativeTools, NativeMode = "plan" };
        var reply = await TextCliRuntime.RunTurnAsync(seat, "Read review.html using Read.", null, default, start =>
        {
            Assert.Equal(workspace, start.WorkingDirectory);
            var args = start.ArgumentList.ToList();
            Assert.DoesNotContain("--tools", args);
            Assert.Equal("plan", args[args.IndexOf("--permission-mode") + 1]);
            ConfigureLoopback(start, seat.Engine, port);
        }, workspace: workspace);
        Assert.Equal("NativeVerified", reply);
        Assert.Equal("<h1>NativeReadConfirmed</h1>", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task ToolFramesOnlyAcceptedInNativeMode()
    {
        const string frames = """
            {"type":"assistant","message":{"content":[{"type":"tool_use","name":"Read","input":{"path":"private.txt"}}]}}
            {"type":"result","result":"核实完毕"}
            """;
        Assert.Null(await TextCliRuntime.CollectAsync(new StringReader(frames), "claude-haha", null, default));
        Assert.Equal("核实完毕", await TextCliRuntime.CollectAsync(new StringReader(frames), "claude-haha", null, default, native: true));
    }
}
