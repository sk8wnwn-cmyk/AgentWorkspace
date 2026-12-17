using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Application;

public sealed partial class WorkspaceEngine
{
    private ChatGroup FindGroup(string id) => _state.Groups.FirstOrDefault(g => g.Id == id)
        ?? throw new DomainException("GroupMissing", "群组不存在。");

    private ChatGroup RequireVisibleGroup(string id)
    {
        var group = FindGroup(id);
        Require(!group.Archived && !group.IsTrashed, "请先恢复群组再继续操作。", "GroupHidden");
        return group;
    }

    private void RequireGroupIdle(string groupId)
    {
        Require(!_state.Runs.Any(r => r.GroupId == groupId &&
            (r.Status is RunStatus.Running or RunStatus.Pausing or RunStatus.Stopping ||
             r.DesktopApprovalSinceUtc.HasValue || _activeLoops.ContainsKey(r.Id))),
            "请先结束或暂停该群正在执行的任务，并等待后台退出。", "GroupBusy");
    }

    private void ArchiveGroup(string id)
    {
        var group = FindGroup(id);
        Require(!group.IsTrashed, "群组已在回收站。");
        RequireGroupIdle(id);
        group.Archived = true;
    }

    private void TrashGroup(string id)
    {
        var group = FindGroup(id);
        RequireGroupIdle(id);
        group.Archived = true;
        group.TrashedUtc ??= _clock.UtcNow;
    }

    private void RestoreGroup(string id)
    {
        var group = FindGroup(id);
        if (!group.Archived && !group.IsTrashed) return;
        var ids = _state.Agents.Where(a => a.Enabled && a.SeatGroupId == id)
            .Select(a => a.Seat?.DesktopSessionId).Where(s => !string.IsNullOrEmpty(s)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Require(!_state.Agents.Any(a => a.Enabled && a.SeatGroupId != id && ids.Contains(a.Seat?.DesktopSessionId) &&
            _state.Groups.Any(g => g.Id == a.SeatGroupId && !g.Archived && !g.IsTrashed)), "该群的 DSH 会话已绑定其他群，请先释放原绑定。");
        group.TrashedUtc = null;
        group.Archived = false;
    }

    private GroupFileCleanup PurgeGroup(GroupPurgeRequest request, CancellationToken ct)
    {
        var group = FindGroup(request.Id);
        Require(group.IsTrashed && group.Name == request.ConfirmedName, "请在回收站中确认永久删除当前群。", "GroupPurgeNotConfirmed");
        RequireGroupIdle(group.Id);
        var cleanup = GroupCleanup(group.Id, _state.Runs.Where(r => r.GroupId == group.Id).ToArray());
        var files = _groupLocalFiles?.Resolve(BuildGroupStorage(group.Id), ct)
            .Where(f => f.Automatic).Select(f => f.Target!).ToArray();
        cleanup = cleanup with { LocalFiles = files };
        var runIds = cleanup.RunIds.ToHashSet();
        _state.Groups.Remove(group);
        _state.Runs.RemoveAll(r => runIds.Contains(r.Id));
        _state.Artifacts.RemoveAll(a => runIds.Contains(a.RunId));
        _state.Agents.RemoveAll(a => a.SeatGroupId == group.Id);
        return cleanup;
    }

    private static GroupFileCleanup GroupCleanup(string groupId, IReadOnlyList<CollaborationRun> runs) =>
        new(groupId, runs.Select(r => r.Id).ToArray(), runs.SelectMany(r => r.Tasks).Select(t => t.Id).Distinct().ToArray());

    private GroupStorageIndex BuildGroupStorage(string id)
    {
        var group = FindGroup(id);
        var runs = _state.Runs.Where(r => r.GroupId == id).ToArray();
        var tasks = runs.SelectMany(r => r.Tasks).ToArray();
        var members = _state.Agents.Where(a => a.SeatGroupId == id || group.MemberIds.Contains(a.Id)).ToArray();
        var otherTasks = _state.Runs.Where(r => r.GroupId != id).SelectMany(r => r.Tasks);
        var otherAgents = _state.Agents.Where(a => a.SeatGroupId != id);
        var workspaces = WorkspacePaths(tasks, members, [group]);
        var otherWorkspaces = WorkspacePaths(otherTasks, otherAgents, _state.Groups.Where(g => g.Id != id));
        var traces = runs.Where(r => r.TraceMarkdown.Length > 0 && Guid.TryParseExact(r.Id, "N", out _))
            .SelectMany(r => TraceCopies(r, group.Workspace)).ToArray();
        var deliveries = tasks.SelectMany(t => DeliveryFiles(t, group.Workspace)).ToArray();
        return new(runs.Select(r => r.Id).ToArray(), workspaces, SessionLocations(tasks, members),
            otherWorkspaces, SessionLocations(otherTasks, otherAgents), traces, deliveries);
    }

    private static string[] WorkspacePaths(IEnumerable<WorkTask> tasks, IEnumerable<AgentDefinition> members, IEnumerable<ChatGroup> groups) =>
        groups.Select(g => g.Workspace).Concat(tasks.SelectMany(t => new[] { t.DeliveryWorkspace, t.ExecutionWorkspace }))
            .Concat(members.Select(a => a.WorkspacePath)).OfType<string>().Where(Path.IsPathFullyQualified)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static EngineSessionLocation[] SessionLocations(IEnumerable<WorkTask> tasks, IEnumerable<AgentDefinition> members) =>
        tasks.Where(t => t.SessionEngine is not null && t.EngineSessionId is not null)
            .Select(t => new EngineSessionLocation(t.SessionEngine!, t.EngineSessionId!, t.SessionEngine == "dsh-desktop"))
            .Concat(members.Where(a => a.Seat?.IsExternal == true).SelectMany(a => new[]
            {
                new EngineSessionLocation(a.Seat!.Engine, a.SessionId, a.Seat.Engine == "dsh-desktop"),
                new EngineSessionLocation(a.Seat.Engine, a.Seat.DesktopSessionId, true)
            })).Where(s => s.Id.Length > 0).Distinct().ToArray();

    private static IEnumerable<GroupFileCleanupTarget> TraceCopies(CollaborationRun run, string workspace)
    {
        var encoding = System.Text.Encoding.UTF8;
        var checksum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            [.. encoding.GetPreamble(), .. encoding.GetBytes(run.TraceMarkdown)]));
        foreach (var folder in WorkspacePaths(run.Tasks, [], []).Prepend(workspace)
            .Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return new(Path.Combine(folder, ".agent-workspace", $"workflow-trace-{run.Id[..8]}.md"), true, checksum);
    }

