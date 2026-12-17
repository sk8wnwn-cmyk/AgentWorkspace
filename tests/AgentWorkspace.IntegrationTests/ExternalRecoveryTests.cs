using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Runtimes;
using System.Runtime.CompilerServices;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class ExternalRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinueAfterExternalProcessWritesAndDisconnectsDoesNotRepeatWrite(bool legacy)
    {
        await using var fixture = new EngineFixture(new LocalProcessAgentRuntime());
        var marker = Path.Combine(fixture.DirectoryPath, "dispatches.txt");
        var (agent, group) = await ConfigureProcessAsync(fixture, marker);
        await fixture.Command("messages.send", new SendMessageRequest(group.Id, "Write one marker", InputMode.NewTask));
        var interrupted = await fixture.WaitFor(s => s.State.Runs.Any(r => r.GroupId == group.Id && r.Status == RunStatus.Interrupted));
        var first = interrupted.State.Runs.Single(r => r.GroupId == group.Id);
        Assert.Single(File.ReadAllLines(marker));
        Assert.Equal(ExternalDispatchState.PossiblySent, first.Tasks.Single().Dispatch?.State);
        await fixture.RestartAsync(legacy ? state => state.Runs.Single().Tasks.Single().Dispatch = null : null);

        var error = await Record.ExceptionAsync(() => fixture.Command("runs.control", new RunRequest(first.Id, "resume")));
        if (error is null)
            await fixture.WaitFor(s => s.State.Runs.Any(r => r.Id == first.Id && r.Status == RunStatus.Interrupted));
        Assert.Single(File.ReadAllLines(marker));
        Assert.Equal("ExternalOutcomeUnknown", Assert.IsType<DomainException>(error).Code);
        var supplement = await Assert.ThrowsAsync<DomainException>(() => fixture.Command("messages.send",
            new SendMessageRequest(group.Id, "Update goal", InputMode.Supplement)));
        Assert.Equal("ExternalOutcomeUnknown", supplement.Code);
        var held = (await fixture.Snapshot()).State.Runs.Single(r => r.Id == first.Id);
        Assert.Equal(first.ExecutionCount, held.ExecutionCount);
        Assert.Equal(first.ModelRequestCount, held.ModelRequestCount);
        Assert.Equal(first.Tasks.Single().ExecutionId, held.Tasks.Single().ExecutionId);

        await fixture.Command("runs.control", new RunRequest(first.Id, "stop"));
        agent.ExternalArguments.Add("-Complete");
        await fixture.Command("agents.save", agent);
        await fixture.Command("messages.send", new SendMessageRequest(group.Id, "New task after checking output", InputMode.NewTask));
        var finished = await fixture.WaitFor(s => s.State.Runs.Any(r => r.Id != first.Id && r.GroupId == group.Id && r.Status == RunStatus.Completed));
        var second = finished.State.Runs.Single(r => r.Id != first.Id && r.GroupId == group.Id);
        Assert.Equal(new[] { first.Tasks.Single().ExecutionId, second.Tasks.Single().ExecutionId }, File.ReadAllLines(marker));
    }

    [Fact]
    public async Task ContinueCanDispatchAfterPreflightFailureWithoutResettingBudget()
    {
        await using var fixture = new EngineFixture(new LocalProcessAgentRuntime());
        var marker = Path.Combine(fixture.DirectoryPath, "dispatches.txt");
        var (agent, group) = await ConfigureProcessAsync(fixture, marker);
        var valid = agent.ExternalArguments.Append("-Complete").ToList();
        agent.ExternalArguments.AddRange(Enumerable.Repeat("unused", 65));
        await fixture.Command("agents.save", agent);
        await fixture.Command("messages.send", new SendMessageRequest(group.Id, "Validate safe preflight retry", InputMode.NewTask));
        var result = await fixture.WaitFor(s => s.State.Runs.Any(r => r.GroupId == group.Id && r.Status == RunStatus.Interrupted));
        var run = result.State.Runs.Single();
        Assert.Equal(ExternalDispatchState.Prepared, run.Tasks.Single().Dispatch?.State);
        Assert.False(File.Exists(marker));

        await fixture.RestartAsync();
        agent = (await fixture.Snapshot()).State.Agents.Single(a => a.Id == agent.Id);
        agent.ExternalArguments = valid;
        await fixture.Command("agents.save", agent);
        await fixture.Command("runs.control", new RunRequest(run.Id, "resume"));
        var finished = (await fixture.WaitFor(s => s.State.Runs.Single().Status == RunStatus.Completed)).State.Runs.Single();
        Assert.Equal(2, finished.ExecutionCount);
        Assert.Equal(2, finished.ModelRequestCount);
        Assert.NotEqual(run.Tasks.Single().ExecutionId, Assert.Single(File.ReadAllLines(marker)));
        Assert.Equal(ExternalDispatchState.Confirmed, finished.Tasks.Single().Dispatch?.State);
    }

    [Fact]
    public async Task OriginalResultCanBeReadAtBudgetLimitWithoutNewExecution()
    {
        var runtime = new RecoverableRuntime();
        await using var fixture = new EngineFixture(runtime);
        var seat = new DialogueSeat { Name = "Recoverable seat", Engine = "dsh", Stage = DialogueStage.Execute };
        await fixture.Command("groups.save", new GroupRequest("read original turn", [], Seats: [seat],
            Workspace: fixture.DirectoryPath, Source: DialogueSource.External));
        var group = (await fixture.Snapshot()).State.Groups.Single(g => g.Name == "read original turn");
        await fixture.Command("messages.send", new SendMessageRequest(group.Id, "Read only the original result", InputMode.NewTask));
        var before = (await fixture.WaitFor(s => s.State.Runs.SingleOrDefault()?.Status == RunStatus.Interrupted)).State.Runs.Single();
        var originalId = Assert.Single(before.Tasks).ExecutionId!;
        await fixture.RestartAsync(state =>
        {
            var run = state.Runs.Single();
            run.Limits.MaxExecutions = 1;
            run.Limits.MaxModelRequests = 1;
            run.Status = RunStatus.Running;
            run.Tasks.Single().Status = WorkStatus.Running;
        });
        await fixture.Command("runs.control", new RunRequest(before.Id, "resume"));
        await fixture.WaitFor(s => s.State.Runs.Single().Status == RunStatus.Interrupted);
        Assert.Equal(1, runtime.Lookups);
        Assert.Equal(originalId, runtime.OriginalExecutionId);
        Assert.Single(File.ReadAllLines(Path.Combine(fixture.DirectoryPath, "effect.txt")));

        File.WriteAllText(Path.Combine(fixture.DirectoryPath, "recovered.txt"), "Original verified test delivery");
        await fixture.Command("runs.control", new RunRequest(before.Id, "resume"));
        var after = (await fixture.WaitFor(s => s.State.Runs.Single().Status == RunStatus.Completed)).State.Runs.Single();
        Assert.Equal(originalId, after.Tasks.Single().ExecutionId);
        Assert.Equal(ExternalDispatchState.Confirmed, after.Tasks.Single().Dispatch?.State);
        Assert.Equal(before.Tasks.Single().Dispatch?.Generation, after.Tasks.Single().Dispatch?.Generation);
        Assert.Equal(before.ExecutionCount, after.ExecutionCount);
        Assert.Equal(before.ModelRequestCount, after.ModelRequestCount);
        Assert.Equal(2, runtime.Lookups);
        Assert.Single(File.ReadAllLines(Path.Combine(fixture.DirectoryPath, "effect.txt")));
        var delivery = fixture.Store.ReadMessage(group.Id, originalId);
        Assert.NotNull(delivery?.Activity);
        Assert.Equal("已交付", delivery.Activity.Status);
        Assert.False(delivery.Activity.Active);
    }

    [Fact]
    public async Task AStoppedGenerationCannotMarkTheStartOfAnExternalWrite()
    {
        var runtime = new StaleDispatchRuntime();
        await using var fixture = new EngineFixture(runtime);
        var seat = new DialogueSeat { Name = "Blocked seat", Engine = "codex", Stage = DialogueStage.Execute };
        await fixture.Command("groups.save", new GroupRequest("stop before dispatch", [], Seats: [seat],
            Workspace: fixture.DirectoryPath, Source: DialogueSource.External));
        var group = (await fixture.Snapshot()).State.Groups.Single(g => g.Name == "stop before dispatch");
        await fixture.Command("messages.send", new SendMessageRequest(group.Id, "Stop during preflight", InputMode.NewTask));
        var runId = await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Stop first, then let the obsolete invocation try to commit the send boundary.
        var run = (await fixture.Snapshot()).State.Runs.Single();
        Assert.Equal(runId, run.Tasks.Single().ExecutionId);
        await fixture.Command("runs.control", new RunRequest(run.Id, "stop"));
        runtime.Release.TrySetResult();
        Assert.False(await runtime.Allowed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(RunStatus.Stopped, (await fixture.Snapshot()).State.Runs.Single().Status);
        Assert.False(File.Exists(Path.Combine(fixture.DirectoryPath, "stale-effect.txt")));
    }

    [Fact]
    public async Task LegacyExternalSeatSessionRecordStillBlocksBlindRedispatch()
    {
        await using var fixture = new EngineFixture();
        var seat = new DialogueSeat { Name = "Codex seat", Engine = "codex", Stage = DialogueStage.Execute, Permission = "workspace-write" };
        await fixture.Command("groups.save", new GroupRequest("legacy external seat", [], Seats: [seat],
            Workspace: fixture.DirectoryPath, Source: DialogueSource.External));
        var group = (await fixture.Snapshot()).State.Groups.Single(g => g.Name == "legacy external seat");
        var runId = Guid.NewGuid().ToString("N");
        var executionId = Guid.NewGuid().ToString("N");
        await fixture.RestartAsync(state =>
        {
            var savedGroup = state.Groups.Single(g => g.Id == group.Id);
            var run = new CollaborationRun
            {
                Id = runId,
                GroupId = group.Id,
                Goal = "Legacy external turn",
                Status = RunStatus.Interrupted,
                ExecutionCount = 1,
                ModelRequestCount = 1,
                Tasks =
                [
                    new WorkTask
                    {
                        Title = "执行与交付",
                        AgentId = seat.Id,
                        Stage = DialogueStage.Execute,
                        Status = WorkStatus.Interrupted,
                        ExecutionId = executionId,
                        SessionEngine = "codex",
                        EngineSessionId = Guid.NewGuid().ToString("D"),
                        ExecutionRuntime = null,
                        Dispatch = null,
                        Attempt = 1,
                        InputRevision = 1
                    }
                ]
            };
            savedGroup.ActiveRunId = run.Id;
            state.Runs.Add(run);
        });

        var err = await Assert.ThrowsAsync<DomainException>(() => fixture.Command("runs.control", new RunRequest(runId, "resume")));
        Assert.Equal("ExternalOutcomeUnknown", err.Code);
        var held = (await fixture.Snapshot()).State.Runs.Single(r => r.Id == runId);
        Assert.Equal(1, held.ExecutionCount);
        Assert.Equal(1, held.ModelRequestCount);
        Assert.Equal(executionId, held.Tasks.Single().ExecutionId);
    }

    private static async Task<(AgentDefinition, ChatGroup)> ConfigureProcessAsync(EngineFixture fixture, string marker)
    {
        var script = Path.Combine(fixture.DirectoryPath, "fake-agent.ps1");
        File.WriteAllText(script, """
            param([string] $Marker, [switch] $Complete)
            $ErrorActionPreference = 'Stop'
            $request = [Console]::ReadLine() | ConvertFrom-Json
            [IO.File]::AppendAllText($Marker, $request.executionId + [Environment]::NewLine)
            if (!$Complete) { exit 23 }
            [Console]::WriteLine('{"kind":"text","text":"isolated delivery"}')
            [Console]::WriteLine('{"kind":"done"}')
            """);
        var agent = new AgentDefinition
        {
            Name = "Isolated external worker",
            Runtime = RuntimeKind.LocalProcess,
            WorkspacePath = fixture.DirectoryPath,
            ExternalCommand = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell/v1.0/powershell.exe"),
            ExternalArguments = ["-NoProfile", "-NonInteractive", "-File", script, marker]
        };
        await fixture.Command("agents.save", agent);
        await fixture.Command("groups.save", new GroupRequest("external recovery", [agent.Id]));
        return (agent, (await fixture.Snapshot()).State.Groups.Single(g => g.Name == "external recovery"));
    }

    private sealed class RecoverableRuntime : IAgentRuntime, IExternalTurnRecovery
    {
        private readonly string _session = Guid.NewGuid().ToString("D");
        public int Lookups { get; private set; }
        public string? OriginalExecutionId { get; private set; }
        public RuntimeCapabilities Capabilities { get; } = new(false, true, true, "Test", TracksExternalDispatch: true);

        public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
            [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new("session", _session);
            await services.ReserveModelCall(ct);
            await services.MarkExternalDispatch!(ct);
            await File.AppendAllTextAsync(Path.Combine(request.Agent.WorkspacePath, "effect.txt"), request.ExecutionId + Environment.NewLine, ct);
            throw new IOException("Test disconnect after write");
        }

        public async Task<string?> ReadOriginalResultAsync(ExecutionRequest request, CancellationToken ct)
        {
            Lookups++;
            OriginalExecutionId = request.ExecutionId;
            Assert.Equal(_session, request.Task.EngineSessionId);
            var path = Path.Combine(request.Agent.WorkspacePath, "recovered.txt");
            return File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
        }
    }

    [Fact]
    public async Task ExplicitRetryResetsOnlyInterruptedExternalTaskWithBumpedRevision()
    {
        await using var fixture = new EngineFixture(new LocalProcessAgentRuntime());
        var marker = Path.Combine(fixture.DirectoryPath, "dispatches.txt");
        var (agent, group) = await ConfigureProcessAsync(fixture, marker);
        await fixture.Command("messages.send", new SendMessageRequest(group.Id, "Interrupted step retry", InputMode.NewTask));
        var interrupted = (await fixture.WaitFor(s => s.State.Runs.Single().Status == RunStatus.Interrupted)).State.Runs.Single();
        var originalRevision = interrupted.Tasks.Single().Revision;
        Assert.Equal(ExternalDispatchState.PossiblySent, interrupted.Tasks.Single().Dispatch?.State);

        var resumeErr = await Assert.ThrowsAsync<DomainException>(() => fixture.Command("runs.control", new RunRequest(interrupted.Id, "resume")));
        Assert.Equal("ExternalOutcomeUnknown", resumeErr.Code);

        agent.ExternalArguments.Add("-Complete");
        await fixture.Command("agents.save", agent);
        await fixture.Command("runs.control", new RunRequest(interrupted.Id, "retry"));
        var completed = (await fixture.WaitFor(s => s.State.Runs.Single().Status == RunStatus.Completed)).State.Runs.Single();
        Assert.Equal(originalRevision + 1, completed.Tasks.Single().Revision);
        Assert.Equal(ExternalDispatchState.Confirmed, completed.Tasks.Single().Dispatch?.State);
        Assert.Equal(2, File.ReadAllLines(marker).Length);
    }

    private sealed class StaleDispatchRuntime : IAgentRuntime
    {
        public TaskCompletionSource<string> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Allowed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public RuntimeCapabilities Capabilities { get; } = new(false, true, true, "Test", TracksExternalDispatch: true);

        public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Started.TrySetResult(request.ExecutionId);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                await services.MarkExternalDispatch!(CancellationToken.None);
                File.WriteAllText(Path.Combine(request.Agent.WorkspacePath, "stale-effect.txt"), "unexpected");
                Allowed.TrySetResult(true);
            }
            catch (OperationCanceledException) { Allowed.TrySetResult(false); }
            yield break;
        }
    }
}
