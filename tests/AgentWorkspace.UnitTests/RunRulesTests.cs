using AgentWorkspace.Domain;
using AgentWorkspace.Domain.Scheduling;
using Xunit;

namespace AgentWorkspace.UnitTests;

public sealed class RunRulesTests
{
    [Fact] public void Graph_RejectsCycle()
    {
        var a = new WorkTask(); var b = new WorkTask(); a.Dependencies = [b.Id]; b.Dependencies = [a.Id];
        Assert.Equal("DependencyCycle", Assert.Throws<DomainException>(() => RunRules.ValidateGraph([a, b])).Code);
    }
    [Fact] public void Graph_RejectsMissingDependency() => Assert.Throws<DomainException>(() => RunRules.ValidateGraph([new() { Dependencies = ["unknown"] }]));
    [Fact] public void Graph_RejectsDuplicateIds()
    { var a = new WorkTask(); Assert.Throws<DomainException>(() => RunRules.ValidateGraph([a, a])); }
    [Fact] public void Graph_AcceptsDiamondAndWaitsForBothParents()
    {
        var a = new WorkTask { Status = WorkStatus.Succeeded }; var b = new WorkTask { Dependencies = [a.Id], Status = WorkStatus.Succeeded };
        var c = new WorkTask { Dependencies = [a.Id] }; var d = new WorkTask { Dependencies = [b.Id, c.Id] };
        var run = new CollaborationRun { Tasks = [a, b, c, d] };
        RunRules.ValidateGraph(run.Tasks); Assert.Equal(c.Id, RunRules.NextReady(run)?.Id);
        c.Status = WorkStatus.Succeeded; Assert.Equal(d.Id, RunRules.NextReady(run)?.Id);
    }
    [Fact] public void Completion_RequiresNonemptyAndAllSuccessful()
    {
        var run = new CollaborationRun(); Assert.False(RunRules.CanComplete(run));
        run.Tasks.Add(new() { Status = WorkStatus.Running }); Assert.False(RunRules.CanComplete(run));
        run.Tasks[0].Status = WorkStatus.Succeeded; Assert.True(RunRules.CanComplete(run));
        run.Tasks.Add(new() { Status = WorkStatus.Failed }); Assert.False(RunRules.CanComplete(run));
    }
    [Fact] public void DispatchKey_SeparatesRecipientRevisionAttempt()
    {
        var key = RunRules.DispatchKey("r", "t", "a", 1, 1);
        Assert.Equal(key, RunRules.DispatchKey("r", "t", "a", 1, 1));
        Assert.NotEqual(key, RunRules.DispatchKey("r", "t", "b", 1, 1));
        Assert.NotEqual(key, RunRules.DispatchKey("r", "t", "a", 2, 1));
        Assert.NotEqual(key, RunRules.DispatchKey("r", "t", "a", 1, 2));
    }
    [Theory] [InlineData(0, 40, 24, 15)] [InlineData(129, 40, 24, 15)] [InlineData(12, 0, 24, 15)] [InlineData(12, 40, -1, 15)] [InlineData(12, 40, 24, 121)]
    public void Limits_RejectInvalidValues(int executions, int requests, int tools, int minutes)
        => Assert.Throws<DomainException>(() => new RunLimits { MaxExecutions = executions, MaxModelRequests = requests, MaxToolCalls = tools, MaxMinutes = minutes }.Validate());
    [Fact] public void Budget_DetectsDeadlineAndExecutionCap()
    {
        var now = DateTimeOffset.UtcNow;
        var run = new CollaborationRun { CreatedUtc = now.AddMinutes(-20) }; Assert.NotNull(RunRules.CheckBudget(run, now));
        run = new() { ExecutionCount = 12 }; Assert.NotNull(RunRules.CheckBudget(run, now));
        run.ExecutionCount = 0; Assert.Null(RunRules.CheckBudget(run, now));
    }

    [Fact] public void Budget_IgnoresWaitBeforeFirstManualStartAndCountsFromStartedUtc()
    {
        var created = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
        var pending = new CollaborationRun
        {
            CreatedUtc = created,
            Status = RunStatus.Paused,
            StatusReason = RunRules.ManualStartReason,
            Tasks = [new WorkTask()]
        };
        Assert.Null(RunRules.CheckBudget(pending, created.AddMinutes(45)));

        var startedAt = created.AddMinutes(45);
        pending.StartedUtc = startedAt;
        pending.Status = RunStatus.Running;
        pending.StatusReason = "";
        Assert.Null(RunRules.CheckBudget(pending, startedAt.AddMinutes(14)));
        Assert.NotNull(RunRules.CheckBudget(pending, startedAt.AddMinutes(15)));
    }

    [Fact] public void NextDefaultGroupName_FollowsCurrentActiveGroupNames()
    {
        Assert.Equal("新的群聊", ChatGroup.NextDefaultName([]));
        Assert.Equal("新的群聊-01", ChatGroup.NextDefaultName(["新的群聊"]));
        Assert.Equal("新的群聊-02", ChatGroup.NextDefaultName(["新的群聊", "新的群聊-01"]));
        Assert.Equal("新的群聊-04", ChatGroup.NextDefaultName(["新的群聊", "新的群聊-01", "新的群聊-02", "新的群聊-03"]));

        // Rename 03 -> max remaining is 02 -> next is still 03
        Assert.Equal("新的群聊-03", ChatGroup.NextDefaultName(["新的群聊", "新的群聊-01", "新的群聊-02", "前端重构"]));

        // Delete or rename 01 or 02 while 03 still exists -> max is 03 -> next is 04
        Assert.Equal("新的群聊-04", ChatGroup.NextDefaultName(["项目A", "新的群聊-02", "新的群聊-03"]));
        Assert.Equal("新的群聊-04", ChatGroup.NextDefaultName(["新的群聊-03"]));
    }
}