    private static IEnumerable<GroupFileCleanupTarget> DeliveryFiles(WorkTask task, string workspace)
    {
        var folder = task.DeliveryWorkspace ?? workspace;
        if (!Path.IsPathFullyQualified(folder)) yield break;
        foreach (var delivery in task.Deliveries)
        {
            string path;
            try { path = ResolveWorkspaceRead(folder, delivery.RelativePath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DomainException or ArgumentException) { continue; }
            yield return new(path, true, delivery.Sha256);
        }
    }

    private StorageLocation[] ReadGroupLocations(string groupId, CancellationToken ct)
    {
        var group = FindGroup(groupId);
        var result = new List<StorageLocation>();
        var remaining = 120_000;
        foreach (var file in _groupLocalFiles?.Resolve(BuildGroupStorage(groupId), ct) ?? [])
        {
            var location = file.Location;
            remaining -= location.Path.Length + location.Label.Length + (location.Detail?.Length ?? 0) + 80;
            if (remaining < 0)
            {
                result.Add(new("还有文件未显示", "", Detail: "永久删除仍会处理能确认归属的文件。"));
                break;
            }
            result.Add(location with { CanDelete = group.IsTrashed && location.CanDelete });
        }
        return result.ToArray();
    }

    private void DeleteGroupFile(GroupFileDeleteRequest request, CancellationToken ct)
    {
        var group = FindGroup(request.GroupId);
        Require(group.IsTrashed, "请先将群组移入回收站。", "GroupHidden");
        RequireGroupIdle(group.Id);
        var file = _groupLocalFiles?.Resolve(BuildGroupStorage(group.Id), ct).FirstOrDefault(f => f.Target is not null &&
            string.Equals(f.Location.Path, request.Path, StringComparison.OrdinalIgnoreCase));
        Require(file?.Target is not null, "该路径已变更、为共用位置或无法确认归属。请刷新文件列表。", "GroupFileProtected");
        try
        {
            Require(_groupLocalFiles!.Delete(file!.Target!), "文件已被修改。请刷新后核对。", "GroupFileProtected");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new DomainException("GroupFileUnavailable", "无法删除所选文件。请关闭占用它的程序、检查权限或链接后重试。"); }

        if (file!.Target!.Session is { } session)
            foreach (var agent in _state.Agents.Where(a => a.SeatGroupId == group.Id && a.Seat?.IsExternal == true))
            {
                if (SameSession(new(agent.Seat!.Engine, agent.SessionId), session)) agent.SessionId = "";
                if (SameSession(new(agent.Seat.Engine, agent.Seat.DesktopSessionId), session)) agent.Seat.DesktopSessionId = "";
            }
    }

    private StorageCleanupResult ClearWorkspaceHistory(StorageClearRequest request, string commandId)
    {
        Require(request.Confirmed, "请确认清理全部群聊数据。");
        if (!_store.WasProcessed(commandId))
        {
            Require(_activeLoops.IsEmpty && _desktopApprovals.Count == 0 &&
                !_state.Runs.Any(r => r.Status is RunStatus.Running or RunStatus.Pausing or RunStatus.Stopping),
                "还有任务在执行。请先暂停或结束任务，等待后台退出后再清理。", "WorkspaceBusy");
            var runs = _state.Runs.ToLookup(r => r.GroupId);
            var groupIds = _state.Groups.Select(g => g.Id).Concat(runs.Select(g => g.Key)).Distinct();
            var cleanup = groupIds.Select(id => GroupCleanup(id, runs[id].ToArray())).ToList();
            try
            {
                var untracked = _artifacts.FindUntrackedFiles("untracked-" + commandId, [.. cleanup, .. _store.ReadGroupFileCleanup()]);
                if (untracked.RunIds.Length > 0 || untracked.TaskIds.Length > 0) cleanup.Add(untracked);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new DomainException("StorageUnavailable", "无法读取应用产物或派发目录，请检查目录权限和链接。");
            }
            _state.Groups.Clear();
            _state.Runs.Clear();
            _state.Artifacts.Clear();
            _state.Agents.RemoveAll(a => a.SeatGroupId is not null);
            Commit(commandId, cleanup, clearHistory: true);
            _liveProgress.Clear();
        }
        ProcessGroupFileCleanup();
        return new(_store.CountGroupFileCleanup(), _store.TryCompact());
    }

    private void ProcessGroupFileCleanup()
    {
        var queue = _store.ReadGroupFileCleanup();
        if (queue.Count == 0) return;
        var liveSessions = SessionLocations(_state.Runs.SelectMany(r => r.Tasks), _state.Agents);
        foreach (var pending in queue)
        {
            var completed = TryCleanup(() => _artifacts.RemoveGroupFiles(pending));
            foreach (var target in pending.LocalFiles ?? [])
                if (target.Session is { } session ? !liveSessions.Any(s => SameSession(s, session)) : IsGeneratedTrace(target, pending.RunIds))
                    completed &= TryCleanup(() => _groupLocalFiles?.Delete(target));
            if (completed) _store.CompleteGroupFileCleanup(pending.GroupId);
        }
    }

    private static bool TryCleanup(Action action)
    {
        try { action(); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DomainException) { return false; }
    }

    private static bool IsGeneratedTrace(GroupFileCleanupTarget target, string[] runIds) =>
        target.IsFile && target.ExpectedSha256 is { Length: 64 } &&
        string.Equals(Path.GetFileName(Path.GetDirectoryName(target.Path)), ".agent-workspace", StringComparison.OrdinalIgnoreCase) &&
        runIds.Any(id => Guid.TryParseExact(id, "N", out _) &&
            string.Equals(Path.GetFileName(target.Path), $"workflow-trace-{id[..8]}.md", StringComparison.OrdinalIgnoreCase));

    private static bool SameSession(EngineSessionLocation left, EngineSessionLocation right) =>
        string.Equals(left.Engine == "dsh-desktop" ? "dsh" : left.Engine,
            right.Engine == "dsh-desktop" ? "dsh" : right.Engine, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(WithoutPrefix(left.Id), WithoutPrefix(right.Id), StringComparison.OrdinalIgnoreCase);

    private static string WithoutPrefix(string id) => id.StartsWith("session-", StringComparison.OrdinalIgnoreCase) ? id[8..] : id;
}
