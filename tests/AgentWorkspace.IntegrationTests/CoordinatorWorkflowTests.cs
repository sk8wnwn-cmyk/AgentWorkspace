using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class CoordinatorWorkflowTests
{
    [Fact]
    public async Task LegacyGroupRequiresConfigurationButDiscussionRemainsAvailable()
    {
        await using var fixture = new EngineFixture(enforceCoordinator: true);
        var seed = await fixture.Snapshot();
        var provider = new ProviderConnection { Name = "本地测试模型", Kind = ProviderKind.Ollama,
            BaseUrl = "http://127.0.0.1:11434", DefaultModel = "test" };
        await fixture.Command("providers.save", new SaveProviderRequest(provider, ""));
        var originalGroup = seed.State.Groups[0];
        var agent = seed.State.Agents.First(a => a.Id == originalGroup.MemberIds[0]);
        agent.ProviderId = provider.Id;
        agent.ModelId = provider.DefaultModel;
        await fixture.Command("agents.save", agent);
        var rejected = await Assert.ThrowsAsync<DomainException>(() =>
            fixture.Command("messages.send", new SendMessageRequest(originalGroup.Id, "编写汇总工具", InputMode.NewTask)));
        Assert.Equal("CoordinatorRequired", rejected.Code);
        await fixture.Command("messages.send", new SendMessageRequest(originalGroup.Id, "仅记录需求", InputMode.Discussion));
        Assert.Empty((await fixture.Snapshot()).State.Runs);
        await fixture.Command("groups.coordinator", new GroupCoordinatorRequest(originalGroup.Id, new(provider.Id)));
        var group = (await fixture.Snapshot()).State.Groups.Single(g => g.Id == originalGroup.Id);
        Assert.NotNull(group.CoordinatorId);
    }

    [Fact]
    public async Task ClarificationAndPlanRevisionUseOriginalSeatsAndDeliveryWaitsForReview()
    {
        var runtime = new ScriptedCoordinator(clarify: true);
        await using var fixture = new EngineFixture(runtime, enforceCoordinator: true);
        var groupId = await SaveDemoTeam(fixture, 6);
        await fixture.Command("messages.send", new SendMessageRequest(groupId, "生成 CSV 汇总工具", InputMode.NewTask));
        var awaitingAnswer = await WaitForDecision(fixture);
        Assert.Equal(CoordinatorStep.Intake, Assert.Single(awaitingAnswer.Tasks).Coordination);
        await fixture.Command("messages.send", new SendMessageRequest(groupId, "仅留言不回答", InputMode.Discussion));
        Assert.Single(runtime.Calls);
        await fixture.Command("messages.send", new SendMessageRequest(groupId, "按日期汇总", InputMode.Supplement));
        var original = await WaitForDecision(fixture, DialogueStage.Plan);
        var plan = original.Tasks.Single(t => t.Stage == DialogueStage.Plan);
        Assert.All(original.Tasks.Where(t => t.Stage != DialogueStage.Plan && t.Coordination != CoordinatorStep.Intake),
            t => Assert.Null(t.ExecutionId));
        Assert.Empty(original.Tasks.Single(t => t.Stage == DialogueStage.Execute).AgentId);
        await fixture.Command("runs.decide", new DecisionRequest(original.Id, plan.Id, original.Generation, "revise", 0, "改为按类别汇总"));
        var revised = await WaitForDecision(fixture, DialogueStage.Plan);
        var updated = revised.Tasks.Single(t => t.Stage == DialogueStage.Plan);
        Assert.Equal(plan.Id, updated.Id);
        Assert.Equal(plan.AgentId, updated.AgentId);
        Assert.Equal(2, updated.Revision);
        await Assert.ThrowsAsync<DomainException>(() =>
            fixture.Command("runs.decide", new DecisionRequest(original.Id, plan.Id, original.Generation, "accept", 0)));
        using (var legacy = new SqliteConnection($"Data Source={Path.Combine(fixture.DirectoryPath, "workspace.db")};Pooling=False"))
        {
            legacy.Open();
            using var command = legacy.CreateCommand();
            command.CommandText = "UPDATE Messages SET payload=json_remove(payload,'$.planRevision') WHERE json_extract(payload,'$.planRevision')=1";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await fixture.RestartAsync();
        var query = new PlanVersionRequest(revised.Id, updated.Id, revised.Generation);
        var versions = (PlanVersion[])await fixture.Command("runs.planVersions", query);
        Assert.Equal(new[] { 2, 1 }, versions.Select(v => v.Revision));
        Assert.True(versions[0].IsCurrent);
        Assert.False(versions[1].IsCurrent);
        var historical = query with { PlanVersionId = versions[1].Id };
        var options = (string[])await fixture.Command("runs.planOptions", historical);
        Assert.Equal("按日期输出可排序的金额表。", options[1]);
        var nonPlan = fixture.Store.ReadMessages(groupId).First(message => message.Kind == MessageKind.Agent &&
            message.TaskId == awaitingAnswer.Tasks[0].Id);
        var decision = new DecisionRequest(revised.Id, updated.Id, revised.Generation, "accept", 1, PlanVersionId: versions[1].Id);
        var forbidden = await Assert.ThrowsAsync<DomainException>(() =>
            fixture.Command("runs.decide", decision with { PlanVersionId = nonPlan.Id }));
        Assert.Equal("PlanVersionMissing", forbidden.Code);
        Assert.DoesNotContain("Dispatch", runtime.Calls);
        Assert.DoesNotContain("Execute", runtime.Calls);
        await fixture.Command("runs.decide", decision);
        var final = (await fixture.WaitFor(s => s.State.Runs.Single().Status == RunStatus.Completed)).State.Runs.Single();
        Assert.Equal(4, final.CoordinatorRequestCount);
        Assert.Equal(options[1], fixture.Store.Load().Runs.Single().ApprovedPlan);
        var dispatch = Assert.Single(runtime.Requests, r => r.Task.Coordination == CoordinatorStep.Dispatch);
        var execution = Assert.Single(runtime.Requests, r => r.Task.Stage == DialogueStage.Execute);
        Assert.Equal(final.Tasks[0].AgentId, dispatch.Agent.Id);
        Assert.Equal(final.Tasks[0].AgentId, final.Tasks[^1].AgentId);
        Assert.Equal("表格执行席", execution.Agent.Name);
        Assert.Contains(options[1], dispatch.Context[^1].Content);
        Assert.Contains(options[1], execution.Context[^1].Content);
        Assert.DoesNotContain("按类别输出", execution.Context[^1].Content);
        Assert.Equal(new[] { "Intake", "Intake", "Plan", "Plan", "Dispatch", "Execute", "Review", "Delivery" }, runtime.Calls.ToArray());
        var logs = (await fixture.Snapshot()).Logs;
        Assert.Contains(logs, entry => entry.Category == "席位交接" && entry.Summary.Contains("主控席 → 表格执行席"));
        Assert.Contains(logs, entry => entry.Category == "用户决定" && entry.Summary.Contains("第 1 版 · 方案 2"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidSeatOrCoordinatorBudgetPreventsExecution(bool unknownSeat)
    {
        var runtime = new ScriptedCoordinator(clarify: !unknownSeat, invalid: unknownSeat);
        await using var fixture = new EngineFixture(runtime, enforceCoordinator: true);
        var groupId = await SaveDemoTeam(fixture, 3);
        await fixture.Command("messages.send", new SendMessageRequest(groupId, "审核分类金额", InputMode.NewTask));
        if (unknownSeat)
        {
            var interrupted = await fixture.WaitFor(s => s.State.Runs.Single().Status == RunStatus.Interrupted);
            Assert.Contains("角色不匹配", interrupted.State.Runs.Single().StatusReason);
            Assert.Single(interrupted.State.Runs.Single().Tasks);
            return;
        }
        await WaitForDecision(fixture);
        await fixture.Command("messages.send", new SendMessageRequest(groupId, "补充明确金额规则", InputMode.Supplement));
        var plan = await WaitForDecision(fixture, DialogueStage.Plan);
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            fixture.Command("runs.decide", new DecisionRequest(plan.Id, plan.DecisionTaskId!, plan.Generation, "accept")));
        Assert.Equal("BudgetExceeded", error.Code);
        var waiting = (await fixture.Snapshot()).State.Runs.Single();
        Assert.Equal(RunStatus.WaitingInput, waiting.Status);
        Assert.Empty(waiting.ApprovedPlan);
        Assert.Equal(2, waiting.CoordinatorRequestCount);
        Assert.DoesNotContain("Dispatch", runtime.Calls);
        Assert.DoesNotContain("Execute", runtime.Calls);
    }

    [Fact]
    public async Task CoordinatorCannotDispatchToAnAgentOutsideTheExecutionCandidates()
    {
        var runtime = new ScriptedCoordinator(clarify: false, invalidDispatch: true);
        await using var fixture = new EngineFixture(runtime, enforceCoordinator: true);
        var groupId = await SaveDemoTeam(fixture, 6);
        await fixture.Command("messages.send", new SendMessageRequest(groupId, "生成 CSV 汇总工具", InputMode.NewTask));
        var plan = await WaitForDecision(fixture, DialogueStage.Plan);
        await fixture.Command("runs.decide", new DecisionRequest(plan.Id, plan.DecisionTaskId!, plan.Generation, "accept"));
        var rejected = (await fixture.WaitFor(s => s.State.Runs.Single().Status == RunStatus.Interrupted)).State.Runs.Single();
        Assert.Contains("角色不匹配", rejected.StatusReason);
        Assert.Null(rejected.Tasks.Single(t => t.Stage == DialogueStage.Execute).ExecutionId);
        Assert.DoesNotContain("Execute", runtime.Calls);
    }

    private static async Task<string> SaveDemoTeam(EngineFixture fixture, int max)
    {
        var seats = Enum.GetValues<DialogueStage>().Select(stage => new DialogueSeat { Name = stage.ToString(), Stage = stage }).ToList();
        seats.Add(new() { Name = "表格执行席", Stage = DialogueStage.Execute });
        await fixture.Command("groups.save", new GroupRequest("协调验收", [], Seats: seats,
            Source: DialogueSource.Application, Coordinator: new("demo", RequestLimit: max)));
        return (await fixture.Snapshot()).State.Groups.Single(g => g.Name == "协调验收").Id;
    }

    private static async Task<CollaborationRun> WaitForDecision(EngineFixture fixture, DialogueStage? stage = null) =>
        (await fixture.WaitFor(s => s.State.Runs.Single().Status == RunStatus.WaitingInput &&
            s.State.Runs.Single().Tasks.Single(t => t.Id == s.State.Runs.Single().DecisionTaskId).Stage == stage)).State.Runs.Single();

    private sealed class ScriptedCoordinator(bool clarify, bool invalid = false, bool invalidDispatch = false) : IAgentRuntime
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public ConcurrentQueue<ExecutionRequest> Requests { get; } = new();
        public RuntimeCapabilities Capabilities { get; } = new(false, false, false, "确定性协作验收");

        public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await services.ReserveModelCall(ct);
            Requests.Enqueue(request);
            Calls.Enqueue(request.Task.Coordination?.ToString() ?? request.Task.Stage.ToString()!);
            var text = request.Task.Coordination switch
            {
                CoordinatorStep.Delivery => """{"action":"deliver","text":"实际文件已审核并保存。"}""",
                CoordinatorStep.Intake when clarify && request.InputRevision == 1 => """{"action":"clarify","text":"请说明如何分组。"}""",
                CoordinatorStep.Intake => Propose(request.Context[^1].Content),
                CoordinatorStep.Dispatch => Propose(request.Context[^1].Content, dispatch: true),
                _ when request.Task.Stage == DialogueStage.Plan && request.Task.Revision == 1 =>
                    "按日期汇总金额。\n[OPTION]\n按日期输出可排序的金额表。",
                _ when request.Task.Stage == DialogueStage.Plan => "按类别输出汇总。",
                _ when request.Task.Stage == DialogueStage.Review => "核验已保存结果。\n[APPROVED]",
                _ => "按确定的分组规则汇总金额。"
            };
            yield return new("text", text);
            yield return new("done");
        }

        private string Propose(string input, bool dispatch = false)
        {
            const string prefix = "\n\n候选成员：";
            var start = input.LastIndexOf(prefix, StringComparison.Ordinal) + prefix.Length;
            using var members = JsonDocument.Parse(input[start..input.IndexOf('\n', start)]);
            string Id(DialogueStage stage) => members.RootElement.EnumerateArray()
                .Last(a => a.GetProperty("stage").GetString() == stage.ToString()).GetProperty("id").GetString()!;
            if (dispatch)
                return JsonSerializer.Serialize(new { action = "dispatch", executor = invalidDispatch ? "outside-candidates" : Id(DialogueStage.Execute),
                    text = "该席位适合处理金额表。" });
            return JsonSerializer.Serialize(new { action = "plan", planner = invalid ? "another-group" : Id(DialogueStage.Plan),
                reviewer = Id(DialogueStage.Review), text = "核验类别、金额和空输入。" });
        }
    }
}
