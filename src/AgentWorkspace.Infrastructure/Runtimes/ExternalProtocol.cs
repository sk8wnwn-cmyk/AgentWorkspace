using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Runtimes;

public static class ExternalProtocol
{
    public static object CreateRequest(ExecutionRequest request) => new
    {
        protocolVersion = 1,
        executionId = request.ExecutionId,
        goal = request.Goal,
        task = new { id = request.Task.Id, title = request.Task.Title, acceptance = request.Task.Acceptance, revision = request.Task.Revision },
        agent = new { name = request.Agent.Name, role = request.Agent.Role, systemPrompt = request.Agent.SystemPrompt,
            modelId = request.Agent.ExternalCanSelectModel ? request.Agent.ModelId : null },
        context = request.Context,
        inputRevision = request.InputRevision,
        generation = request.Generation,
        note = "Only text/usage/done/error NDJSON events are supported. The external service owns its internal tool permissions and budget."
    };
    public static AgentEvent Parse(string line)
    {
        if (line.Length > 131072) throw new DomainException("ExternalProtocol", "外部Agent返回单帧过大。");
        var e = JsonSerializer.Deserialize<AgentEvent>(line, WireJson.Options) ?? throw new DomainException("ExternalProtocol", "外部Agent返回空事件。");
        if (e.Kind == "error") throw new DomainException("ExternalAgentError", "外部Agent报告执行失败，请检查其服务日志。");
        if (e.Kind is not ("text" or "usage" or "done")) throw new DomainException("ExternalProtocol", "外部Agent返回未支持的事件类型。");
        return e;
    }
}
