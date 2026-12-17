using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace AgentWorkspace.IntegrationTests;

public sealed class SchedulingAndStorageTests(ITestOutputHelper output)
{
    [Fact]
    public async Task WaitingAgentLeavesGlobalSlotForAnotherGroupAndCanBeStopped()
    {
        var runtime = new HeldRuntime();
        await using var fixture = new EngineFixture(runtime);
        var agents = (await fixture.Snapshot()).State.Agents;
        var first = await CreateGroup("首个任务", agents[0].Id);
        var waiting = await CreateGroup("等待同一 Agent", agents[0].Id);
        var independent = await CreateGroup("另一个 Agent", agents[1].Id);

        await Send(first);
        await runtime.Started(first.Name).Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Send(waiting);
        await Task.Delay(150);
        await Send(independent);
        var startedBeforeRelease = await Task.WhenAny(runtime.Started(independent.Name).Task, Task.Delay(1500)) ==
            runtime.Started(independent.Name).Task;
        output.WriteLine($"Independent agent started with first agent still busy: {startedBeforeRelease}");
        Assert.True(startedBeforeRelease);
        Assert.False(runtime.Started(waiting.Name).Task.IsCompleted);

        var queued = (await fixture.Snapshot()).State.Runs.Single(r => r.GroupId == waiting.Id);
        await fixture.Command("runs.control", new RunRequest(queued.Id, "stop"));
        runtime.Release(first.Name);
        runtime.Release(independent.Name);
        await fixture.WaitFor(s => s.State.Runs.All(r => r.Status is RunStatus.Completed or RunStatus.Stopped));
        Assert.False(runtime.Started(waiting.Name).Task.IsCompleted);
        await Send(waiting);
        await runtime.Started(waiting.Name).Task.WaitAsync(TimeSpan.FromSeconds(3));
        runtime.Release(waiting.Name);
        await fixture.WaitFor(s => s.State.Runs.Last().Status == RunStatus.Completed);

        async Task<ChatGroup> CreateGroup(string name, string agent)
        {
            await fixture.Command("groups.save", new GroupRequest(name, [agent]));
            return (await fixture.Snapshot()).State.Groups.Single(g => g.Name == name);
        }
        Task Send(ChatGroup group) => fixture.Command("messages.send", new SendMessageRequest(group.Id, group.Name, InputMode.NewTask));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(200)]
    [InlineData(1000)]
    public async Task SendingMessagesDoesNotRewriteHistoricalRows(int histories)
    {
        await using var fixture = new EngineFixture();
        var file = Path.Combine(fixture.DirectoryPath, "workspace.db");
        var state = fixture.Store.Load();
        var group = state.Groups[0];
        state.Runs.AddRange(Enumerable.Range(0, histories).Select(i => new CollaborationRun
        {
            GroupId = group.Id, Goal = $"测试历史 {i}", Status = RunStatus.Completed, TraceMarkdown = new string('a', 2048),
            Tasks = [new() { AgentId = group.MemberIds[0], Status = WorkStatus.Succeeded, ExecutionId = Guid.NewGuid().ToString("N"), Attempt = 1 }]
        }));
        fixture.Store.Commit(state);
        using var observer = Open(file);
        using var query = observer.CreateCommand();
        query.CommandText = "CREATE TABLE MutationCount(id INTEGER PRIMARY KEY)";
        query.ExecuteNonQuery();
        foreach (var table in new[] { "Groups", "Runs", "Executions", "Outbox" })
        foreach (var operation in new[] { "INSERT", "UPDATE", "DELETE" })
        {
            query.CommandText = $"CREATE TRIGGER Count{table}{operation} AFTER {operation} ON {table} BEGIN INSERT INTO MutationCount(id) VALUES(NULL); END";
            query.ExecuteNonQuery();
        }
        var times = new List<double>();
        for (int i = 0; i < 12; i++)
        {
            var started = Stopwatch.GetTimestamp();
            state.Revision++;
            fixture.Store.Commit(state, [new ChatMessage { GroupId = group.Id, Content = $"新留言 {i}" }]);
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        times.Sort();
        query.CommandText = "SELECT count(*) FROM MutationCount";
        var rewritten = Convert.ToInt64(query.ExecuteScalar());
        output.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { histories, commits = times.Count,
            rowWrites = rewritten, medianMs = times[times.Count / 2], p95Ms = times[^1] }));
        Assert.Equal(0, rewritten);
        Assert.Equal(histories, fixture.Store.Load().Runs.Count);
        Assert.Contains(fixture.Store.ReadMessages(group.Id), m => m.Content == "新留言 11");
    }

    [Fact]
    public async Task FailedCommitKeepsPriorOrderAndExecutionStatusAndCanRetry()
    {
        await using var fixture = new EngineFixture();
        var file = Path.Combine(fixture.DirectoryPath, "workspace.db");
        var state = fixture.Store.Load();
        var first = state.Groups[0];
        var second = new ChatGroup { Name = "第二组" };
        state.Groups.Add(second);
        var task = new WorkTask { AgentId = first.MemberIds[0], Status = WorkStatus.Running, ExecutionId = "first-execution", Attempt = 1 };
        state.Runs.Add(new CollaborationRun { GroupId = first.Id, Tasks = [task] });
        fixture.Store.Commit(state, commandId: "already-committed");

        state.Groups.Reverse();
        first.Name = "已修改";
        task.ExecutionId = "next-execution";
        task.Attempt++;
        Assert.Throws<SqliteException>(() => fixture.Store.Commit(state,
            [new ChatMessage { GroupId = first.Id, Content = "回滚的留言" }], commandId: "already-committed"));
        var persisted = fixture.Store.Load();
        Assert.Equal([first.Id, second.Id], persisted.Groups.Select(g => g.Id));
        Assert.NotEqual(first.Name, persisted.Groups[0].Name);
        Assert.Equal("first-execution", persisted.Runs[0].Tasks[0].ExecutionId);
        Assert.DoesNotContain(fixture.Store.ReadMessages(first.Id), m => m.Content == "回滚的留言");

        fixture.Store.Commit(state, [new ChatMessage { GroupId = first.Id, Content = "重试的留言" }], commandId: "retry");
        using var reopened = new SqliteWorkspaceStore(file);
        Assert.Equal([second.Id, first.Id], reopened.Load().Groups.Select(g => g.Id));
        Assert.Equal(first.Name, reopened.Load().Groups[1].Name);
        Assert.Equal("next-execution", reopened.Load().Runs[0].Tasks[0].ExecutionId);
        Assert.Contains(reopened.ReadMessages(first.Id), m => m.Content == "重试的留言");
        Assert.True(reopened.WasProcessed("retry"));

        using var observer = Open(file);
        using var command = observer.CreateCommand();
        command.CommandText = "SELECT e.status || '/' || o.state FROM Executions e JOIN Outbox o ON o.executionId=e.id WHERE e.id='first-execution'";
        Assert.Equal("Interrupted/Interrupted", command.ExecuteScalar());
    }

    [Fact]
    public async Task HistoryCursorUsesGroupIndexAndPreservesShortAndActivitySearch()
    {
        await using var fixture = new EngineFixture();
        var state = fixture.Store.Load();
        var own = state.Groups[0].Id;
        const string other = "another-group";
        var time = DateTimeOffset.UtcNow;
        var first = new ChatMessage { Id = "earlier", GroupId = own, Content = "中文查询", CreatedUtc = time };
        var anothers = new ChatMessage { Id = "other", GroupId = other, Content = "中文查询", CreatedUtc = time };
        var last = new ChatMessage
        {
            Id = "later", GroupId = own, Content = "执行", CreatedUtc = time,
            Activity = new(DialogueStage.Execute, "执行中", true, [new("op", "正在处理", "完成", "部署日志")])
        };
        fixture.Store.Commit(state, [first, anothers, last]);
        Assert.Equal(["earlier", "later"], fixture.Store.ReadMessages(own).TakeLast(2).Select(m => m.Id));
        Assert.Equal("earlier", fixture.Store.ReadMessages(own, "later", count: 1).Single().Id);
        Assert.Empty(fixture.Store.ReadMessages(own, "other"));
        Assert.Equal("earlier", fixture.Store.ReadMessages(own, search: "中文").Single().Id);
        Assert.Equal("later", fixture.Store.ReadMessages(own, search: "部署").Single().Id);

        using var observer = Open(Path.Combine(fixture.DirectoryPath, "workspace.db"));
        using var command = observer.CreateCommand();
        command.CommandText = """
            EXPLAIN QUERY PLAN SELECT payload FROM Messages WHERE groupId='group'
            AND rowid < (SELECT rowid FROM Messages WHERE id='later' AND groupId='group')
            ORDER BY rowid DESC LIMIT 50
            """;
        using var plan = command.ExecuteReader();
        var details = new List<string>();
        while (plan.Read()) details.Add(plan.GetString(3));
        Assert.Contains(details, line => line.Contains("IX_Messages_GroupRow", StringComparison.Ordinal) &&
            line.Contains("rowid<?", StringComparison.Ordinal));
        Assert.DoesNotContain(details, line => line.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase));
        output.WriteLine(string.Join(Environment.NewLine, details));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(200)]
    [InlineData(1000)]
    public async Task DiscussionAndAcknowledgementUseLightweightAppendWithZeroRunSerializationsAndPreserveDeduplicationRetryAndOrder(int histories)
    {
        await using var fixture = new EngineFixture();
        var dbFile = Path.Combine(fixture.DirectoryPath, "workspace.db");
        List<string> expectedRunIds = [];
        await fixture.RestartAsync(state =>
        {
            var group = state.Groups[0];
            var runs = Enumerable.Range(0, histories).Select(i => new CollaborationRun
            {
                GroupId = group.Id,
                Goal = $"历史任务 {i}",
                Status = RunStatus.Completed,
                TraceMarkdown = new string('a', 2048),
                Tasks = [new() { AgentId = group.MemberIds[0], Status = WorkStatus.Succeeded, ExecutionId = Guid.NewGuid().ToString("N"), Attempt = 1 }]
            }).ToList();
            state.Runs.AddRange(runs);
            expectedRunIds = state.Runs.Select(r => r.Id).ToList();
        });

        var groupId = (await fixture.Snapshot()).State.Groups[0].Id;
        var initialRevision = (await fixture.Snapshot()).State.Revision;
        var serializationsBefore = fixture.Store.RunSerializations;

        // 1. Send 20 Discussion messages + 1 pure acknowledgement; verify 0 historical run JSON serializations!
        var timings = new List<double>();
        for (int i = 0; i < 23; i++)
        {
            var sw = Stopwatch.GetTimestamp();
            await fixture.Command("messages.send", new SendMessageRequest(groupId, $"轻量留言 {i}", InputMode.Discussion));
            var elapsedMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
            if (i >= 3) timings.Add(elapsedMs);
        }
        await fixture.Command("messages.send", new SendMessageRequest(groupId, "收到。", InputMode.NewTask));
        Assert.Equal(serializationsBefore, fixture.Store.RunSerializations);

        // 2. Command retry deduplication keeps exactly one message.
        var dedupCmdId = "dedup-append-" + Guid.NewGuid().ToString("N");
        await fixture.Command("messages.send", new SendMessageRequest(groupId, "去重留言", InputMode.Discussion), dedupCmdId);
        await fixture.Command("messages.send", new SendMessageRequest(groupId, "去重留言", InputMode.Discussion), dedupCmdId);
        Assert.Single(fixture.Store.ReadMessages(groupId, count: 200), m => m.Content == "去重留言");

        // 3. Failed append transaction rolls back revision & message and succeeds on retry.
        var revBeforeFailure = (await fixture.Snapshot()).State.Revision;
        var retryCmdId = "retry-append-" + Guid.NewGuid().ToString("N");
        using (var observer = Open(dbFile))
        {
            using var cmd = observer.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER fail_message_append BEFORE INSERT ON Messages BEGIN SELECT RAISE(ABORT,'append failure'); END;";
            cmd.ExecuteNonQuery();
        }
        await Assert.ThrowsAnyAsync<Exception>(() =>
            fixture.Command("messages.send", new SendMessageRequest(groupId, "失败后重试留言", InputMode.Discussion), retryCmdId));
        Assert.Equal(revBeforeFailure, (await fixture.Snapshot()).State.Revision);
        Assert.DoesNotContain(fixture.Store.ReadMessages(groupId, count: 200), m => m.Content == "失败后重试留言");

        using (var observer = Open(dbFile))
        {
            using var cmd = observer.CreateCommand();
            cmd.CommandText = "DROP TRIGGER fail_message_append;";
            cmd.ExecuteNonQuery();
        }
        await fixture.Command("messages.send", new SendMessageRequest(groupId, "失败后重试留言", InputMode.Discussion), retryCmdId);
        Assert.Single(fixture.Store.ReadMessages(groupId, count: 200), m => m.Content == "失败后重试留言");
        Assert.Equal(serializationsBefore, fixture.Store.RunSerializations);

        // 4. Subsequent full state commit + DB reopen preserves exact revision, events, command dedup, and historical run order.
        await fixture.Command("groups.save", new GroupRequest("改名验证完整提交", (await fixture.Snapshot()).State.Groups[0].MemberIds, groupId));
        var finalRevision = (await fixture.Snapshot()).State.Revision;
        Assert.True(finalRevision > initialRevision + 25);

        using var reopened = new SqliteWorkspaceStore(dbFile);
        var loaded = reopened.Load();
        Assert.Equal(finalRevision, loaded.Revision);
        Assert.Equal(expectedRunIds, loaded.Runs.Select(r => r.Id));
        Assert.True(reopened.WasProcessed(dedupCmdId));
        Assert.True(reopened.WasProcessed(retryCmdId));

        using (var observer = Open(dbFile))
        {
            using var cmd = observer.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM Events WHERE seq = $seq";
            cmd.Parameters.AddWithValue("$seq", finalRevision);
            Assert.Equal(1L, cmd.ExecuteScalar());
        }

        timings.Sort();
        output.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            histories,
            runSerializationsDuringAppend = fixture.Store.RunSerializations - serializationsBefore,
            medianMs = Math.Round(timings[timings.Count / 2], 2),
            p95Ms = Math.Round(timings[(int)Math.Ceiling(0.95 * timings.Count) - 1], 2)
        }));
    }

    private static SqliteConnection Open(string file)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private sealed class HeldRuntime : IAgentRuntime
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _started = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _releases = new();
        public RuntimeCapabilities Capabilities { get; } = new(true, true, true, "slot test");
        public TaskCompletionSource Started(string goal) => _started.GetOrAdd(goal, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        public void Release(string goal) => ReleaseSource(goal).TrySetResult();
        private TaskCompletionSource ReleaseSource(string goal) => _releases.GetOrAdd(goal, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Started(request.Goal).TrySetResult();
            await ReleaseSource(request.Goal).Task.WaitAsync(ct);
            yield return new("text", "完成测试");
            yield return new("done");
        }
    }
}
