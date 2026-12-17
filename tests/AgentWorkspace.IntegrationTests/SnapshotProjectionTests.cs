using System.Text.Json;
using AgentWorkspace.Application;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using Xunit;

namespace AgentWorkspace.IntegrationTests;
public sealed class SnapshotProjectionTests
{
    [Fact] public async Task RoundCountsFullGroupHistoryAndActivityPagesAreRunScoped()
    {
        await using var fixture = new EngineFixture();
        var state = (await fixture.Snapshot()).State;
        var group = state.Groups.Single();
        for (int i = 0; i < 29; i++) state.Runs.Add(new() { GroupId = i % 2 == 0 ? group.Id : "other" });
        group.ActiveRunId = state.Runs[^1].Id;
        var projected = SnapshotProjection.Create(state, [], [], group.Id, false);
        Assert.Equal(15, projected.CurrentGroupRound);
        Assert.Equal(20, projected.State.Runs.Count);
        var entries = Enumerable.Range(0, 167).Select(i => new RunLogEntry
            { RunId = i % 2 == 0 ? group.ActiveRunId : "other", Category = "工具", Summary = $"事件{i}" }).ToList();
        fixture.Store.Commit(state, [], entries, null);
        var first = (List<RunLogEntry>)await fixture.Command("runs.activity", new ActivityQuery(group.ActiveRunId));
        var next = (List<RunLogEntry>)await fixture.Command("runs.activity", new ActivityQuery(group.ActiveRunId, first[^1].Id));
        Assert.Equal(80, first.Count);
        Assert.Equal(entries.Where(e => e.RunId == group.ActiveRunId).Select(e => e.Id), first.Concat(next).Select(e => e.Id));
    }
    [Fact] public async Task OversizedConfiguration_IsRejectedWithoutBreakingSubsequentSnapshot()
    {
        await using var fixture = new EngineFixture(); var rejected = false;
        for (var index = 0; index < 20; index++)
        {
            try { await fixture.Command("agents.save", new AgentDefinition { Name = "长提示词" + index, SystemPrompt = new string('词', 16000) }); }
            catch (DomainException e) when (e.Code == "ConfigurationTooLarge") { rejected = true; break; }
        }
        Assert.True(rejected);
        var snapshot = await fixture.Snapshot();
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(snapshot, WireJson.Options).Length < 900_000);
    }
    [Fact] public void Snapshot_BoundsFrameWithoutCopyingHistoricalTaskOutput()
    {
        var state = new WorkspaceState();
        for (var i = 0; i < 30; i++) state.Runs.Add(new() { Goal = "测试目标", Tasks = [new() { Result = new string('中', 64000), Status = WorkStatus.Succeeded }] });
        var messages = Enumerable.Range(0, 12).Select(_ => new ChatMessage { Content = new string('文', 32000) }).ToList();
        var projected = SnapshotProjection.Create(state, messages, [], null, false);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(projected, WireJson.Options).Length < 900_000);
        Assert.All(projected.State.Runs.SelectMany(r => r.Tasks), t => Assert.Equal("", t.Result));
        Assert.Equal(64000, state.Runs[0].Tasks[0].Result.Length);
        Assert.True(projected.HasOlderMessages);
    }

    [Fact]
    public async Task RunDetailQuery_ReadsEarliestOf21RunsAnd101ArtifactsPlusOverflowToolArtifactsAndRespectsTrash()
    {
        await using var fixture = new EngineFixture();
        var group = (await fixture.Snapshot()).State.Groups.Single();
        var executor = group.MemberIds[1];
        await fixture.Command("groups.save", new GroupRequest(group.Name, [executor], group.Id));
        await fixture.Command("messages.send", new SendMessageRequest(group.Id, "最早一轮真实交付", InputMode.NewTask));
        var completed = await fixture.WaitFor(s => s.State.Runs.Any(r => r.GroupId == group.Id && r.Status == RunStatus.Completed));
        var earliestRun = completed.State.Runs.Single(r => r.GroupId == group.Id);
        var earliestArtifactId = earliestRun.Tasks.Single().ArtifactId!;

        // Add 20 newer completed runs and 100 newer artifacts (total: 21 runs, 101+ artifacts).
        // Also attach a tool artifact to the 20th newer run before adding 100 more artifacts so its tool artifact falls outside TakeLast(100).
        string recentRunWithOldToolId = "";
        string overflowToolArtifactId = "";
        await fixture.RestartAsync(state =>
        {
            var g = state.Groups.Single(x => x.Id == group.Id);
            var toolArt = new ArtifactRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                RunId = "recent-overflow-run",
                TaskId = "recent-overflow-task",
                Name = "tool-outside-100.txt",
                RelativePath = "synthetic/tool-outside-100.txt"
            };
            overflowToolArtifactId = toolArt.Id;
            state.Artifacts.Add(toolArt);

            for (int n = 0; n < 19; n++)
            {
                var rid = Guid.NewGuid().ToString("N");
                var tid = Guid.NewGuid().ToString("N");
                state.Runs.Add(new CollaborationRun
                {
                    Id = rid,
                    GroupId = group.Id,
                    Goal = $"合成轮次 {n}",
                    Status = RunStatus.Completed,
                    Tasks = [new WorkTask { Id = tid, AgentId = executor, Status = WorkStatus.Succeeded }]
                });
                for (int j = 0; j < 5; j++)
                    state.Artifacts.Add(new ArtifactRecord { Id = Guid.NewGuid().ToString("N"), RunId = rid, TaskId = tid, Name = $"f-{n}-{j}.md" });
            }

            recentRunWithOldToolId = "recent-overflow-run";
            state.Runs.Add(new CollaborationRun
            {
                Id = recentRunWithOldToolId,
                GroupId = group.Id,
                Goal = "最近轮次含百条外工具产物",
                Status = RunStatus.Completed,
                Tasks =
                [
                    new WorkTask
                    {
                        Id = "recent-overflow-task",
                        AgentId = executor,
                        Status = WorkStatus.Succeeded,
                        ToolArtifactIds = [overflowToolArtifactId]
                    }
                ]
            });
            for (int j = 0; j < 6; j++)
                state.Artifacts.Add(new ArtifactRecord { Id = Guid.NewGuid().ToString("N"), RunId = recentRunWithOldToolId, TaskId = "recent-overflow-task", Name = $"tail-{j}.md" });
            g.ActiveRunId = recentRunWithOldToolId;
        });

        var snap = await fixture.Snapshot();
        Assert.Equal(20, snap.State.Runs.Count);
        Assert.Equal(100, snap.State.Artifacts.Count);
        Assert.DoesNotContain(snap.State.Runs, r => r.Id == earliestRun.Id);
        Assert.DoesNotContain(snap.State.Artifacts, a => a.Id == earliestArtifactId);
        Assert.DoesNotContain(snap.State.Artifacts, a => a.Id == overflowToolArtifactId);

        // 1. Earliest run and its artifact are returned by runs.detail and resolvable on disk.
        var earliestDetail = Assert.IsType<RunDetailView>(
            await fixture.Command("runs.detail", new RunDetailRequest(group.Id, earliestRun.Id)));
        Assert.Equal("最早一轮真实交付", earliestDetail.Run.Goal);
        Assert.Contains(earliestDetail.Artifacts, a => a.Id == earliestArtifactId);
        var resolvedPath = Assert.IsType<string>(await fixture.Command("artifacts.resolve", new PathRequest(earliestArtifactId)));
        Assert.True(File.Exists(resolvedPath));

        // 2. Recent run whose tool artifact fell outside the 100-artifact snapshot cap still gets its tool artifact via runs.detail.
        var recentDetail = Assert.IsType<RunDetailView>(
            await fixture.Command("runs.detail", new RunDetailRequest(group.Id, recentRunWithOldToolId)));
        Assert.Contains(recentDetail.Artifacts, a => a.Id == overflowToolArtifactId);

        // 3. Wrong group ID returns null.
        Assert.Null(await fixture.Command("runs.detail", new RunDetailRequest("wrong-group", earliestRun.Id)));

        // 4. Trashed and purged groups return null.
        await fixture.Command("groups.trash", new PathRequest(group.Id));
        Assert.Null(await fixture.Command("runs.detail", new RunDetailRequest(group.Id, earliestRun.Id)));
        await fixture.Command("groups.purge", new GroupPurgeRequest(group.Id, group.Name));
        Assert.Null(await fixture.Command("runs.detail", new RunDetailRequest(group.Id, earliestRun.Id)));
    }
}
