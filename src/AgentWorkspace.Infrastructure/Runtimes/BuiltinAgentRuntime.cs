using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Runtimes;

public sealed class BuiltinAgentRuntime(IModelProvider models) : IAgentRuntime
{
    private readonly ReviewedToolSession _review = new();
    public bool Decide(DesktopApprovalDecision decision) => _review.Decide(decision);

    public RuntimeCapabilities Capabilities { get; } = new(true, true, true, "平台管理模型、角色、上下文与工具；模型须支持所选能力。");

    public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (SeatEngines.UsesReviewedTools(request.Agent.Seat))
        {
            var usage = new List<AgentEvent>();
            async Task<string> Turn(string input, Func<AgentEvent, CancellationToken, Task>? preview, CancellationToken token)
            {
                var reply = new StringBuilder();
                var call = new ModelRequest(request.Connection, request.Agent.ModelId, [new("user", input)], [],
                    ReasoningEffort: request.Agent.ReasoningEffort, ContextWindow: request.Agent.ContextWindow);
                await foreach (var item in models.GenerateAsync(call, token))
                {
                    if (item.Kind == "tool") throw ReviewedWorkspace.Denied("请通过群聊提出工具请求。");
                    if (item.Kind == "usage") usage.Add(new("usage", InputTokens: item.InputTokens, OutputTokens: item.OutputTokens));
                    if (item.Kind != "text") continue;
                    reply.Append(item.Text);
                    if (reply.Length > 64000) throw ReviewedWorkspace.Denied("单次回复过长，请拆分任务。");
                    if (preview is not null) await preview(new("preview", reply.ToString()), token);
                }
                return reply.ToString();
            }
            var answer = await _review.RunAsync(request, services, Turn, ct);
            foreach (var receipt in usage) yield return receipt;
            yield return new("result", answer);
            yield return new("done", RequestsRevision: answer.Contains("[REVISE]", StringComparison.Ordinal));
            yield break;
        }
        var messages = request.Context.ToList();
        var tools = new List<ToolDefinition>();
        if (request.Agent.AllowRead || request.Task.Stage == DialogueStage.Review)
            tools.Add(new("read_file", "按授权的工作区相对路径或审查交付的 artifact:// 路径读取文本。",
                WireJson.Element(new { type = "object", properties = new { path = new { type = "string" } }, required = new[] { "path" } })));
        if (request.Task.Coordination is null) tools.Add(new("write_artifact", "生成独立的文本产物，不覆盖用户原文件。",
            WireJson.Element(new { type = "object", properties = new { name = new { type = "string" }, content = new { type = "string" } }, required = new[] { "name", "content" } })));
        if (request.Agent.Seat?.Permission == SeatEngines.TextOnly) tools.Clear();
        for (var round = 0; round < 8; round++)
        {
            ct.ThrowIfCancellationRequested();
            await services.ReserveModelCall(ct);
            var calls = new List<ModelToolCall>();
            var text = new StringBuilder();
            bool structured = request.Task.Coordination.HasValue && request.Connection.SupportsStructuredOutput;
            var effort = request.Agent.Seat?.ReasoningEffort is { Length: > 0 } se ? se : request.Agent.ReasoningEffort;
            var contextLimit = request.Agent.Seat?.ContextWindow ?? request.Agent.ContextWindow;
            await foreach (var item in models.GenerateAsync(new(request.Connection, request.Agent.ModelId, messages, tools,
                StructuredOutput: structured, ReasoningEffort: effort, ContextWindow: contextLimit), ct))
            {
                if (item.Kind == "text") { text.Append(item.Text); yield return new("text", item.Text); }
                if (item.Kind == "tool" && item.ToolCall is not null) calls.Add(item.ToolCall);
                if (item.Kind == "usage") yield return new("usage", InputTokens: item.InputTokens, OutputTokens: item.OutputTokens);
                if (text.Length > 64_000) throw new DomainException("OutputTooLarge", "本次输出超过64,000字符，请拆分任务。");
            }
            if (calls.Count == 0)
            {
                if (text.Length == 0) throw new DomainException("EmptyResponse", "模型没有返回可显示结果。");
                yield return new("done", RequestsRevision: request.Agent.Role.Contains("审核", StringComparison.Ordinal) && text.ToString().Contains("[REVISE]", StringComparison.Ordinal));
                yield break;
            }
            if (tools.Count == 0) throw ReviewedWorkspace.Denied("此席位未启用工具。");
            messages.Add(new("assistant", text.ToString(), ToolCalls: calls));
            foreach (var call in calls)
            {
                yield return new("tool", $"调用工具：{call.Name}", call);
                var result = await services.ExecuteTool(call, ct);
                messages.Add(new("tool", result.Content, call.Id));
                yield return new("tool_result", result.Success ? $"工具完成：{call.Name}" : $"工具失败：{call.Name}");
            }
        }
        throw new DomainException("ToolLoopLimit", "已达到单次执行的模型回合上限，请缩小任务或检查工具循环。");
    }
}
