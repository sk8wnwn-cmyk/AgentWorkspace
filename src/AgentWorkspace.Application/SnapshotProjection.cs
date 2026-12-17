using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Application;

public static class SnapshotProjection
{
    public static WorkspaceSnapshot Create(WorkspaceState source, List<ChatMessage> messages, List<RunLogEntry> logs, string? groupId, bool hasOlder)
    {
        var activeId = source.Groups.FirstOrDefault(g => g.Id == groupId)?.ActiveRunId;
        var trashed = source.Groups.Where(g => g.IsTrashed).Select(g => g.Id).ToHashSet();
        var hiddenRuns = source.Runs.Where(r => trashed.Contains(r.GroupId)).Select(r => r.Id).ToHashSet();
        var visibleRuns = source.Runs.Where(r => !hiddenRuns.Contains(r.Id));
        var runs = visibleRuns.TakeLast(20).ToList();
        if (activeId is not null && runs.All(r => r.Id != activeId) && visibleRuns.FirstOrDefault(r => r.Id == activeId) is { } active) runs.Add(active);
        var view = new WorkspaceState
        {
            Revision = source.Revision, SchemaVersion = source.SchemaVersion,
            Agents = source.Agents.Select(a => a with { ExternalArguments = a.ExternalArguments.ToList() }).ToList(),
            Providers = source.Providers.Select(p => p with { }).ToList(),
            Groups = source.Groups.Select(g => g with { MemberIds = g.MemberIds.ToList() }).ToList(),
            Settings = source.Settings with { DefaultLimits = source.Settings.DefaultLimits with { } },
            Artifacts = source.Artifacts.Where(a => !hiddenRuns.Contains(a.RunId)).TakeLast(100).ToList(),
            Runs = runs.Select(r => r with { ApprovedPlan = "", RevisionNote = "", Goal = r.Goal[..Math.Min(r.Goal.Length, 2000)], Limits = r.Limits with { },
                Tasks = r.Tasks.Select(t => t with { Result = "", Dependencies = t.Dependencies.ToList() }).ToList() }).ToList()
        };
        var page = messages.Select(m => m with { Mentions = m.Mentions.ToList() }).ToList();
        var visibleLogs = logs.Where(l => (l.GroupId is null || !trashed.Contains(l.GroupId)) &&
            (l.RunId is null || !hiddenRuns.Contains(l.RunId))).Take(70).ToList();
        var result = new WorkspaceSnapshot(view, page, visibleLogs, hasOlder, source.Runs.Count(r => r.GroupId == groupId));
        while (JsonSerializer.SerializeToUtf8Bytes(result, WireJson.Options).Length > 900_000)
        {
            if (page.Count > 1) { page.RemoveAt(0); result = result with { HasOlderMessages = true }; }
            else if (view.Runs.Count > 1)
            {
                var removable = view.Runs.FirstOrDefault(r => r.Id != activeId);
                if (removable is not null) view.Runs.Remove(removable); else break;
            }
            else if (visibleLogs.Count > 0) visibleLogs.RemoveAt(visibleLogs.Count - 1);
            else if (view.Artifacts.Count > 0) view.Artifacts.RemoveAt(0);
            else if (page.Count > 0) { page.Clear(); result = result with { HasOlderMessages = true }; }
            else throw new DomainException("SnapshotTooLarge", "工作区配置过大，请减少Agent提示词或成员数量。");
        }
        return result;
    }
}
