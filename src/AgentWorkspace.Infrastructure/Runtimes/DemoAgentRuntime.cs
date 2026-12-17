using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Infrastructure.Runtimes;

/// <summary>Deterministic offline demonstration, visibly labelled; never presented as a real LLM.</summary>
public sealed class DemoAgentRuntime(TimeSpan? chunkDelay = null) : IAgentRuntime
{
    public RuntimeCapabilities Capabilities { get; } = new(false, true, true, "离线演示：固定行为验证协作流程，不是真实模型推理。");
    public async IAsyncEnumerable<AgentEvent> ExecuteAsync(ExecutionRequest request, ExecutionServices services,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await services.ReserveModelCall(ct);
        if (request.Task.Coordination is { } coordination)
        {
            yield return new("text", coordination == CoordinatorStep.Delivery
                ? """{"action":"deliver","text":"【离线演示】审核已通过，实际保存的演示文件可从交付入口打开。"}"""
                : DemoPlan(request.Context[^1].Content, coordination));
            yield return new("done");
            yield break;
        }
        var review = request.Agent.Role.Contains("审核", StringComparison.Ordinal);
        var revise = review && request.Task.Revision == 1;
        var text = request.Agent.Role switch
        {
            "规划" => $"【离线演示】\n\n已将目标拆为三个步骤：\n1. 明确范围与验收条件。\n2. 交付可检查的方案和产物。\n3. 审核结果，必要时进行一次修订。\n\n当前目标：{request.Goal}\n\n下一步由执行助手整理实施清单。",
            "审核" when revise => "【离线演示】\n\n已检查本轮产物。请补充：\n• 暂停与停止的区别。\n• 重复消息去重与有限执行条件。\n\n[REVISE] 补充上述验收条目后复核。",
            "审核" => "【离线演示】\n\n[APPROVED] 已检查修订后的产物：\n• 目标与执行步骤对应。\n• 包含暂停、停止、去重和执行上限。\n• 结果已保存为本地产物。\n\n本轮演示协作完成。真实工作需要配置模型连接并为各Agent选择模型。",
            _ when request.Task.Revision > 1 => $"【离线演示 · 修订版】\n\n# 实施清单\n\n目标：{request.Goal}\n\n1. 配置模型与Agent角色。\n2. 按任务依赖分工执行。\n3. 每次派发前检查成员、任务版本、幂等键与预算。\n4. 暂停阻止新派发；停止取消当前工作并拒绝迟到结果。\n5. 同一触发不重复执行，达到上限转为暂停。\n6. 审核产物版本，通过后结束任务。\n\n以上为固定离线示例，用于检查软件流程。",
            _ => $"【离线演示】\n\n# 协作实施清单\n\n目标：{request.Goal}\n\n• 群聊负责交流，任务状态负责进度。\n• 每位Agent独立配置模型和上下文。\n• 执行结果保存为本地文档，交由审核助手检查。\n\n这是一份演示产物，并非真实模型生成。"
        };
        if (request.Task.Stage == DialogueStage.Plan)
            text = request.Task.Revision == 1
                ? "【离线演示】方案 A：先交付最小版本并按验收项检查。\n[OPTION]\n【离线演示】方案 B：分两个里程碑交付并逐项验证。"
                : $"【离线演示 · 计划第 {request.Task.Revision} 版】方案 A：先明确改动范围和验收项，再交付最小版本。\n[OPTION]\n【离线演示】方案 B：按更新后的验收范围分两次交付。";
        if (request.Task.Stage == DialogueStage.Review && !revise) text += "\n[APPROVED]";
        for (var offset = 0; offset < text.Length; offset += 12)
        {
            await Task.Delay(chunkDelay ?? TimeSpan.FromMilliseconds(38), ct);
            yield return new("text", text.Substring(offset, Math.Min(12, text.Length - offset)));
        }
        yield return new("done", RequestsRevision: revise);
    }

    private static string DemoPlan(string input, CoordinatorStep step)
    {
        const string prefix = "\n\n候选成员：";
        int start = input.LastIndexOf(prefix, StringComparison.Ordinal) + prefix.Length;
        int end = input.IndexOf('\n', start);
        using var candidates = JsonDocument.Parse(input[start..end]);
        string Id(string role) => candidates.RootElement.EnumerateArray().First(a => a.GetProperty("stage").GetString() == role)
            .GetProperty("id").GetString()!;
        if (step == CoordinatorStep.Dispatch)
            return JsonSerializer.Serialize(new { action = "dispatch", executor = Id("Execute"), text = "【离线演示】由所选执行席按已批准计划交付。" });
        return JsonSerializer.Serialize(new { action = "plan", planner = Id("Plan"), reviewer = Id("Review"),
            text = "【离线演示】先确认可检查的计划，再生成样例并复核实际产物。" });
    }
}
