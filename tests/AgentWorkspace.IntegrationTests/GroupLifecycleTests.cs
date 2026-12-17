using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class GroupLifecycleTests
{
    [Fact]
    public async Task WorkspaceMessageSearchFindsVisibleGroupsAndExcludesArchivedAndTrashed()
    {
        await using var fx = new EngineFixture();
        var first = (await fx.Snapshot()).State.Groups.Single();
        await fx.Command("groups.save", new GroupRequest("另一个搜索群", first.MemberIds));
        var second = (await fx.Snapshot()).State.Groups.Single(g => g.Id != first.Id);
        await fx.Command("messages.send", new SendMessageRequest(first.Id, "搜索项目 A", InputMode.Discussion));
        await fx.Command("messages.send", new SendMessageRequest(second.Id, "搜索项目 B", InputMode.Discussion));
        async Task<string[]> Search() => Assert.IsType<List<ChatMessage>>(
            await fx.Command("messages.searchWorkspace", new QueryRequest(Search: " 搜索项目 ")))
            .Select(message => message.GroupId).ToArray();

        Assert.Equal([second.Id, first.Id], await Search());
        await fx.Command("groups.archive", new PathRequest(first.Id));
        Assert.Equal([second.Id], await Search());
        await fx.Command("groups.trash", new PathRequest(second.Id));
        Assert.Empty(await Search());
        await fx.Command("groups.restore", new PathRequest(second.Id));
        Assert.Equal([second.Id], await Search());
    }

    [Fact]
    public async Task OnlyTrashedGroupCanBePurgedAndBlockedFilesRemainQueued()
    {
        await using var fx = new EngineFixture();
        var other = (await fx.Snapshot()).State.Groups.Single();
        await fx.Command("messages.send", new SendMessageRequest(other.Id, "保留其他群的留言", InputMode.Discussion));
        var external = Path.Combine(fx.DirectoryPath, "shared");
        Directory.CreateDirectory(external);
        var delivery = Path.Combine(external, "keep.txt");
        File.WriteAllText(delivery, "独立保存的文件");
        var seat = new DialogueSeat { Name = "执行席", Engine = "demo", Stage = DialogueStage.Execute };
        await fx.Command("groups.save", new GroupRequest("待清理群", [], Seats: [seat], Workspace: external, Source: DialogueSource.Application));
        var group = (await fx.Snapshot()).State.Groups.Single(g => g.Name == "待清理群");
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "测试群管理和产物清理", InputMode.NewTask));
        var completed = await fx.WaitFor(s => s.State.Runs.Any(r => r.GroupId == group.Id && r.Status == RunStatus.Completed));
        var run = completed.State.Runs.Single(r => r.GroupId == group.Id);
        var mirror = Path.Combine(external, ".agent-workspace", $"workflow-trace-{run.Id[..8]}.md");
        Assert.True(File.Exists(mirror));
        var artifact = completed.State.Artifacts.First(a => a.RunId == run.Id);
        var owned = Assert.IsType<string>(await fx.Command("artifacts.resolve", new PathRequest(artifact.Id)));
        var logs = fx.Store.ReadActivity(new ActivityQuery(run.Id));
        Assert.NotEmpty(logs);
        Assert.NotEmpty(fx.Store.ReadDialogue(new DialogueQuery(group.Id, seat.Id)));
        var journal = Path.Combine(fx.DirectoryPath, "dsh-acp-dispatch", $"{run.Tasks[0].Id}-1-1.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        File.WriteAllText(journal, "dispatch fixture");
        var unrelatedJournal = Path.Combine(Path.GetDirectoryName(journal)!, $"{Guid.NewGuid():N}-1-1.txt");
        File.WriteAllText(unrelatedJournal, "other dispatch");

        await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.purge", new GroupPurgeRequest(group.Id, group.Name)));
        await HideAfterIdle(fx, "groups.archive", group.Id);
        Assert.True(fx.Store.Load().Groups.Single(g => g.Id == group.Id).Archived);
        Assert.False(fx.Store.Load().Groups.Single(g => g.Id == group.Id).IsTrashed);
        await fx.Command("groups.trash", new PathRequest(group.Id));
        var hidden = await fx.Snapshot();
        Assert.True(hidden.State.Groups.Single(g => g.Id == group.Id).IsTrashed);
        Assert.DoesNotContain(hidden.State.Runs, r => r.Id == run.Id);
        Assert.DoesNotContain(hidden.State.Artifacts, a => a.RunId == run.Id);
        Assert.Empty(Assert.IsType<List<ChatMessage>>(await fx.Command("messages.list", new QueryRequest(group.Id))));
        Assert.NotEmpty(fx.Store.ReadMessages(group.Id));
        Assert.True(File.Exists(owned));
        var locations = Assert.IsType<GroupStorageIndex>(await fx.Command("groups.storage", new PathRequest(group.Id)));
        Assert.Equal([run.Id], locations.RunIds);
        Assert.Equal([external], locations.Workspaces);
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.purge", new GroupPurgeRequest(group.Id, "错误群名")));
        await fx.Command("groups.restore", new PathRequest(group.Id));
        Assert.False((await fx.Snapshot()).State.Groups.Single(g => g.Id == group.Id).Archived);
        Assert.Equal(owned, await fx.Command("artifacts.resolve", new PathRequest(artifact.Id)));
        Assert.NotEmpty(Assert.IsType<List<ChatMessage>>(await fx.Command("messages.list", new QueryRequest(group.Id))));
        await fx.Command("groups.trash", new PathRequest(group.Id));

        using (var heldFile = File.Open(owned, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await fx.Command("groups.purge", new GroupPurgeRequest(group.Id, group.Name));
            var pending = await fx.Snapshot();
            Assert.Equal(1, pending.PendingGroupFileCleanup);
            Assert.DoesNotContain(pending.State.Groups, g => g.Id == group.Id);
            Assert.True(File.Exists(owned));
        }
        await fx.Command("groups.retryCleanup", new { });
        Assert.Equal(0, (await fx.Snapshot()).PendingGroupFileCleanup);
        Assert.False(Directory.Exists(Path.Combine(fx.DirectoryPath, "artifacts", run.Id)));
        Assert.False(File.Exists(journal));
        Assert.True(File.Exists(unrelatedJournal));
        Assert.Equal("独立保存的文件", File.ReadAllText(delivery));
        Assert.False(File.Exists(mirror));
        Assert.Empty(fx.Store.ReadMessages(group.Id));
        Assert.Empty(fx.Store.ReadDialogue(new DialogueQuery(group.Id, seat.Id)));
        Assert.Empty(fx.Store.ReadActivity(new ActivityQuery(run.Id)));
        var remaining = fx.Store.Load();
        Assert.DoesNotContain(remaining.Agents, a => a.SeatGroupId == group.Id);
        Assert.Equal(other.MemberIds, remaining.Groups.Single().MemberIds);
        Assert.Contains(fx.Store.ReadMessages(other.Id), m => m.Content == "保留其他群的留言");

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(fx.DirectoryPath, "workspace.db"), Pooling = false
        }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT (SELECT count(*) FROM Executions)+(SELECT count(*) FROM Outbox)";
        Assert.Equal(0L, query.ExecuteScalar());
    }

    [Fact]
    public async Task DrawerDeletesOnlySelectedPathsAndPurgeRetriesExclusiveSessionsAcrossRestart()
    {
        await using var fx = new EngineFixture();
        var projects = Path.Combine(AppContext.BaseDirectory, $"group-file-test-{Guid.NewGuid():N}");
        var ownProject = Directory.CreateDirectory(Path.Combine(projects, "独立项目")).FullName;
        var sharedProject = Directory.CreateDirectory(Path.Combine(projects, "共用项目")).FullName;
        var otherProject = Directory.CreateDirectory(Path.Combine(sharedProject, "另一个群")).FullName;
        var ours = new ChatGroup { Name = "待清理会话", Workspace = ownProject };
        var ownCodex = Guid.NewGuid().ToString("D");
        var sharedCodex = Guid.NewGuid().ToString("D");
        var automaticDsh = Guid.NewGuid().ToString("D");
        var linkedDsh = Guid.NewGuid().ToString("D");
        var codexDir = Directory.CreateDirectory(Path.Combine(fx.DirectoryPath, "codex-test", "sessions", "2026", "11", "25")).FullName;
        var codex = Path.Combine(codexDir, $"rollout-test-{ownCodex}.jsonl");
        var shared = Path.Combine(codexDir, $"rollout-test-{sharedCodex}.jsonl");
        string DshDirectory(string id) => Directory.CreateDirectory(Path.Combine(fx.DirectoryPath, "dsh-test", "sessions",
            "--D-~8B-tests-workspace", $"session-{id}")).FullName;
        var dsh = DshDirectory(automaticDsh);
        var linked = DshDirectory(linkedDsh);
        File.WriteAllText(Path.Combine(ownProject, "result.txt"), "project output");
        File.WriteAllText(Path.Combine(sharedProject, "keep.txt"), "shared project data");
        File.WriteAllText(codex, "exclusive codex session");
        File.WriteAllText(shared, "shared codex session");
        foreach (var dir in new[] { dsh, linked }) File.WriteAllText(Path.Combine(dir, "session.v4.jsonl.zstd"), "session file fixture");
        File.WriteAllText(Path.Combine(dsh, "sidecar.json"), "also belongs to this session");

        try
        {
            await fx.RestartAsync(state =>
            {
                var other = state.Groups.Single();
                other.Workspace = otherProject;
                state.Groups.Add(ours);
                state.Runs.Add(new CollaborationRun { GroupId = other.Id, Status = RunStatus.Completed,
                    Tasks = [new() { SessionEngine = "codex", EngineSessionId = sharedCodex }] });
                state.Runs.Add(new CollaborationRun { GroupId = ours.Id, Status = RunStatus.Completed, Tasks =
                [
                    new() { SessionEngine = "codex", EngineSessionId = ownCodex, ExecutionWorkspace = ownProject },
                    new() { SessionEngine = "codex", EngineSessionId = sharedCodex, ExecutionWorkspace = sharedProject },
                    new() { SessionEngine = "dsh", EngineSessionId = automaticDsh },
                    new() { SessionEngine = "dsh-desktop", EngineSessionId = linkedDsh }
                ] });
            });
            var request = new GroupFileDeleteRequest(ours.Id, ownProject);
            await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.deleteFile", request));
            await fx.Command("groups.trash", new PathRequest(ours.Id));
            var locations = Assert.IsType<StorageLocation[]>(await fx.Command("groups.locations", new PathRequest(ours.Id)));
            Assert.True(Assert.Single(locations, l => l.Path == ownProject).CanDelete);
            Assert.True(Assert.Single(locations, l => l.Path == dsh).CanDelete);
            Assert.False(Assert.Single(locations, l => l.Path == sharedProject).CanDelete);
            Assert.False(Assert.Single(locations, l => l.Path == shared).CanDelete);
            foreach (var path in new[] { sharedProject, shared, projects })
                await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.deleteFile", new GroupFileDeleteRequest(ours.Id, path)));

            await fx.Command("groups.deleteFile", request);
            Assert.False(Directory.Exists(ownProject));
            Assert.True(File.Exists(codex));
            Assert.True(Directory.Exists(dsh));
            using (File.Open(codex, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await fx.Command("groups.purge", new GroupPurgeRequest(ours.Id, ours.Name));
                Assert.Equal(1, (await fx.Snapshot()).PendingGroupFileCleanup);
                Assert.False(Directory.Exists(dsh));
                Assert.True(File.Exists(codex));
            }
            await fx.RestartAsync();
            Assert.Equal(0, (await fx.Snapshot()).PendingGroupFileCleanup);
            Assert.DoesNotContain(fx.Store.Load().Groups, g => g.Id == ours.Id);
            Assert.False(File.Exists(codex));
            Assert.True(File.Exists(shared));
            Assert.True(Directory.Exists(linked));
            Assert.True(File.Exists(Path.Combine(sharedProject, "keep.txt")));
        }
        finally { Directory.Delete(projects, recursive: true); }
    }

    [Fact]
    public async Task RunningGroupMustSettleBeforeTrashingAndCannotResumeUntilRestored()
    {
        await using var fx = new EngineFixture(new BlockingRuntime());
        var group = (await fx.Snapshot()).State.Groups.Single();
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "验证群回收站的执行保护", InputMode.NewTask));
        var snapshot = await fx.WaitFor(s => s.State.Runs.Any(r => r.Tasks.Any(t => t.Status == WorkStatus.Running)));
        var run = snapshot.State.Runs.Single();
        var busy = await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.trash", new PathRequest(group.Id)));
        Assert.Equal("GroupBusy", busy.Code);
        var clearBusy = await Assert.ThrowsAsync<DomainException>(() => fx.Command("storage.clearData", new StorageClearRequest(true)));
        Assert.Equal("WorkspaceBusy", clearBusy.Code);
        await fx.Command("runs.control", new RunRequest(run.Id, "pause"));
        await fx.WaitFor(s => s.State.Runs.Any(r => r.Id == run.Id && r.Status == RunStatus.Paused));
        await HideAfterIdle(fx, "groups.trash", group.Id);
        var hidden = await Assert.ThrowsAsync<DomainException>(() => fx.Command("runs.control", new RunRequest(run.Id, "resume")));
        Assert.Equal("GroupHidden", hidden.Code);
        await fx.Command("groups.restore", new PathRequest(group.Id));
        Assert.Equal(RunStatus.Paused, (await fx.Snapshot()).State.Runs.Single().Status);
    }

    [Fact]
    public async Task ClearDataDeletesAllGroupHistoryAndKeepsSharedFilesAndConfiguration()
    {
        await using var fx = new EngineFixture();
        var original = await fx.Snapshot();
        var shared = Directory.CreateDirectory(Path.Combine(fx.DirectoryPath, "shared")).FullName;
        var userFile = Path.Combine(shared, "keep.txt");
        File.WriteAllText(userFile, "keep");
        var seat = new DialogueSeat { Name = "执行席", Engine = "demo", Stage = DialogueStage.Execute };
        await fx.Command("groups.save", new GroupRequest("活动群", [], Seats: [seat], Workspace: shared, Source: DialogueSource.Application));
        var group = (await fx.Snapshot()).State.Groups.Single(g => g.Name == "活动群");
        await fx.Command("messages.send", new SendMessageRequest(group.Id, "创建待清理产物", InputMode.NewTask));
        var completed = await fx.WaitFor(s => s.State.Runs.Any(r => r.GroupId == group.Id && r.Status == RunStatus.Completed));
        var run = completed.State.Runs.Single(r => r.GroupId == group.Id);
        await HideAfterIdle(fx, "groups.trash", original.State.Groups[0].Id);
        var untracked = Directory.CreateDirectory(Path.Combine(fx.DirectoryPath, "artifacts", Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(untracked, "abandoned.tmp"), "orphan artifact");
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("storage.clearData", new StorageClearRequest(false)));
        Assert.Equal(2, fx.Store.Load().Groups.Count);

        var commandId = Guid.NewGuid().ToString("N");
        var cleared = Assert.IsType<StorageCleanupResult>(await fx.Command("storage.clearData", new StorageClearRequest(true), commandId));
        Assert.Equal(0, cleared.PendingGroups);
        Assert.True(cleared.DatabaseCompacted);
        var state = fx.Store.Load();
        Assert.Empty(state.Groups);
        Assert.Empty(state.Runs);
        Assert.Empty(state.Artifacts);
        Assert.Equal(original.State.Agents.Select(a => a.Id), state.Agents.Select(a => a.Id));
        Assert.Equal(original.State.Providers.Select(p => p.Id), state.Providers.Select(p => p.Id));
        Assert.Empty(fx.Store.ReadDialogue(new DialogueQuery(group.Id, seat.Id)));
        Assert.Empty(fx.Store.ReadMessages(original.State.Groups[0].Id));
        Assert.False(Directory.Exists(Path.Combine(fx.DirectoryPath, "artifacts", run.Id)));
        Assert.False(Directory.Exists(untracked));
        Assert.Equal("keep", File.ReadAllText(userFile));

        await fx.Command("groups.save", new GroupRequest("清理后新建", original.State.Groups[0].MemberIds));
        await fx.Command("storage.clearData", new StorageClearRequest(true), commandId);
        Assert.Equal("清理后新建", fx.Store.Load().Groups.Single().Name);
    }

    private static async Task HideAfterIdle(EngineFixture fx, string method, string groupId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (true)
        {
            try { await fx.Command(method, new PathRequest(groupId)); return; }
            catch (DomainException ex) when (ex.Code == "GroupBusy") { await Task.Delay(20, timeout.Token); }
        }
    }
}
