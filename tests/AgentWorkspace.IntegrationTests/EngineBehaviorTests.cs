using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Domain.Scheduling;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class EngineBehaviorTests
{
    [Fact] public async Task SixteenMembers_RunInOrderAndRetainAvatarWithLegacyEdit()
    {
        await using var f = new EngineFixture();
        var state = (await f.Snapshot()).State;
        var template = state.Agents.First(a => a.Role == "执行");
        var ids = new List<string>();
        for (int i = 0; i <= ChatGroup.MaxMembers; i++)
        {
            var member = template with { Id = Guid.NewGuid().ToString("N"), Name = $"成员{i + 1}" };
            await f.Command("agents.save", member);
            ids.Add(member.Id);
        }
        var group = state.Groups.Single();
        var request = new GroupRequest("交付组", ids.Take(16).ToList(), group.Id, false, 4);
        await f.Command("groups.save", request);
        await f.Command("groups.save", request with { AvatarIndex = null });
        Assert.Equal(4, f.Store.Load().Groups.Single().AvatarIndex);
        await Assert.ThrowsAsync<DomainException>(() => f.Command("groups.save", request with { MemberIds = ids }));
        await Assert.ThrowsAsync<DomainException>(() => f.Command("groups.save", request with { AvatarIndex = 6 }));
        await f.Command("settings.save", state.Settings with { DefaultLimits = new() { MaxExecutions = 20 } });
        await f.Command("messages.send", new SendMessageRequest(group.Id, "依次交付", InputMode.NewTask));
        var paused = (await f.Snapshot()).State.Runs.Single();
        Assert.True(RunRules.IsWaitingForManualStart(paused));
        Assert.Equal(0, paused.ExecutionCount);
        Assert.Equal(0, paused.ModelRequestCount);
        await f.Command("messages.send", new SendMessageRequest(group.Id, "按交付顺序整理", InputMode.Supplement));
        var revised = (await f.Snapshot()).State.Runs.Single();
        Assert.True(RunRules.IsWaitingForManualStart(revised));
        Assert.Equal(0, revised.ExecutionCount);
        Assert.Contains("按交付顺序整理", revised.Goal);
        await f.Command("runs.control", new RunRequest(paused.Id, "resume"));
        var done = await f.WaitFor(s => s.State.Runs.Single().Status == RunStatus.Completed);
        Assert.Equal(request.MemberIds, done.State.Runs.Single().Tasks.Select(t => t.AgentId));
        Assert.Equal(16, done.State.Runs.Single().ExecutionCount);
    }

    private sealed class ControllableClock(DateTimeOffset initial) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = initial;
        public void Advance(TimeSpan delta) => UtcNow += delta;
    }

    [Fact]
    public async Task ManualStart_MeasuresDurationFromFirstStartAcrossLongWaitSupplementRestartDuplicateStartAndTimeout()
    {
        var clock = new ControllableClock(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        await using var f = new EngineFixture(clock: clock);
        var group = (await f.Snapshot()).State.Groups.Single();
        await f.Command("groups.save", new GroupRequest(group.Name, group.MemberIds, group.Id, AutoCollaborate: false));

        // 1. Submit deferred task, supplement during wait, wait > 15 minutes, restart, and click Start twice.
        await f.Command("messages.send", new SendMessageRequest(group.Id, "第一阶段延迟启动目标", InputMode.NewTask));
        var created = (await f.Snapshot()).State.Runs.Single();
        Assert.Null(created.StartedUtc);

        clock.Advance(TimeSpan.FromMinutes(10));
        await f.Command("messages.send", new SendMessageRequest(group.Id, "补充延迟启动细节", InputMode.Supplement));
        clock.Advance(TimeSpan.FromMinutes(15)); // 25 minutes elapsed > 15-minute default limit
        await f.RestartAsync();

        var firstStartAt = clock.UtcNow;
        await f.Command("runs.control", new RunRequest(created.Id, "resume"));
        clock.Advance(TimeSpan.FromMinutes(2));
        await f.Command("runs.control", new RunRequest(created.Id, "resume")); // duplicate start while running/completed

        var completed = (await f.WaitFor(s => s.State.Runs.Single(r => r.Id == created.Id).Status == RunStatus.Completed))
            .State.Runs.Single(r => r.Id == created.Id);
        Assert.Equal(firstStartAt, completed.StartedUtc);
        Assert.True(completed.ExecutionCount >= 1);

        // 2. Legacy 0.2.60 database record without StartedUtc backdated 20 minutes still starts and dispatches.
        await f.Command("messages.send", new SendMessageRequest(group.Id, "兼容旧库待开始记录", InputMode.NewTask));
        var legacyRun = (await f.Snapshot()).State.Runs.Last();
        await f.RestartAsync(state =>
        {
            var idx = state.Runs.FindIndex(r => r.Id == legacyRun.Id);
            state.Runs[idx] = state.Runs[idx] with { CreatedUtc = clock.UtcNow.AddMinutes(-20), StartedUtc = null };
        });
        var legacyStartAt = clock.UtcNow;
        await f.Command("runs.control", new RunRequest(legacyRun.Id, "resume"));
        var legacyDone = (await f.WaitFor(s => s.State.Runs.Single(r => r.Id == legacyRun.Id).Status == RunStatus.Completed))
            .State.Runs.Single(r => r.Id == legacyRun.Id);
        Assert.Equal(legacyStartAt, legacyDone.StartedUtc);

        // 3. Genuine execution timeout after first manual start still pauses for budget and rejects resume without resetting StartedUtc.
        var timeoutClock = new ControllableClock(new DateTimeOffset(2026, 11, 28, 14, 0, 0, TimeSpan.Zero));
        await using var blocking = new EngineFixture(new BlockingRuntime(), clock: timeoutClock);
        var bGroup = (await blocking.Snapshot()).State.Groups.Single();
        await blocking.Command("groups.save", new GroupRequest(bGroup.Name, bGroup.MemberIds, bGroup.Id, AutoCollaborate: false));
        await blocking.Command("messages.send", new SendMessageRequest(bGroup.Id, "验证真实执行超时", InputMode.NewTask));
        var bRun = (await blocking.Snapshot()).State.Runs.Single();
        timeoutClock.Advance(TimeSpan.FromMinutes(25)); // Wait 25 min before starting
        var actualStart = timeoutClock.UtcNow;
        await blocking.Command("runs.control", new RunRequest(bRun.Id, "resume"));
        await blocking.WaitFor(s => s.State.Runs.Single().ModelRequestCount == 1);

        // Pause after 16 minutes of active execution (>= 15 min limit)
        timeoutClock.Advance(TimeSpan.FromMinutes(16));
        await blocking.Command("runs.control", new RunRequest(bRun.Id, "pause"));
        var timedOut = (await blocking.WaitFor(s => s.State.Runs.Single().Status == RunStatus.Paused)).State.Runs.Single();
        Assert.Equal(actualStart, timedOut.StartedUtc);
        var budgetErr = await Assert.ThrowsAsync<DomainException>(() =>
            blocking.Command("runs.control", new RunRequest(bRun.Id, "resume")));
        Assert.Equal("BudgetExceeded", budgetErr.Code);
        Assert.Equal(actualStart, (await blocking.Snapshot()).State.Runs.Single().StartedUtc);
    }
    [Fact] public async Task NewWorkspaceStartsWithoutGroupAndHomeSnapshotOmitsChat()
    {
        await using var f = new EngineFixture(seedDemoGroup: false);
        var initial = await f.Snapshot();
        Assert.Empty(initial.State.Groups);
        Assert.Empty(initial.Messages);
        Assert.Equal(3, initial.State.Agents.Count);
        await f.Command("groups.save", new GroupRequest("第一组", initial.State.Agents.Select(a => a.Id).ToList()));
        var group = (await f.Snapshot()).State.Groups.Single();
        await f.Command("messages.send", new SendMessageRequest(group.Id, "第一条留言", InputMode.Discussion));
        await f.RestartAsync();
        var home = (WorkspaceSnapshot)await f.Command("workspace.snapshot", new QueryRequest(WorkspaceOnly: true));
        Assert.Equal(group.Id, Assert.Single(home.State.Groups).Id);
        Assert.Empty(home.Messages);
        Assert.Null(home.DesktopApproval);
        Assert.Equal("第一条留言", Assert.Single((await f.Snapshot()).Messages).Content);
    }
    [Fact] public async Task ThreeAgents_ReviewReviseCompleteWithRealArtifacts()
    {
        await using var f = new EngineFixture(); var initial = await f.Snapshot();
        await f.Command("messages.send", new SendMessageRequest(initial.State.Groups[0].Id, "整理实施步骤", InputMode.NewTask));
        var done = await f.WaitFor(s => s.State.Runs.LastOrDefault()?.Status == RunStatus.Completed);
        var run = done.State.Runs.Single(); Assert.Equal(5, run.ExecutionCount); Assert.Equal(5, run.ModelRequestCount);
        Assert.Equal(5, run.Tasks.Count); Assert.Equal(5, done.State.Artifacts.Count);
        Assert.All(run.Tasks, t => Assert.Equal(WorkStatus.Succeeded, t.Status));
        Assert.All(done.State.Artifacts, a => Assert.True(File.Exists(Path.Combine(f.DirectoryPath, "artifacts", a.RelativePath))));
    }
    [Fact] public async Task Discussion_DoesNotCreateRunOrTriggerAnyAgent()
    {
        await using var f = new EngineFixture(); var s = await f.Snapshot();
        await f.Command("messages.send", new SendMessageRequest(s.State.Groups[0].Id, "收到，谢谢", InputMode.Discussion));
        var after = await f.Snapshot(); Assert.Empty(after.State.Runs); Assert.Contains(after.Messages, m => m.Content == "收到，谢谢");
    }
    [Fact] public async Task PureAcknowledgement_DoesNotRestartTaskEvenInDefaultMode()
    {
        await using var f = new EngineFixture(); var state = await f.Snapshot();
        await f.Command("messages.send", new SendMessageRequest(state.State.Groups[0].Id, "收到。", InputMode.NewTask));
        Assert.Empty((await f.Snapshot()).State.Runs);
    }
    [Fact] public async Task DuplicateCommand_IsPersistedOnce()
    {
        await using var f = new EngineFixture(); var s = await f.Snapshot(); var id = Guid.NewGuid().ToString("N");
        var request = new SendMessageRequest(s.State.Groups[0].Id, "幂等消息", InputMode.Discussion);
        for (var i = 0; i < 20; i++) await f.Command("messages.send", request, id);
        Assert.Single((await f.Snapshot()).Messages, m => m.Content == "幂等消息");
    }
    [Fact] public async Task ExecutionBudget_PausesBeforeExceedingLimit()
    {
        await using var f = new EngineFixture(); var s = await f.Snapshot();
        var settings = s.State.Settings with { DefaultLimits = new() { MaxExecutions = 2 } };
        await f.Command("settings.save", settings);
        await f.Command("messages.send", new SendMessageRequest(s.State.Groups[0].Id, "有限执行", InputMode.NewTask));
        var paused = await f.WaitFor(x => x.State.Runs.LastOrDefault()?.Status == RunStatus.Paused);
        Assert.Equal(2, paused.State.Runs.Single().ExecutionCount);
        await Task.Delay(80); Assert.Equal(2, (await f.Snapshot()).State.Runs.Single().ExecutionCount);
    }
    [Fact] public async Task Stop_CancelsInFlightAndPreventsFurtherDispatch()
    {
        await using var f = new EngineFixture(new BlockingRuntime()); var s = await f.Snapshot();
        await f.Command("messages.send", new SendMessageRequest(s.State.Groups[0].Id, "停止测试", InputMode.NewTask));
        var active = await f.WaitFor(x => x.State.Runs.LastOrDefault()?.ModelRequestCount == 1); var run = active.State.Runs.Single();
        await f.Command("runs.control", new RunRequest(run.Id, "stop")); await Task.Delay(100);
        var stopped = (await f.Snapshot()).State.Runs.Single(); Assert.Equal(RunStatus.Stopped, stopped.Status);
        Assert.Equal(1, stopped.ExecutionCount); Assert.All(stopped.Tasks, t => Assert.Equal(WorkStatus.Cancelled, t.Status));
    }
    [Fact] public async Task Pause_TransitionsOnlyAfterCancellationAndKeepsBudget()
    {
        await using var f = new EngineFixture(new BlockingRuntime()); var s = await f.Snapshot();
        await f.Command("messages.send", new SendMessageRequest(s.State.Groups[0].Id, "暂停测试", InputMode.NewTask));
        var running = await f.WaitFor(x => x.State.Runs.LastOrDefault()?.ModelRequestCount == 1);
        await f.Command("runs.control", new RunRequest(running.State.Runs.Single().Id, "pause"));
        var paused = await f.WaitFor(x => x.State.Runs.Single().Status == RunStatus.Paused);
        Assert.Equal(1, paused.State.Runs.Single().ExecutionCount);
        Assert.DoesNotContain(paused.State.Runs.Single().Tasks, t => t.Status == WorkStatus.Running);
    }
    [Fact] public async Task InvalidMessage_DoesNotMutatePersistedState()
    {
        await using var f = new EngineFixture(); var s = await f.Snapshot();
        await Assert.ThrowsAsync<DomainException>(() => f.Command("messages.send", new SendMessageRequest(s.State.Groups[0].Id, " ", InputMode.NewTask)));
        Assert.Empty((await f.Snapshot()).State.Runs);
    }
    [Fact] public async Task SecondRun_RequiresStoppingExistingRun()
    {
        await using var f = new EngineFixture(new BlockingRuntime()); var s = await f.Snapshot(); var group = s.State.Groups[0].Id;
        await f.Command("messages.send", new SendMessageRequest(group, "任务一", InputMode.NewTask));
        var ex = await Assert.ThrowsAsync<DomainException>(() => f.Command("messages.send", new SendMessageRequest(group, "任务二", InputMode.NewTask)));
        Assert.Equal("RunAlreadyActive", ex.Code); Assert.Single((await f.Snapshot()).State.Runs);
    }
    [Fact] public async Task AgentModelConfiguration_IsIndependentAndVersioned()
    {
        await using var f = new EngineFixture(); var s = await f.Snapshot(); var first = s.State.Agents[0];
        await f.Command("agents.save", first with { ModelId = "different-demo-selection" });
        var after = await f.Snapshot(); Assert.Equal(2, after.State.Agents[0].ConfigVersion);
        Assert.Equal("demo", after.State.Agents[1].ModelId);
        var stale = await Assert.ThrowsAsync<DomainException>(() => f.Command("agents.save", first)); Assert.Equal("RevisionConflict", stale.Code);
    }
    [Fact] public async Task Supplement_ChangesGenerationButDoesNotResetBudget()
    {
        await using var f = new EngineFixture(new BlockingRuntime()); var s = await f.Snapshot(); var group = s.State.Groups[0].Id;
        await f.Command("messages.send", new SendMessageRequest(group, "初始目标", InputMode.NewTask));
        await f.WaitFor(x => x.State.Runs.Last().ModelRequestCount == 1);
        await f.Command("messages.send", new SendMessageRequest(group, "新增验收条件", InputMode.Supplement));
        var changed = await f.WaitFor(x => x.State.Runs.Last().ModelRequestCount >= 2);
        var run = changed.State.Runs.Single(); Assert.Equal(2, run.InputRevision); Assert.Equal(2, run.ExecutionCount);
        Assert.Contains("新增验收条件", run.Goal); Assert.Empty(changed.State.Artifacts);
        await f.Command("runs.control", new RunRequest(run.Id, "stop"));
    }
    [Fact] public async Task InvalidSupplement_RollsBackInMemoryMutation()
    {
        await using var f = new EngineFixture(new BlockingRuntime()); var s = await f.Snapshot(); var group = s.State.Groups[0].Id;
        var original = new string('甲', 16000);
        await f.Command("messages.send", new SendMessageRequest(group, original, InputMode.NewTask));
        await Assert.ThrowsAsync<DomainException>(() => f.Command("messages.send", new SendMessageRequest(group, new string('乙', 16000), InputMode.Supplement)));
        var run = (await f.Snapshot()).State.Runs.Single(); Assert.Equal(1, run.InputRevision);
        await f.Command("runs.control", new RunRequest(run.Id, "stop"));
        await f.WaitFor(x => x.State.Runs.Single().Status == RunStatus.Stopped);
        await f.RestartAsync();
        Assert.Equal(original, f.Store.Load().Runs.Single().Goal); // UI projections intentionally bound the displayed goal.
    }

    [Fact]
    public async Task Settings_PersistsIndependentPalettesAndRejectsInvalidColors()
    {
        await using var f = new EngineFixture();
        var settings = (await f.Snapshot()).State.Settings;
        Assert.Equal("WarmDark", settings.Theme);
        Assert.Equal("Graphite", settings.AccentTone);
        var custom = settings with
        {
            IdleColors = ["#224488"],
            RunningColors = ["#FC6019", "#B64267", "#ff9966", "#805533", "#ED9960"]
        };
        await f.Command("settings.save", custom);
        await f.RestartAsync();
        var saved = (await f.Snapshot()).State.Settings;
        Assert.Equal(custom.IdleColors, saved.IdleColors);
        Assert.Equal(custom.RunningColors, saved.RunningColors);
        await Assert.ThrowsAsync<DomainException>(() => f.Command("settings.save", saved with { IdleColors = [] }));
        await Assert.ThrowsAsync<DomainException>(() => f.Command("settings.save", saved with { RunningColors = [.. saved.RunningColors, "#000000"] }));
        await Assert.ThrowsAsync<DomainException>(() => f.Command("settings.save", saved with { IdleColors = ["#FFFZZZ"] }));
    }

    [Fact]
    public async Task Settings_AcceptsPrismThemesAndAccentTonesAndPersistsAcrossRestart()
    {
        await using var f = new EngineFixture();
        var initial = await f.Snapshot();

        var updated = initial.State.Settings with { Theme = "WarmDark", AccentTone = "Iris" };
        await f.Command("settings.save", updated);
        await f.RestartAsync();

        var reloaded = await f.Snapshot();
        Assert.Equal("WarmDark", reloaded.State.Settings.Theme);
        Assert.Equal("Iris", reloaded.State.Settings.AccentTone);

        // Legacy empty AccentTone normalizes to Cobalt
        await f.Command("settings.save", reloaded.State.Settings with { Theme = "Alabaster", AccentTone = "" });
        var normalized = await f.Snapshot();
        Assert.Equal("Alabaster", normalized.State.Settings.Theme);
        Assert.Equal("Cobalt", normalized.State.Settings.AccentTone);

        await Assert.ThrowsAsync<DomainException>(() =>
            f.Command("settings.save", normalized.State.Settings with { AccentTone = "InvalidColor" }));
    }
}
