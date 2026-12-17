using System.Security.Cryptography;
using System.Text;

namespace AgentWorkspace.Domain.Scheduling;

public static class RunRules
{
    public const string ManualStartReason = "自动协作已关闭，点击继续开始。";

    public static bool IsWaitingForManualStart(CollaborationRun? run) =>
        run is { Status: RunStatus.Paused, StatusReason: ManualStartReason };

    public static bool IsWaitingBeforeFirstExecution(CollaborationRun? run) =>
        IsWaitingForManualStart(run) && run!.StartedUtc is null &&
        run.ExecutionCount == 0 && run.ModelRequestCount == 0 &&
        run.Tasks.All(t => t.Attempt == 0 && t.ExecutionId is null);

    public static DateTimeOffset EffectiveStartUtc(CollaborationRun run, DateTimeOffset now) =>
        run.StartedUtc ?? (IsWaitingBeforeFirstExecution(run) ? now : run.CreatedUtc);

    public static TimeSpan ElapsedDuration(CollaborationRun run, DateTimeOffset now)
    {
        var elapsed = now - EffectiveStartUtc(run, now) - run.DecisionWait;
        return elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
    }

    public static TimeSpan RemainingDuration(CollaborationRun run, DateTimeOffset now) =>
        TimeSpan.FromMinutes(run.Limits.MaxMinutes) - ElapsedDuration(run, now);

    public static bool IsTerminal(RunStatus status) => status is RunStatus.Stopped or RunStatus.Completed or RunStatus.Failed;

    public static bool IsAcknowledgement(string content) =>
        content.Trim().TrimEnd('。', '！', '!', '.', '，', ',') is "收到" or "谢谢" or "好的" or "了解" or "OK" or "ok";

    public static bool CanSupplementGoal(ChatGroup group, CollaborationRun run) =>
        IsWaitingForManualStart(run) || !group.DialogueWorkflow && run.Tasks.All(t => t.Coordination is null);

    public static bool CanComplete(CollaborationRun run) =>
        run.Tasks.Count > 0 && run.Tasks.All(t => t.Status == WorkStatus.Succeeded);

    public static string DispatchKey(string runId, string taskId, string agentId, int inputRevision, int attempt)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{runId}|{taskId}|{agentId}|{inputRevision}|{attempt}")));

    public static WorkTask? NextReady(CollaborationRun run)
    {
        var successful = run.Tasks.Where(t => t.Status == WorkStatus.Succeeded).Select(t => t.Id).ToHashSet();
        return run.Tasks.FirstOrDefault(t => t.Status is WorkStatus.Pending or WorkStatus.Ready &&
            t.Dependencies.All(successful.Contains));
    }

    public static void ValidateGraph(IReadOnlyList<WorkTask> tasks)
    {
        if (tasks.Count is < 1 or > 32)
            throw new DomainException("InvalidGraph", "每轮任务需要包含1至32个工作项。");
        var ids = tasks.Select(t => t.Id).ToHashSet();
        if (ids.Count != tasks.Count || tasks.Any(t => t.Dependencies.Any(d => !ids.Contains(d))))
            throw new DomainException("InvalidGraph", "任务ID重复或依赖不存在。");
        var degree = tasks.ToDictionary(t => t.Id, t => t.Dependencies.Distinct().Count());
        var children = tasks.ToDictionary(t => t.Id, _ => new List<string>());
        foreach (var task in tasks)
            foreach (var dependency in task.Dependencies.Distinct()) children[dependency].Add(task.Id);
        var ready = new Queue<string>(degree.Where(p => p.Value == 0).Select(p => p.Key));
        var visited = 0;
        while (ready.TryDequeue(out var id))
        {
            visited++;
            foreach (var child in children[id]) if (--degree[child] == 0) ready.Enqueue(child);
        }
        if (visited != tasks.Count) throw new DomainException("DependencyCycle", "任务依赖不能包含环。");
    }

    public static string? CheckBudget(CollaborationRun run, DateTimeOffset now)
    {
        if (ElapsedDuration(run, now) >= TimeSpan.FromMinutes(run.Limits.MaxMinutes)) return "已达到本轮时长上限";
        if (run.ExecutionCount >= run.Limits.MaxExecutions) return "已达到本轮执行次数上限";
        if (run.ModelRequestCount >= run.Limits.MaxModelRequests) return "已达到本轮模型请求上限";
        return null;
    }
}
