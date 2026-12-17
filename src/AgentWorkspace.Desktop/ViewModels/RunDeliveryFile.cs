using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed record RunDeliveryFile(string Name, DeliveryPathRequest? WorkspaceFile, string? ArtifactId, string TaskId)
{
    public string OpenLabel => $"打开 {Name}";
    public string RevealLabel => $"在文件夹中显示 {Name}";

    public static IReadOnlyList<RunDeliveryFile> From(CollaborationRun? run, WorkspaceState state) =>
        From(run, state.Agents, state.Artifacts);

    public static IReadOnlyList<RunDeliveryFile> From(CollaborationRun? run, IReadOnlyCollection<AgentDefinition> agents, IEnumerable<ArtifactRecord> availableArtifacts)
    {
        if (run is null) return [];

        var files = run.Tasks.SelectMany(task => task.Deliveries.Select(file =>
            new RunDeliveryFile(file.RelativePath, new DeliveryPathRequest(run.Id, task.Id, file.RelativePath), null, task.Id))).ToList();
        var artifacts = availableArtifacts.Where(artifact => artifact.RunId == run.Id).ToDictionary(artifact => artifact.Id);
        foreach (var id in run.Tasks.SelectMany(task => task.ToolArtifactIds).Distinct())
            if (artifacts.TryGetValue(id, out var artifact)) files.Add(new(artifact.Name, null, id, artifact.TaskId));

        if (files.Count > 0) return files;

        var replies = run.Tasks.Where(task => task.Status == WorkStatus.Succeeded && task.ArtifactId is not null);
        var result = replies.LastOrDefault(task => task.Stage == DialogueStage.Execute)
            ?? replies.LastOrDefault(task => task.Stage is null && agents.Any(agent => agent.Id == task.AgentId && agent.Role == "执行"))
            ?? replies.LastOrDefault(task => task.Stage is null);
        if (result?.ArtifactId is { } resultId && artifacts.TryGetValue(resultId, out var response))
            files.Add(new(response.Name, null, resultId, response.TaskId));
        return files;
    }
}
