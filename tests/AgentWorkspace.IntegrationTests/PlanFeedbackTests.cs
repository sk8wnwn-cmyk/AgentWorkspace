using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class PlanFeedbackTests
{
    [Fact]
    public async Task PlanAndReviewFeedbackReturnToPlanAndWaitForNewApproval()
    {
        var runtime = new RecordingRuntime();
        await using var fx = new EngineFixture(runtime);
        var group = await CreateGroup(fx, [DialogueStage.Plan, DialogueStage.Execute, DialogueStage.Review]);
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "隔离验证计划修改与审查返工", InputMode.NewTask));
        var firstPlan = await WaitForDecision(fx, DialogueStage.Plan, 1);
        var accidentalApproval = await Assert.ThrowsAsync<DomainException>(() =>
            fx.Command("runs.decide", Decision(firstPlan, "accept", "只给计划席的意见一")));
        Assert.Equal("PlanFeedbackRequiresRevision", accidentalApproval.Code);
        Assert.Equal(DialogueStage.Plan, Assert.Single(runtime.Requests).Task.Stage);
        Assert.Equal(firstPlan.Generation, (await WaitForDecision(fx, DialogueStage.Plan, 1)).Generation);

        await fx.Command("runs.decide", Decision(firstPlan, "revise", "只给计划席的意见一"));
        var secondPlan = await WaitForDecision(fx, DialogueStage.Plan, 2);
        var planOnly = runtime.Requests.ToArray();
        Assert.Equal([DialogueStage.Plan, DialogueStage.Plan], planOnly.Select(r => r.Task.Stage));
        Assert.Contains("只给计划席的意见一", planOnly[^1].Context[^1].Content);
        await fx.Command("runs.decide", Decision(secondPlan, "accept"));
        var review = await WaitForDecision(fx, DialogueStage.Review, 2);
        var execution = Assert.Single(runtime.Requests, r => r.Task.Stage == DialogueStage.Execute);
        Assert.Contains("计划候选第 2 版", execution.Context[^1].Content);
        Assert.DoesNotContain(execution.Context, message => message.Content.Contains("只给计划席的意见一"));

        await fx.Command("runs.decide", Decision(review, "revise", "只给计划席的意见二"));
        var thirdPlan = await WaitForDecision(fx, DialogueStage.Plan, 3);
        var pending = runtime.Requests.ToArray();
        Assert.Equal(DialogueStage.Plan, pending[^1].Task.Stage);
        Assert.Contains("只给计划席的意见二", pending[^1].Context[^1].Content);
        Assert.Contains("审查指出验收范围不全", pending[^1].Context[^1].Content);
        Assert.Contains("计划候选第 2 版", pending[^1].Context[^1].Content);
        Assert.Single(pending, r => r.Task.Stage == DialogueStage.Execute);
        await fx.Command("runs.decide", Decision(thirdPlan, "accept"));
        await fx.WaitFor(s => s.State.Runs.Single().Status == RunStatus.Completed);
        var dispatched = runtime.Requests.ToArray();
        Assert.Equal([DialogueStage.Plan, DialogueStage.Plan, DialogueStage.Execute, DialogueStage.Review,
            DialogueStage.Plan, DialogueStage.Execute, DialogueStage.Review], dispatched.Select(r => r.Task.Stage));
        Assert.Contains("计划候选第 3 版", dispatched[^2].Context[^1].Content);
        Assert.DoesNotContain(dispatched[^2].Context, message => message.Content.Contains("只给计划席的意见二"));
        Assert.Contains(fx.Store.ReadMessages(group.Id), message => message.Content.Contains("只给计划席的意见二"));
    }

    [Fact]
    public async Task ReviewWithoutPlanSeatCannotSilentlyResendToExecutor()
    {
        var runtime = new RecordingRuntime();
        await using var fx = new EngineFixture(runtime);
        var group = await CreateGroup(fx, [DialogueStage.Execute, DialogueStage.Review]);
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "隔离验证没有计划席的异常路径", InputMode.NewTask));
        var review = await WaitForDecision(fx, DialogueStage.Review, 1);
        var refusal = await Assert.ThrowsAsync<DomainException>(() => fx.Command("runs.decide", Decision(review, "revise", "重拟")));
        Assert.Equal("PlanSeatMissing", refusal.Code);
        Assert.Equal([DialogueStage.Execute, DialogueStage.Review], runtime.Requests.Select(r => r.Task.Stage));
        Assert.Equal(RunStatus.WaitingInput, (await fx.Snapshot()).State.Runs.Single().Status);
    }

    private static async Task<ChatGroup> CreateGroup(EngineFixture fx, DialogueStage[] stages)
    {
        var seats = stages.Select(stage => new DialogueSeat { Name = stage.ToString(), Engine = "demo", Stage = stage }).ToList();
        await fx.Command("groups.save", new GroupRequest("验证计划意见", [], Seats: seats, Source: DialogueSource.Application));
        return (await fx.Snapshot()).State.Groups.Single(group => group.Name == "验证计划意见");
    }

    private static async Task<CollaborationRun> WaitForDecision(EngineFixture fx, DialogueStage stage, int revision)
    {
        var view = await fx.WaitFor(s => s.State.Runs.Any(run => run.Status == RunStatus.WaitingInput && run.InputRevision == revision &&
            run.Tasks.Any(task => task.Id == run.DecisionTaskId && task.Stage == stage)));
        return view.State.Runs.Single();
    }

    private static DecisionRequest Decision(CollaborationRun run, string action, string feedback = "") =>
        new(run.Id, run.DecisionTaskId!, run.Generation, action, Feedback: feedback);

    private sealed class RecordingRuntime : IAgentRuntime
    {
        public ConcurrentQueue<ExecutionRequest> Requests { get; } = new();
        public RuntimeCapabilities Capabilities { get; } = new(true, true, true, "fixture");

        public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services, [EnumeratorCancellation] CancellationToken ct)
        {
            await services.ReserveModelCall(ct);
            Requests.Enqueue(request);
            var text = request.Task.Stage switch
            {
                DialogueStage.Plan => $"计划候选第 {request.Task.Revision} 版，以实际验收为目标。",
                DialogueStage.Review when request.Task.Attempt == 0 => "审查指出验收范围不全\n[REVISE]",
                DialogueStage.Review => "审查实物通过\n[APPROVED]",
                _ => "执行已批准的计划，并提交一份可核对的结果。"
            };
            yield return new("text", text);
            yield return new("done");
        }
    }
}
