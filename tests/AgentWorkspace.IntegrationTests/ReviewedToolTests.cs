using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Runtimes;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed partial class ReviewedToolTests
{
    private static string Proposal(string input, string json) =>
        Regex.Matches(input, @"AW_TOOL_[a-f0-9]{32}:")[^1].Value + json;

    private static async Task<string> Start(EngineFixture fx, string engine)
    {
        var seat = new DialogueSeat { Name = "执行", Engine = engine, Permission = SeatEngines.ReviewedTools };
        await fx.Command("groups.save", new GroupRequest("审批测试", [], Seats: [seat], Workspace: fx.DirectoryPath,
            Source: DialogueSource.External));
        var group = fx.Store.Load().Groups.Last();
        Assert.Equal(SeatEngines.ReviewedTools, fx.Store.Load().Agents.Single(a => a.Id == seat.Id).Seat!.Permission);
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "完成离线练习", InputMode.NewTask));
        return group.Id;
    }

    private static async Task<DesktopApprovalPrompt> Pending(EngineFixture fx, string group, string? previous = null)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var snapshot = (WorkspaceSnapshot)await fx.Command("workspace.snapshot", new QueryRequest(group));
            if (snapshot.DesktopApproval is { } prompt && previous != prompt.Approval.Id) return prompt;
            Assert.True(snapshot.State.Runs.Last().Status != RunStatus.Interrupted, snapshot.State.Runs.Last().StatusReason);
            await Task.Delay(20, limit.Token);
        }
    }

    private static void ConfigureLoopback(System.Diagnostics.ProcessStartInfo start, string engine, int port)
    {
        Assert.InRange(port, 1024, 65535);
        var root = Environment.GetEnvironmentVariable("AW_TEST_PROFILE")!;
        Assert.True(Directory.Exists(root));
        start.Environment.TryGetValue("DEVECO_CONFIG_CONTENT", out var config);
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "PATH", "ComSpec", "PATHEXT" })
            start.Environment[key] = Environment.GetEnvironmentVariable(key);
        foreach (var key in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "CLAUDE_CONFIG_DIR", "CODEX_HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME" })
            start.Environment[key] = root;
        var url = $"http://127.0.0.1:{port}/v1";
        start.Environment["OPENAI_API_KEY"] = "offline-test-only";
        start.Environment["OPENAI_BASE_URL"] = url;
        if (SeatEngines.IsWorkBuddy(engine))
        {
            start.Environment["CODEBUDDY_CONFIG_DIR"] = root;
            start.Environment["CODEBUDDY_BASE_URL"] = url;
            start.Environment["CODEBUDDY_API_KEY"] = "offline-test-only";
        }
        if (engine == "codex")
        {
            var provider = "model_providers.offline={name=\"offline\",base_url=\"" + url +
                "\",wire_api=\"responses\",env_key=\"OPENAI_API_KEY\"}";
            foreach (var arg in new[] { "model_provider=\"offline\"", "-c", provider, "-c" })
                start.ArgumentList.Insert(0, arg);
        }
        if (engine == "deveco")
        {
            var settings = System.Text.Json.Nodes.JsonNode.Parse(config!)!;
            settings["provider"] = JsonSerializer.SerializeToNode(new
                { openai = new { options = new { baseURL = url, apiKey = "offline-test-only" } } });
            foreach (var prefix in new[] { "OPENCODE_", "DEVECO_" })
            {
                start.Environment[prefix + "DISABLE_MODELS_FETCH"] = "true";
                start.Environment[prefix + "DISABLE_AUTOUPDATE"] = "true";
                start.Environment[prefix + "PERMISSION"] = """{"*":"deny"}""";
                start.Environment[prefix + "CONFIG_CONTENT"] = settings.ToJsonString();
            }
        }
        start.Environment["ANTHROPIC_API_KEY"] = "offline-test-only";
        start.Environment["ANTHROPIC_BASE_URL"] = $"http://127.0.0.1:{port}";
        start.Environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
        start.Environment["DISABLE_AUTOUPDATER"] = "1";
        start.Environment["HTTP_PROXY"] = start.Environment["HTTPS_PROXY"] = "http://127.0.0.1:1";
        start.Environment["NO_PROXY"] = "127.0.0.1,localhost";
    }

    [Theory]
    [InlineData("workbuddy")]
    [InlineData("workbuddy-ai")]
    [InlineData("claude-haha")]
    [InlineData("claude")]
    [InlineData("opencode")]
    [InlineData("deveco")]
    [InlineData("codex")]
    public async Task ApprovalBindsToTurnAndPayloadAndRecordsVerifiedFile(string engine)
    {
        int count = 0;
        var runtime = new TextCliRuntime((input, preview, token) =>
        {
            if (engine == Environment.GetEnvironmentVariable("AW_TEST_ENGINE") && int.TryParse(Environment.GetEnvironmentVariable("AW_TEST_LOOPBACK_PORT"), out int port))
            {
                count++;
                return TextCliRuntime.RunTurnAsync(new() { Engine = engine, Model = engine switch { "workbuddy" => "glm-5.1", "workbuddy-ai" => "fast-model", "deveco" => "openai/gpt-4o", _ => "" } }, input, preview, token,
                    start => ConfigureLoopback(start, engine, port));
            }
            return Task.FromResult(++count switch
            {
                1 => Proposal(input, """{"tool":"write","path":"index.html","content":"<h1>离线</h1>"}"""),
                2 => Proposal(input, """{"tool":"command","program":"where","args":["where.exe"]}"""),
                _ => "结束\n[FILE] index.html"
            });
        });
        await using var fx = new EngineFixture(runtime);
        string file = Path.Combine(fx.DirectoryPath, "index.html");
        await File.WriteAllTextAsync(file, "before");
        var group = await Start(fx, engine);
        var write = await Pending(fx, group);
        Assert.Equal("before", await File.ReadAllTextAsync(file));
        Assert.Throws<DomainException>(() => runtime.Decide(new("old", write.Approval.Id, true)));
        Assert.True(runtime.Decide(new(write.ExecutionId, write.Approval.Id, true)));
        Assert.Throws<DomainException>(() => runtime.Decide(new(write.ExecutionId, write.Approval.Id, true)));
        var command = await Pending(fx, group, write.Approval.Id);
        Assert.Equal("<h1>离线</h1>", await File.ReadAllTextAsync(file));
        Assert.True(runtime.Decide(new(command.ExecutionId, command.Approval.Id, true)));
        // Real client startup can take longer than the fixture's in-process timeout.
        var state = await fx.WaitFor(s => s.State.Runs.Last().Status is RunStatus.Completed or RunStatus.Interrupted,
            engine == Environment.GetEnvironmentVariable("AW_TEST_ENGINE") ? TimeSpan.FromSeconds(45) : null);
        var run = state.State.Runs.Last();
        Assert.True(run.Status == RunStatus.Completed, run.StatusReason);
        Assert.Equal(3, run.ModelRequestCount);
        Assert.Equal(2, run.ToolCallCount);
        var task = run.Tasks.Single();
        Assert.Equal(0, task.ReviewedOperations.Last().ExitCode);
        Assert.Equal("index.html", Assert.Single(task.Deliveries).RelativePath);
        Assert.Equal(ExternalDispatchState.Confirmed, task.Dispatch!.State);
        Assert.Null(run.DesktopApprovalSinceUtc);
    }

    [Fact]
    public async Task ZeroToolBudgetBlocksBeforeApproval()
    {
        var runtime = new TextCliRuntime((input, _, _) => Task.FromResult(
            Proposal(input, """{"tool":"write","path":"never.txt","content":"no"}""")));
        await using var fx = new EngineFixture(runtime);
        await fx.RestartAsync(state => state.Settings.DefaultLimits.MaxToolCalls = 0);
        var group = await Start(fx, "claude-haha");
        var run = (await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Interrupted)).State.Runs.Last();
        Assert.Equal(0, run.ToolCallCount);
        Assert.Contains("工具", run.StatusReason);
        Assert.Null(((WorkspaceSnapshot)await fx.Command("workspace.snapshot", new QueryRequest(group))).DesktopApproval);
        Assert.False(File.Exists(Path.Combine(fx.DirectoryPath, "never.txt")));
    }

    [Theory]
    [InlineData("""{"tool":"write","path":"x","path":"y","content":"no"}""")]
    [InlineData("""{"tool":"command","program":"cmd","args":[]}""")]
    [InlineData("""{"tool":"write","path":"x","content":"no"} trailing""")]
    public async Task InvalidToolProposalCannotReachApproval(string json)
    {
        var runtime = new TextCliRuntime((input, _, _) => Task.FromResult(Proposal(input, json)));
        await using var fx = new EngineFixture(runtime);
        await Start(fx, "claude-haha");
        var run = (await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Interrupted)).State.Runs.Last();
        Assert.Equal(0, run.ToolCallCount);
        Assert.Empty(run.Tasks.Single().ReviewedOperations);
    }

    [Fact]
    public async Task RejectionHasNoSideEffects()
    {
        int count = 0;
        var runtime = new TextCliRuntime((input, _, _) => Task.FromResult(++count == 1
            ? Proposal(input, """{"tool":"write","path":"blocked.txt","content":"no"}""") : "没有写入"));
        await using var fx = new EngineFixture(runtime);
        var prompt = await Pending(fx, await Start(fx, "claude-haha"));
        runtime.Decide(new(prompt.ExecutionId, prompt.Approval.Id, false));
        var done = await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Completed);
        Assert.Equal(ReviewedStep.Rejected, done.State.Runs.Last().Tasks.Single().ReviewedOperations.Single().Step);
        Assert.False(File.Exists(Path.Combine(fx.DirectoryPath, "blocked.txt")));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("sub/../file.txt")]
    [InlineData("D:\\outside.txt")]
    [InlineData("test:stream")]
    [InlineData("con.txt")]
    public async Task InvalidPathsFailBeforeApproval(string path)
    {
        await using var fx = new EngineFixture();
        Assert.Throws<DomainException>(() => ReviewedWorkspace.Prepare(fx.DirectoryPath, new("write", path, "x")));
    }

    [Fact]
    public async Task ChangedTargetAndUnapprovedProgramsAreBlocked()
    {
        await using var fx = new EngineFixture();
        var root = fx.DirectoryPath;
        var file = Path.Combine(root, "report.txt");
        var action = ReviewedWorkspace.Prepare(root, new("write", "report.txt", "new"));
        await File.WriteAllTextAsync(file, "independent");
        await Assert.ThrowsAsync<DomainException>(() => action.ExecuteAsync(default));
        Assert.Equal("independent", await File.ReadAllTextAsync(file));
        Assert.Throws<DomainException>(() => ReviewedWorkspace.Prepare(root, new("command", Program: "cmd", Args: [])));
        var read = ReviewedWorkspace.Prepare(root, new("read", "report.txt"));
        Assert.Equal("independent", (await read.ExecuteAsync(default)).Result);
        Assert.Contains("report.txt", (await ReviewedWorkspace.Prepare(root, new("list", ".")).ExecuteAsync(default)).Result);
    }

    [Fact]
    public async Task RestartAfterCommittedWriteContinuesWithoutReplayingIt()
    {
        int count = 0;
        var runtime = new TextCliRuntime((input, _, _) =>
        {
            if (++count == 1) return Task.FromResult(Proposal(input, """{"tool":"write","path":"file.txt","content":"one"}"""));
            if (count == 2) throw new DomainException("Offline", "模拟回复中断");
            Assert.Contains("file.txt", input);
            return Task.FromResult("已完成");
        });
        await using var fx = new EngineFixture(runtime);
        var prompt = await Pending(fx, await Start(fx, "claude-haha"));
        runtime.Decide(new(prompt.ExecutionId, prompt.Approval.Id, true));
        var run = (await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Interrupted)).State.Runs.Last();
        Assert.Single(run.Tasks.Single().ReviewedOperations);
        await fx.RestartAsync(state =>
        {
            // Simulate a crash after the atomic replace, before recording the completion.
            var task = state.Runs.Last().Tasks.Single();
            task.ReviewedOperations[0] = task.ReviewedOperations[0] with { Step = ReviewedStep.Started };
            task.Dispatch = task.Dispatch! with { State = ExternalDispatchState.PossiblySent };
        });
        await fx.Command("runs.control", new RunRequest(run.Id, "resume"));
        var finished = (await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Completed)).State.Runs.Last();
        Assert.Equal(1, finished.ToolCallCount);
        Assert.Equal("file.txt", Assert.Single(finished.Tasks.Single().Deliveries).RelativePath);
        Assert.Equal(3, count);
    }

    [Fact]
    public async Task RestartInvalidatesPendingApprovalAndUnknownCommandCannotResume()
    {
        var runtime = new TextCliRuntime((input, _, _) => Task.FromResult(
            Proposal(input, """{"tool":"command","program":"where","args":["where.exe"]}""")));
        await using var fx = new EngineFixture(runtime);
        var prompt = await Pending(fx, await Start(fx, "deveco"));
        await fx.RestartAsync(state =>
        {
            var run = state.Runs.Last();
            run.Status = RunStatus.Interrupted;
            var task = run.Tasks.Single();
            task.ReviewedOperations[0] = task.ReviewedOperations[0] with { Step = ReviewedStep.Started };
            task.Dispatch = task.Dispatch! with { State = ExternalDispatchState.PossiblySent };
        });
        Assert.Throws<DomainException>(() => runtime.Decide(new(prompt.ExecutionId, prompt.Approval.Id, true)));
        var run = fx.Store.Load().Runs.Last();
        var error = await Assert.ThrowsAsync<DomainException>(() => fx.Command("runs.control", new RunRequest(run.Id, "resume")));
        Assert.Equal("ExternalOutcomeUnknown", error.Code);
        Assert.Equal(1, run.ToolCallCount);
    }
}
