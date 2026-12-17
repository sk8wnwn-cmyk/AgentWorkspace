using System.Net;
using System.Text;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Models;
using AgentWorkspace.Infrastructure.Persistence;
using AgentWorkspace.Infrastructure.Runtimes;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class ApplicationDialogueTests
{
    private sealed class CompletionHandler : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var packet = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var payload = packet.RootElement.Clone();
            Requests.Add(payload);
            var messages = payload.GetProperty("messages");
            var system = messages[0].GetProperty("content").GetString()!;
            object delta;
            if (system.Contains("只输出可执行计划"))
                delta = new { content = "不采用的计划\n[OPTION]\n获批的英语学习方案" };
            else if (system.Contains("检查实际交付"))
            {
                var last = messages.EnumerateArray().Last();
                if (last.GetProperty("role").GetString() == "tool")
                    delta = new { content = "检查完成\n[APPROVED]" };
                else
                {
                    var prompt = last.GetProperty("content").GetString()!;
                    Assert.DoesNotContain("Study today", prompt);
                    var path = System.Text.RegularExpressions.Regex.Match(prompt, "artifact://[a-f0-9]{32}").Value;
                    Assert.NotEmpty(path);
                    delta = new { tool_calls = new[] { new { index = 0, id = "review-read", function = new { name = "read_file",
                        arguments = JsonSerializer.Serialize(new { path }) } } } };
                }
            }
            else if (messages.EnumerateArray().Last().GetProperty("role").GetString() == "tool")
                delta = new { content = "已提交 index.html" };
            else
                delta = new { tool_calls = new[] { new { index = 0, id = "file", function = new { name = "write_artifact",
                    arguments = JsonSerializer.Serialize(new { name = "index.html", content = "<h1>Study today</h1>" }) } } } };
            var frame = JsonSerializer.Serialize(new { choices = new[] { new { delta } } });
            return new(HttpStatusCode.OK) { Content = new StringContent("data: " + frame + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }

    [Fact]
    public async Task SharedApiModelTransfersApprovedPlanAndFileAndPreservesPrivateTurns()
    {
        var handler = new CompletionHandler();
        using var http = new HttpClient(handler);
        var provider = new HttpModelProvider(http, new MemoryCredentials());
        await using var fx = new EngineFixture(new BuiltinAgentRuntime(provider), provider);
        var connection = new ProviderConnection { Name = "测试连接", Kind = ProviderKind.ChatCompletions, BaseUrl = "http://localhost/v1", DefaultModel = "test", SupportsTools = true };
        await fx.Command("providers.save", new SaveProviderRequest(connection));
        var seats = Enum.GetValues<DialogueStage>().Select(stage => new DialogueSeat { Stage = stage, Name = stage.ToString(), Engine = connection.Id }).ToList();
        await fx.Command("groups.save", new GroupRequest("内部群", [], Seats: seats, Source: DialogueSource.Application));
        var group = fx.Store.Load().Groups.Last();
        for (var round = 1; round <= 2; round++)
        {
            await fx.Command("messages.send", new SendMessageRequest(group.Id, $"英语学习任务 {round}", InputMode.NewTask));
            var plan = (await fx.WaitFor(s => s.State.Runs.Count == round && s.State.Runs.Last().DecisionTaskId != null)).State.Runs.Last();
            Assert.Equal(1, plan.ExecutionCount);
            Assert.Equal((round - 1) * 5 + 1, handler.Requests.Count);
            await fx.Command("runs.decide", new DecisionRequest(plan.Id, plan.DecisionTaskId!, plan.Generation, "accept", 1));
            await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Completed);
            var executor = handler.Requests[^4].GetProperty("messages");
            Assert.Contains("获批的英语学习方案", executor.EnumerateArray().Last().GetProperty("content").GetString());
            Assert.DoesNotContain(executor.EnumerateArray(), m => m.GetProperty("content").GetString()!.Contains("不采用的计划"));
            Assert.Equal(round - 1, executor.EnumerateArray().Count(m => m.GetProperty("role").GetString() == "assistant"));
            Assert.Equal("tool", handler.Requests[^1].GetProperty("messages").EnumerateArray().Last().GetProperty("role").GetString());
            Assert.Contains("<h1>Study today</h1>", handler.Requests[^1].GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString());
        }
        var thread = (List<ChatMessage>)await fx.Command("dialogues.messages", new DialogueQuery(group.Id, seats[1].Id));
        Assert.Equal(8, thread.Count);
        Assert.All(thread, m => Assert.Equal(seats[1].Id, m.DialogueAgentId));
        Assert.Contains(thread, m => m.Kind == MessageKind.System && m.Content.Contains("write_artifact"));
        Assert.DoesNotContain(fx.Store.ReadMessages(group.Id), m => m.DialogueAgentId != null);
        using var reopened = new SqliteWorkspaceStore(Path.Combine(fx.DirectoryPath, "workspace.db"));
        Assert.Equal(thread.Take(3).Select(m => m.Id), reopened.ReadDialogue(new(group.Id, seats[1].Id, thread[3].Id)).Select(m => m.Id));
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("dialogues.messages", new DialogueQuery(fx.Store.Load().Groups[0].Id, seats[1].Id)));
    }

    [Fact]
    public async Task NewGroupSourceRestrictsEnginesAndOldMixedGroupCanStillLoad()
    {
        await using var fx = new EngineFixture();
        var local = new DialogueSeat { Name = "本机", Engine = "codex", Permission = "read-only" };
        var app = new DialogueSeat { Name = "内部" };
        foreach (var source in Enum.GetValues<DialogueSource>())
            await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.save",
                new GroupRequest("混用", [], Seats: [local, app], Workspace: fx.DirectoryPath, Source: source)));
        await fx.Command("groups.save", new GroupRequest("旧版混合群", [], Seats: [app, local], Workspace: fx.DirectoryPath));
        Assert.Null(fx.Store.Load().Groups.Last().Source);
    }

    [Fact]
    public async Task WorkflowWritesOperationTraceFileAndSupportsDirectExecuteRevision()
    {
        var handler = new ReviseThenApproveHandler();
        using var http = new HttpClient(handler);
        var provider = new HttpModelProvider(http, new MemoryCredentials());
        await using var fx = new EngineFixture(new BuiltinAgentRuntime(provider), provider);
        var connection = new ProviderConnection { Name = "测试连接", Kind = ProviderKind.ChatCompletions, BaseUrl = "http://localhost/v1", DefaultModel = "test", SupportsTools = true };
        await fx.Command("providers.save", new SaveProviderRequest(connection));
        var seats = Enum.GetValues<DialogueStage>().Select(stage => new DialogueSeat { Stage = stage, Name = stage.ToString(), Engine = connection.Id }).ToList();
        await fx.Command("groups.save", new GroupRequest("轨迹群", [], Seats: seats, Workspace: fx.DirectoryPath, Source: DialogueSource.Application));
        var group = fx.Store.Load().Groups.Last();

        await fx.Command("messages.send", new SendMessageRequest(group.Id, "做一个英语学习网页", InputMode.NewTask));
        var waitingPlan = (await fx.WaitFor(s => s.State.Runs.Any(r => r.GroupId == group.Id && r.DecisionTaskId != null))).State.Runs.Last();
        await fx.Command("runs.decide", new DecisionRequest(waitingPlan.Id, waitingPlan.DecisionTaskId!, waitingPlan.Generation, "accept", 0));

        var waitingReview = (await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.WaitingInput && s.State.Runs.Last().DecisionTaskId != null)).State.Runs.Last();
        await fx.Command("runs.decide", new DecisionRequest(waitingReview.Id, waitingReview.DecisionTaskId!, waitingReview.Generation, "revise_execute", -1, "把按钮改成圆角"));

        var completed = (await fx.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Completed)).State.Runs.Last();
        Assert.False(string.IsNullOrEmpty(completed.TraceArtifactId));
        var traceArtifact = fx.Store.Load().Artifacts.Single(a => a.Id == completed.TraceArtifactId);
        var traceText = File.ReadAllText(Path.Combine(fx.DirectoryPath, "artifacts", traceArtifact.RelativePath));
        Assert.Contains("输出候选计划", traceText);
        Assert.Contains("执行并提交交付", traceText);
        Assert.Contains("审查完成（建议修订）", traceText);
        Assert.Contains("保留原计划直接重新执行", traceText);
        Assert.Contains("审查通过（阶段性成果）", traceText);

        var workspaceTrace = Directory.GetFiles(Path.Combine(fx.DirectoryPath, ".agent-workspace"), "workflow-trace-*.md");
        Assert.Single(workspaceTrace);
        Assert.Equal(1, handler.PlanCalls);
        Assert.Equal(2, handler.ExecuteCalls);
    }

    private sealed class ReviseThenApproveHandler : HttpMessageHandler
    {
        public int PlanCalls { get; private set; }
        public int ExecuteCalls { get; private set; }
        private int _reviewCalls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var packet = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var system = packet.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
            string reply;
            if (system.Contains("只输出可执行计划")) { PlanCalls++; reply = "唯一计划：先做词汇卡片"; }
            else if (system.Contains("检查实际交付")) { _reviewCalls++; reply = _reviewCalls == 1 ? "按钮不够圆润\n[REVISE]" : "已修复，无误\n[APPROVED]"; }
            else { ExecuteCalls++; reply = $"第 {ExecuteCalls} 次执行完成"; }
            var frame = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = reply } } } });
            return new(HttpStatusCode.OK) { Content = new StringContent("data: " + frame + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InternalModel503BeforeAndAfterToolCallCanResumeAndPreservesBudgetAndArtifacts(bool legacySavedTask)
    {
        var handler = new RecoveringInternalHandler();
        using var http = new HttpClient(handler);
        var provider = new HttpModelProvider(http, new MemoryCredentials());
        var demo = new DemoAgentRuntime(TimeSpan.Zero);
        var builtin = new BuiltinAgentRuntime(provider);
        await using var fx = new EngineFixture(
            runtime: null,
            modelProvider: provider,
            enforceCoordinator: true,
            runtimeFactory: (_, conn) => conn.Kind == ProviderKind.Demo ? demo : builtin);

        var connection = new ProviderConnection
        {
            Id = "fixture-model",
            Name = "回环内部模型",
            Kind = ProviderKind.ChatCompletions,
            BaseUrl = "http://localhost/v1",
            DefaultModel = "fixture",
            SupportsTools = true
        };
        await fx.Command("providers.save", new SaveProviderRequest(connection));
        var seats = Enum.GetValues<DialogueStage>()
            .Select(stage => new DialogueSeat { Stage = stage, Name = stage.ToString(), Engine = connection.Id })
            .ToList();
        await fx.Command("groups.save", new GroupRequest("内部恢复群", [], Seats: seats, Source: DialogueSource.Application,
            Coordinator: new CoordinatorConfig("demo", "demo", 4)));
        var group = fx.Store.Load().Groups.Single(g => g.Name == "内部恢复群");

        handler.FailNextPlan = true;
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "验证 503 恢复", InputMode.NewTask));
        var interruptedPlan = (await fx.WaitFor(s => s.State.Runs.Any(r => r.GroupId == group.Id && r.Status == RunStatus.Interrupted)))
            .State.Runs.Single(r => r.GroupId == group.Id);
        var planTask = interruptedPlan.Tasks.Single(t => t.Stage == DialogueStage.Plan);
        Assert.Equal(WorkStatus.Failed, planTask.Status);
        Assert.Equal(0, interruptedPlan.ToolCallCount);
        Assert.Equal(2, interruptedPlan.ExecutionCount); // Intake + failed Plan attempt
        Assert.Equal(2, interruptedPlan.ModelRequestCount);
        Assert.Null(planTask.SessionEngine);
        Assert.Equal(ExecutionRuntimeKind.Application, planTask.ExecutionRuntime);

        if (legacySavedTask)
        {
            await fx.RestartAsync(state =>
            {
                var savedTask = state.Runs.Single(r => r.Id == interruptedPlan.Id).Tasks.Single(t => t.Stage == DialogueStage.Plan);
                savedTask.ExecutionRuntime = null;
                savedTask.SessionEngine = connection.Id;
            });
        }

        await fx.Command("runs.control", new RunRequest(interruptedPlan.Id, "resume"));
        var waitingPlan = (await fx.WaitFor(s => s.State.Runs.Any(r => r.Id == interruptedPlan.Id && r.Status == RunStatus.WaitingInput && r.DecisionTaskId != null)))
            .State.Runs.Single(r => r.Id == interruptedPlan.Id);
        Assert.Equal(3, waitingPlan.ExecutionCount);
        Assert.Equal(3, waitingPlan.ModelRequestCount);

        // Now test Execute seat failing with 503 AFTER landing a write_artifact tool result.
        handler.FailExecuteAfterTool = true;
        await fx.Command("runs.decide", new DecisionRequest(waitingPlan.Id, waitingPlan.DecisionTaskId!, waitingPlan.Generation, "accept", 0));
        var interruptedExec = (await fx.WaitFor(s => s.State.Runs.Any(r => r.Id == interruptedPlan.Id && r.Status == RunStatus.Interrupted)))
            .State.Runs.Single(r => r.Id == interruptedPlan.Id);
        var execTask = interruptedExec.Tasks.Single(t => t.Stage == DialogueStage.Execute);
        Assert.Equal(1, interruptedExec.ToolCallCount);
        var landedArtifactId = Assert.Single(execTask.ToolArtifactIds);
        int execBeforeResume = interruptedExec.ExecutionCount;
        int modelBeforeResume = interruptedExec.ModelRequestCount;

        await fx.Command("runs.control", new RunRequest(interruptedPlan.Id, "resume"));
        var completed = (await fx.WaitFor(s => s.State.Runs.Any(r => r.Id == interruptedPlan.Id && r.Status == RunStatus.Completed)))
            .State.Runs.Single(r => r.Id == interruptedPlan.Id);
        var completedExec = completed.Tasks.Single(t => t.Stage == DialogueStage.Execute);
        Assert.Equal([landedArtifactId], completedExec.ToolArtifactIds);
        Assert.Equal(1, completed.ToolCallCount);
        Assert.True(completed.ExecutionCount > execBeforeResume);
        Assert.True(completed.ModelRequestCount > modelBeforeResume);
        Assert.True(handler.SawLandedToolNotice);
        Assert.True(handler.ReviewSawArtifactPathOnly);
    }

    [Theory]
    [InlineData("file-collision")]
    [InlineData("unwritable-directory")]
    public async Task TraceCopyFailureDoesNotBlockPlanApprovalAndStandaloneRewriteSyncsLatestWithoutModelCalls(string failureMode)
    {
        var handler = new ReviseThenApproveHandler();
        using var http = new HttpClient(handler);
        var provider = new HttpModelProvider(http, new MemoryCredentials());
        await using var fx = new EngineFixture(new BuiltinAgentRuntime(provider), provider);
        var projectDir = Directory.CreateDirectory(Path.Combine(fx.DirectoryPath, "project")).FullName;
        var connection = new ProviderConnection { Name = "测试连接", Kind = ProviderKind.ChatCompletions, BaseUrl = "http://localhost/v1", DefaultModel = "test", SupportsTools = true };
        await fx.Command("providers.save", new SaveProviderRequest(connection));
        var seats = Enum.GetValues<DialogueStage>().Select(stage => new DialogueSeat { Stage = stage, Name = stage.ToString(), Engine = connection.Id }).ToList();
        await fx.Command("groups.save", new GroupRequest("副本容错群", [], Seats: seats, Workspace: projectDir, Source: DialogueSource.Application));
        var group = fx.Store.Load().Groups.Single(g => g.Name == "副本容错群");

        var traceDir = Path.Combine(projectDir, ".agent-workspace");
        System.Security.AccessControl.FileSystemAccessRule? denyWriteRule = null;
        if (failureMode == "file-collision")
        {
            File.WriteAllText(traceDir, "fixture file", Encoding.UTF8);
        }
        else
        {
            var dirInfo = Directory.CreateDirectory(traceDir);
            var acl = dirInfo.GetAccessControl();
            var currentUser = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            denyWriteRule = new System.Security.AccessControl.FileSystemAccessRule(
                currentUser,
                System.Security.AccessControl.FileSystemRights.CreateFiles | System.Security.AccessControl.FileSystemRights.WriteData,
                System.Security.AccessControl.AccessControlType.Deny);
            acl.AddAccessRule(denyWriteRule);
            dirInfo.SetAccessControl(acl);
        }

        try
        {
            await fx.Command("messages.send", new SendMessageRequest(group.Id, "验证副本写失败不中断审批", InputMode.NewTask));
            var waitingPlan = (await fx.WaitFor(s => s.State.Runs.Any(r => r.GroupId == group.Id && r.Status == RunStatus.WaitingInput && r.DecisionTaskId != null && !string.IsNullOrWhiteSpace(r.TraceCopyError))))
                .State.Runs.Single(r => r.GroupId == group.Id);
            Assert.False(string.IsNullOrWhiteSpace(waitingPlan.TraceCopyError));

            var planMessages = fx.Store.ReadMessages(group.Id).Where(m => m.Kind == MessageKind.Agent).ToList();
            Assert.Single(planMessages);
            Assert.Equal(WorkStatus.Succeeded, waitingPlan.Tasks.Single(t => t.Stage == DialogueStage.Plan).Status);
            Assert.Equal(1, handler.PlanCalls);

            // Approving the plan succeeds even when project mirror copy fails!
            await fx.Command("runs.decide", new DecisionRequest(waitingPlan.Id, waitingPlan.DecisionTaskId!, waitingPlan.Generation, "accept", 0));
            var waitingReview = (await fx.WaitFor(s => s.State.Runs.Any(r => r.Id == waitingPlan.Id && r.Status == RunStatus.WaitingInput && r.DecisionTaskId != null && !string.IsNullOrWhiteSpace(r.TraceCopyError))))
                .State.Runs.Single(r => r.Id == waitingPlan.Id);
            Assert.False(string.IsNullOrWhiteSpace(waitingReview.TraceCopyError));

            await fx.Command("runs.decide", new DecisionRequest(waitingReview.Id, waitingReview.DecisionTaskId!, waitingReview.Generation, "revise_execute", -1, "微调按钮样式"));
            var completed = (await fx.WaitFor(s => s.State.Runs.Any(r => r.Id == waitingPlan.Id && r.Status == RunStatus.Completed && !string.IsNullOrWhiteSpace(r.TraceCopyError))))
                .State.Runs.Single(r => r.Id == waitingPlan.Id);

            int execCountBeforeRewrite = completed.ExecutionCount;
            int modelCountBeforeRewrite = completed.ModelRequestCount;
            int planCallsBeforeRewrite = handler.PlanCalls;
            int execCallsBeforeRewrite = handler.ExecuteCalls;

            // Explicit rewrite while still blocked reports TraceCopyFailed without touching run status or calling models.
            var stillBlocked = await Assert.ThrowsAsync<DomainException>(() =>
                fx.Command("runs.copyTrace", new TraceCopyRequest(completed.Id)));
            Assert.Equal("TraceCopyFailed", stillBlocked.Code);

            // Stale expected revision is rejected so an older retry never overwrites newer trace history.
            var stale = await Assert.ThrowsAsync<DomainException>(() =>
                fx.Command("runs.copyTrace", new TraceCopyRequest(completed.Id, ExpectedRevision: 1)));
            Assert.Equal("TraceRevisionMismatch", stale.Code);

            // Restore project directory writability and rewrite only the mirror copy.
            if (failureMode == "file-collision")
            {
                File.Delete(traceDir);
            }
            else if (denyWriteRule is not null)
            {
                var dirInfo = new DirectoryInfo(traceDir);
                var acl = dirInfo.GetAccessControl();
                acl.RemoveAccessRule(denyWriteRule);
                dirInfo.SetAccessControl(acl);
                denyWriteRule = null;
            }

            await fx.Command("runs.copyTrace", new TraceCopyRequest(completed.Id));

            var synced = (await fx.Snapshot()).State.Runs.Single(r => r.Id == completed.Id);
            Assert.Null(synced.TraceCopyError);
            Assert.Equal(execCountBeforeRewrite, synced.ExecutionCount);
            Assert.Equal(modelCountBeforeRewrite, synced.ModelRequestCount);
            Assert.Equal(planCallsBeforeRewrite, handler.PlanCalls);
            Assert.Equal(execCallsBeforeRewrite, handler.ExecuteCalls);

            var managedTraceArtifact = fx.Store.Load().Artifacts.Single(a => a.Id == synced.TraceArtifactId);
            var managedText = File.ReadAllText(Path.Combine(fx.DirectoryPath, "artifacts", managedTraceArtifact.RelativePath), Encoding.UTF8);
            var mirrorPath = Path.Combine(traceDir, $"workflow-trace-{synced.Id[..8]}.md");
            Assert.True(File.Exists(mirrorPath));
            Assert.Equal(managedText, File.ReadAllText(mirrorPath, Encoding.UTF8));
        }
        finally
        {
            if (denyWriteRule is not null && Directory.Exists(traceDir))
            {
                var dirInfo = new DirectoryInfo(traceDir);
                var acl = dirInfo.GetAccessControl();
                acl.RemoveAccessRule(denyWriteRule);
                dirInfo.SetAccessControl(acl);
            }
        }
    }

    [Fact]
    public async Task PrimaryManagedCommitFailureStillSurfacesErrorAndDoesNotLeaveSucceededTask()
    {
        var handler = new ReviseThenApproveHandler();
        using var http = new HttpClient(handler);
        var provider = new HttpModelProvider(http, new MemoryCredentials());
        await using var fx = new EngineFixture(new BuiltinAgentRuntime(provider), provider);
        var connection = new ProviderConnection { Name = "主提交测试", Kind = ProviderKind.ChatCompletions, BaseUrl = "http://localhost/v1", DefaultModel = "test" };
        await fx.Command("providers.save", new SaveProviderRequest(connection));
        var seats = new List<DialogueSeat> { new() { Stage = DialogueStage.Plan, Name = "Plan", Engine = connection.Id } };
        await fx.Command("groups.save", new GroupRequest("主记录失败群", [], Seats: seats, Source: DialogueSource.Application));
        var group = fx.Store.Load().Groups.Single(g => g.Name == "主记录失败群");

        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(fx.DirectoryPath, "workspace.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER fail_primary_trace_artifact BEFORE INSERT ON Artifacts
                WHEN json_extract(NEW.payload, '$.name') = 'workflow-trace.md'
                BEGIN
                    SELECT RAISE(ABORT, 'primary trace commit failed');
                END;
                """;
            cmd.ExecuteNonQuery();
        }

        await fx.Command("messages.send", new SendMessageRequest(group.Id, "验证主记录失败反馈", InputMode.NewTask));
        var interrupted = (await fx.WaitFor(s => s.State.Runs.Any(r => r.GroupId == group.Id && r.Status == RunStatus.Interrupted)))
            .State.Runs.Single(r => r.GroupId == group.Id);
        Assert.Null(interrupted.DecisionTaskId);
        Assert.Equal(WorkStatus.Failed, interrupted.Tasks.Single().Status);
        Assert.DoesNotContain(fx.Store.ReadMessages(group.Id), m => m.Kind == MessageKind.Agent);
    }

    private sealed class RecoveringInternalHandler : HttpMessageHandler
    {
        public bool FailNextPlan { get; set; }
        public bool FailExecuteAfterTool { get; set; }
        public bool SawLandedToolNotice { get; private set; }
        public bool ReviewSawArtifactPathOnly { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var packet = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var messages = packet.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            var system = messages[0].GetProperty("content").GetString()!;
            var last = messages[^1];
            var lastRole = last.GetProperty("role").GetString()!;
            var lastContent = last.GetProperty("content").GetString() ?? "";

            if (system.Contains("只输出可执行计划"))
            {
                if (FailNextPlan)
                {
                    FailNextPlan = false;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
                return StreamText("恢复后的候选计划");
            }
            if (system.Contains("检查实际交付"))
            {
                if (lastContent.Contains("artifact://", StringComparison.Ordinal) && !lastContent.Contains("Recovered Artifact", StringComparison.Ordinal))
                    ReviewSawArtifactPathOnly = true;
                return StreamText("核验通过\n[APPROVED]");
            }

            if (lastRole == "tool")
            {
                if (FailExecuteAfterTool)
                {
                    FailExecuteAfterTool = false;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
                return StreamText("已生成交付文件");
            }

            if (lastContent.Contains("本工作项已落地的工具产物", StringComparison.Ordinal))
            {
                SawLandedToolNotice = true;
                return StreamText("沿用已落地的 index.html 完成交付");
            }

            var toolDelta = new
            {
                tool_calls = new[]
                {
                    new
                    {
                        index = 0,
                        id = "call-1",
                        function = new
                        {
                            name = "write_artifact",
                            arguments = JsonSerializer.Serialize(new { name = "index.html", content = "<h1>Recovered Artifact</h1>" })
                        }
                    }
                }
            };
            var frame = JsonSerializer.Serialize(new { choices = new[] { new { delta = toolDelta } } });
            return new(HttpStatusCode.OK) { Content = new StringContent("data: " + frame + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }

        private static HttpResponseMessage StreamText(string content)
        {
            var frame = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } });
            return new(HttpStatusCode.OK) { Content = new StringContent("data: " + frame + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }
}
